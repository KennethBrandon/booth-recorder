// Scrub audio for the file viewer: while the play head is dragged, play short
// bits of the sound under it, so words can be found by ear.
//
// The browser never loads the whole recording. It reads the start of the file
// once to learn its layout (MP3 at a constant bitrate, or 16-bit WAV), then
// fetches half-second pieces with range requests from the same address the
// player uses, decodes them, and keeps the last few dozen. Each bit played is
// about 90 ms with short fades, so there are no clicks.
//
// If anything fails (an old browser, a decoder that will not take a piece cut
// from the middle of an MP3, a network error) scrubbing just stays silent, as
// it was before. Nothing here touches the recorder itself.
'use strict';
const Scrub = (() => {
  const PIECE = 0.5;        // seconds per fetched piece
  const PREROLL = 0.15;     // extra MP3 fetched before a piece, for the decoder to settle
  const GRAIN = 0.09;       // seconds per bit played
  const FADE = 0.008;       // fade in and out, seconds
  const KEEP = 60;          // pieces kept in memory (30 s of sound)
  const MP3_KBPS = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
  const MP3_RATES = [44100, 48000, 32000, 0];

  let ctx = null;           // AudioContext, made on the first drag (browsers need a gesture)
  let url = null;           // file being scrubbed
  let layout = null;        // promise of { kind, dataStart, bytesPerSec, ... } or null when unusable
  let pieces = new Map();   // piece number -> promise of { buf, t0 } (null when it failed)
  let nextAt = 0;           // earliest time (ctx clock) the next bit may start
  let wanted = null;        // position waiting for the next free moment
  let timer = 0;
  let live = null;          // bits still sounding, so stop() can silence them

  function audioCtx() {
    if (!ctx) {
      const C = window.AudioContext || window.webkitAudioContext;
      if (!C) return null;
      ctx = new C();
    }
    if (ctx.state === 'suspended') ctx.resume().catch(() => { });
    return ctx;
  }

  async function getBytes(from, to) {
    const r = await fetch(url, { headers: { Range: 'bytes=' + from + '-' + to } });
    if (r.status !== 206 && r.status !== 200) throw new Error('HTTP ' + r.status);
    const b = new Uint8Array(await r.arrayBuffer());
    // A server that ignores Range sends the whole file: take the part asked for.
    return r.status === 200 ? b.subarray(from, to + 1) : b;
  }

  // ---------------------------------------------------------- file layout
  async function readLayout() {
    const b = await getBytes(0, 65535);
    const ascii = (i, n) => String.fromCharCode(...b.subarray(i, i + n));
    if (ascii(0, 4) === 'RIFF' && ascii(8, 4) === 'WAVE') {
      const v = new DataView(b.buffer, b.byteOffset, b.byteLength);
      let i = 12, fmt = null;
      while (i + 8 <= b.length) {
        const id = ascii(i, 4), size = v.getUint32(i + 4, true);
        if (id === 'fmt ') fmt = { tag: v.getUint16(i + 8, true), channels: v.getUint16(i + 10, true), rate: v.getUint32(i + 12, true), align: v.getUint16(i + 20, true), bits: v.getUint16(i + 22, true) };
        if (id === 'data') {
          if (!fmt || fmt.tag !== 1 || fmt.bits !== 16) return null;
          return { kind: 'wav', dataStart: i + 8, bytesPerSec: fmt.rate * fmt.align, ...fmt };
        }
        i += 8 + size + (size & 1);
      }
      return null;
    }
    // MP3: skip any ID3 tag, then find the first frame.
    // (Files from elsewhere can carry a large tag with a picture in it.)
    let skip = 0;
    if (ascii(0, 3) === 'ID3') skip = 10 + ((b[6] & 127) << 21 | (b[7] & 127) << 14 | (b[8] & 127) << 7 | (b[9] & 127)) + (b[5] & 16 ? 10 : 0);
    const f = skip ? await getBytes(skip, skip + 16383) : b;
    for (let i = 0; i + 4 <= f.length; i++) {
      const h = mp3Header(f, i);
      if (!h || !mp3Header(f, i + h.size)) continue;
      // A first frame marked "Xing" means a variable bitrate: time cannot be
      // worked out from the byte position, so no scrub sound for that file.
      // "Info" (what the recorder writes) is constant: start after that frame.
      const head = String.fromCharCode(...f.subarray(i, i + Math.min(h.size, 64)));
      if (head.includes('Xing')) return null;
      const start = skip + i + (head.includes('Info') ? h.size : 0);
      return { kind: 'mp3', dataStart: start, bytesPerSec: h.kbps * 125, rate: h.rate };
    }
    return null;
  }
  // MPEG-1 Layer III frame header at b[i], or null.
  function mp3Header(b, i) {
    if (b[i] !== 0xFF || (b[i + 1] & 0xFE) !== 0xFA) return null;
    const kbps = MP3_KBPS[b[i + 2] >> 4], rate = MP3_RATES[(b[i + 2] >> 2) & 3];
    if (!kbps || !rate) return null;
    return { kbps, rate, size: Math.floor(144000 * kbps / rate) + ((b[i + 2] >> 1) & 1) };
  }

  // --------------------------------------------------------------- pieces
  function piece(n) {
    if (pieces.has(n)) { const p = pieces.get(n); pieces.delete(n); pieces.set(n, p); return p; }
    const p = layout.then(L => L && loadPiece(L, n)).catch(() => null);
    // A piece that failed is not kept: the file being recorded grows, and a
    // network hiccup should not silence that stretch for good.
    p.then(r => { if (!r && pieces.get(n) === p) pieces.delete(n); });
    pieces.set(n, p);
    while (pieces.size > KEEP) pieces.delete(pieces.keys().next().value);
    return p;
  }
  async function loadPiece(L, n) {
    const t0 = n * PIECE;
    if (L.kind === 'wav') {
      const from = L.dataStart + Math.floor(t0 * L.rate) * L.align;
      const frames = Math.ceil((PIECE + GRAIN) * L.rate);
      const b = await getBytes(from, from + frames * L.align - 1);
      const got = Math.floor(b.length / L.align);
      if (got < 1) return null;
      const v = new DataView(b.buffer, b.byteOffset, got * L.align);
      const buf = ctx.createBuffer(L.channels, got, L.rate);
      for (let c = 0; c < L.channels; c++) {
        const out = buf.getChannelData(c);
        for (let f = 0; f < got; f++) out[f] = v.getInt16(f * L.align + c * 2, true) / 32768;
      }
      return { buf, t0 };
    }
    // MP3: fetch a little before the piece so the decoder has settled by its
    // start, cut at a real frame (its header and the next one's must agree),
    // and work out where that frame sits in time from the constant bitrate.
    const pre = Math.min(PREROLL, t0);
    const from = L.dataStart + Math.floor((t0 - pre) * L.bytesPerSec);
    const to = L.dataStart + Math.ceil((t0 + PIECE + GRAIN + 0.05) * L.bytesPerSec);
    const b = await getBytes(from, to);
    let s = -1;
    for (let i = 0; i + 4 <= b.length; i++) {
      const h = mp3Header(b, i);
      if (h && mp3Header(b, i + h.size)) { s = i; break; }
    }
    if (s < 0) return null;
    const data = b.slice(s).buffer;
    const buf = await new Promise((ok, fail) => {
      const p = ctx.decodeAudioData(data, ok, fail);
      if (p && p.catch) p.catch(fail);
    });
    if (!buf || buf.length < 1) return null;
    return { buf, t0: (from + s - L.dataStart) / L.bytesPerSec };
  }

  // ---------------------------------------------------------------- sound
  function play(p, t) {
    const off = t - p.t0;
    if (off < 0 || off >= p.buf.duration - 0.01) return false;
    const now = ctx.currentTime, len = Math.min(GRAIN, p.buf.duration - off);
    const src = ctx.createBufferSource(), g = ctx.createGain();
    src.buffer = p.buf;
    g.gain.setValueAtTime(0, now);
    g.gain.linearRampToValueAtTime(1, now + FADE);
    g.gain.setValueAtTime(1, now + len - FADE);
    g.gain.linearRampToValueAtTime(0, now + len);
    src.connect(g).connect(ctx.destination);
    src.start(now, off, len);
    const one = { src, g };
    live.add(one);
    src.onended = () => { live.delete(one); g.disconnect(); };
    nextAt = now + len * 0.9;
    return true;
  }

  async function sound(t) {
    const n = Math.floor(t / PIECE);
    const p = await piece(n);
    piece(n + 1);                                   // fetch ahead while dragging forward
    if (n > 0) piece(n - 1);
    if (!p || !ctx || wanted !== t) return;         // gone, or the play head moved on meanwhile
    wanted = null;
    play(p, t);
  }

  function tick() {
    timer = 0;
    if (wanted == null || !ctx) return;
    const wait = nextAt - ctx.currentTime;
    if (wait > 0.005) { timer = setTimeout(tick, wait * 1000); return; }
    sound(wanted);
  }

  return {
    // Play a short bit of fileUrl at t seconds (dragging, a click, an arrow key).
    at(fileUrl, t) {
      if (!(t >= 0) || !audioCtx()) return;
      if (fileUrl !== url) {
        url = fileUrl;
        pieces = new Map();
        layout = readLayout().catch(() => null);
        if (live) this.stop();
      }
      live = live || new Set();
      wanted = t;
      if (!timer) tick();
    },
    // Silence at once (the drag ended, or the viewer closed).
    stop() {
      wanted = null;
      clearTimeout(timer); timer = 0;
      if (!live || !ctx) return;
      const now = ctx.currentTime;
      for (const { src, g } of live) {
        try {
          g.gain.cancelScheduledValues(now);
          g.gain.setValueAtTime(g.gain.value, now);
          g.gain.linearRampToValueAtTime(0, now + FADE);
          src.stop(now + FADE);
        } catch { }
      }
    },
    // Let go of the file and its pieces (the viewer closed).
    forget() { this.stop(); url = null; layout = null; pieces = new Map(); },
  };
})();
