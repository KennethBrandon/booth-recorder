// Fake recorder answers for scripts/make-screenshots.ps1: the page runs from
// a plain folder with no server, and this stands in for /api and /ws.
// The scene is a scheduled recording, 1:07:40 in, speech on input 1.
(() => {
  const json = o => Promise.resolve(new Response(JSON.stringify(o), { status: 200, headers: { 'Content-Type': 'application/json' } }));
  const slot = (en, day, start, stop) => ({ enabled: en, day, start, stop, repeat: true, onceDate: null });
  const sched = {
    now: 'Recording for the schedule (Friday 19:30 to 21:00). Stops by itself at 21:00.',
    nowIsProblem: false,
    next: 'Next recording: Sunday, Dec 13 at 10:00 (slot 2, Sunday 10:00 to 12:00)',
    activeSlots: [0], clockWarning: null, stopsAt: '21:00', extraMinutes: 0, canAddMinutes: 180,
    nextAt: 'Sunday, Dec 13 at 10:00 (slot 2, Sunday 10:00 to 12:00)'
  };
  const answers = {
    '/api/auth': { booth: true, signedIn: false, passwordSet: true, openToNetwork: true, minLength: 8 },
    '/api/schedule': { slots: [slot(true, 'Friday', '19:30', '21:00'), slot(true, 'Sunday', '10:00', '12:00'),
      slot(false, 'Sunday', '', ''), slot(false, 'Sunday', '', ''), slot(false, 'Sunday', '', ''), slot(false, 'Sunday', '', '')], status: sched },
    '/api/settings': { inputMode: 'input1', bitrateKbps: 192, defaultName: 'Recording', format: 'mp3', lowCutHz: 0,
      autoLevel: 'gentle', holdToStop: true, sectionNames: ['Intro', 'Talk', 'Music', 'Q&A'] },
    '/api/files': []
  };
  window.fetch = url => json(answers[String(url).split('?')[0]] ?? {});

  const status = {
    state: 'recording', deviceOk: true, deviceName: 'Line (USB AUDIO  CODEC)', deviceError: null,
    file: 'Recording_2026-12-11_1930.mp3', elapsedSec: 4060, startedAt: '2026-12-11T19:30:00', reason: 'schedule',
    diskFreeBytes: 205305000000, remainingSec: 8463600, bitrateKbps: 192, stereo: false, inputMode: 'input1',
    lastError: null, serverTime: '2026-12-11 20:37:40', format: 'mp3', lowCutHz: 0, autoLevel: 'gentle',
    autoLevelDb: 4, holdToStop: true
  };
  // Speech-like bursts: words with short gaps.
  let seed = 7; const rnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
  let left = 0, on = true;
  const level = () => {
    if (left-- <= 0) { on = !on; left = on ? 15 + rnd() * 25 : 2 + rnd() * 5; }
    const v = on ? 0.18 + rnd() * 0.32 : 0.004;
    return [v, 0.0002, v * 0.4, 0.00005, 1];
  };
  window.WebSocket = class {
    constructor() {
      let n = 0;
      const send = () => {
        const last = ++n >= 200;
        const levels = Array.from({ length: 20 }, level);
        if (last) for (let i = 0; i < 3; i++) levels.push([0.35, 0.0002, 0.15, 0.00005, 1]);   // the meter reads -9 dB
        this.onmessage && this.onmessage({ data: JSON.stringify({ status, levels, schedule: sched, startsInMs: null, stopsInMs: 22 * 60000 + 20000 }) });
        if (!last) setTimeout(send, 5);
      };
      setTimeout(send, 50);
    }
    close() { }
  };
})();
