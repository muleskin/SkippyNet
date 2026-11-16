/* Skippy page.
 * Talk to Skippy by voice (always-on browser speech recognition, or tap-to-record where that
 * isn't available) or by typing; hear his streamed reply; and carry out what he does: timers,
 * music, links. With the desktop agent running, music and alarms happen there instead and
 * this page is a remote control.
 */
'use strict';

const $ = (id) => document.getElementById(id);
const ui = {
  status: $('status'), wake: $('wake'), voice: $('voice'), tip: $('tip'),
  mic: $('mic-btn'), micLabel: $('mic-label'), halt: $('halt-btn'),
  typeBtn: $('type-btn'), typebox: $('typebox'), typeText: $('type-text'), typeClose: $('type-close'),
  bubble: $('bubble'), heard: $('heard'), said: $('said'),
  alerts: $('alerts'), links: $('links'),
  player: $('player'), playerTitle: $('player-title'), playerToggle: $('player-toggle'),
  playerNext: $('player-next'), playerStop: $('player-stop'), music: $('music'),
  gate: $('gate'), gateOk: $('gate-ok'),
};

const prefs = {
  get(key, fallback) { try { const v = localStorage.getItem(key); return v === null ? fallback : v; } catch { return fallback; } },
  set(key, value) { try { localStorage.setItem(key, value); } catch { /* private mode */ } },
};

// One id per browser, so the server keeps each visitor's conversation apart.
const deviceId = (() => {
  let id = prefs.get('skippy.device', '');
  if (!id) {
    id = crypto.randomUUID ? crypto.randomUUID() : 'dev-' + Date.now().toString(36) + Math.random().toString(36).slice(2);
    prefs.set('skippy.device', id);
  }
  return id;
})();
const withDevice = (init = {}) => ({
  ...init,
  headers: { ...(init.headers || {}), 'X-Device-Id': deviceId, 'X-Skippy-Speak': Speech.on ? '1' : '0' },
});

// Spoken replies on or off. Off, the server skips the voice entirely and replies arrive as text at
// once (worth it when the voice server runs on a CPU). Until you choose, the server's default
// applies: it is off when its voice runs on the CPU.
const Speech = {
  choice: prefs.get('skippy.voice', ''),     // 'on', 'off', or '' = server default
  serverDefault: true,
  get on() { return this.choice ? this.choice === 'on' : this.serverDefault; },
  render() {
    ui.voice.textContent = 'voice: ' + (this.on ? 'on' : 'off');
    ui.voice.classList.toggle('off', !this.on);
  },
  async load() {
    try {
      const d = await (await fetch('/api/speech')).json();
      this.serverDefault = !!d.speak;
      ui.voice.title = 'Speak replies out loud, or just show them (server default: ' + (d.speak ? 'on' : 'off') + (d.why ? ', ' + d.why : '') + ')';
    } catch { /* keep the last default */ }
    this.render();
  },
};
ui.voice.addEventListener('click', () => {
  Speech.choice = Speech.on ? 'off' : 'on';
  prefs.set('skippy.voice', Speech.choice);
  Speech.render();
  if (!Speech.on) { Sound.stop(); Sound.stopFiller(); }
});

// Reply headers carry UTF-8 text as base64.
function b64text(value) {
  if (!value) return '';
  try { return new TextDecoder().decode(Uint8Array.from(atob(value), (c) => c.charCodeAt(0))); } catch { return ''; }
}

const Turn = { busy: false, abort: null };

// ---------------------------------------------------------------------------------------------
// Mood: idle / listening / thinking / speaking. CSS and the orb follow body[data-mood].
const MOOD_TEXT = { idle: 'ready', listening: 'listening…', thinking: 'thinking…', speaking: 'speaking' };
let mood = 'idle';
const moodHooks = [];
function setMood(next) {
  if (!(next in MOOD_TEXT) || next === mood) return;
  mood = next;
  document.body.dataset.mood = next;
  if (window.SkippyOrb) window.SkippyOrb.setState(next);
  ui.halt.hidden = !(next === 'thinking' || next === 'speaking');
  showStatus();
  for (const hook of moodHooks) hook(next);
}
function showStatus(text) {
  if (text) { ui.status.textContent = text; return; }
  ui.status.textContent = mood !== 'idle' ? MOOD_TEXT[mood] : !listener ? 'ready' : mic.on ? 'listening' : 'muted';
}

// ---------------------------------------------------------------------------------------------
// Sound: one AudioContext; Skippy's voice goes through an analyser so the orb can react to it.
const Sound = (() => {
  const RATE = 24000;                 // the brain streams 16-bit mono PCM at 24 kHz
  let ctx = null, out = null, primed = false, wake = null;
  const playing = new Set();

  function context() {
    if (!ctx) {
      const AC = window.AudioContext || window.webkitAudioContext;
      ctx = new AC();                 // device rate; buffers are resampled (iOS rejects forced rates)
      out = ctx.createGain();
      const analyser = ctx.createAnalyser();
      analyser.fftSize = 128; analyser.smoothingTimeConstant = 0.6;
      out.connect(analyser); analyser.connect(ctx.destination);
      if (window.SkippyOrb) window.SkippyOrb.setAnalyser(analyser);
    }
    if (ctx.state === 'suspended') ctx.resume();
    if (!primed) {                    // a silent blip inside a user gesture unlocks iOS playback
      const blip = ctx.createBufferSource();
      blip.buffer = ctx.createBuffer(1, 1, ctx.sampleRate);
      blip.connect(ctx.destination); blip.start();
      primed = true;
    }
    return ctx;
  }

  function toBuffer(bytes) {
    const n = bytes.length >> 1;
    const view = new DataView(bytes.buffer, bytes.byteOffset, n * 2);
    const samples = new Float32Array(n);
    for (let i = 0; i < n; i++) samples[i] = view.getInt16(i * 2, true) / 32768;
    const buf = context().createBuffer(1, n, RATE);
    buf.copyToChannel(samples, 0);
    return buf;
  }

  function schedule(buffer, when) {
    const src = ctx.createBufferSource();
    src.buffer = buffer; src.connect(out); src.start(when);
    playing.add(src);
    src.addEventListener('ended', () => playing.delete(src));
    return src;
  }

  // Play a streamed reply chunk by chunk, back to back. Resolves once it has finished playing
  // (or stop() was called). onFirstAudio fires on the first real chunk; onLength gets the
  // remaining seconds once everything is scheduled.
  async function stream(resp, { onFirstAudio, onLength } = {}) {
    const c = context();
    const reader = resp.body.getReader();
    let next = c.currentTime + 0.08, leftover = null, first = true;
    for (;;) {
      const { value, done } = await reader.read();
      if (done) break;
      let bytes = value;
      if (leftover) { const joined = new Uint8Array(leftover.length + bytes.length); joined.set(leftover); joined.set(bytes, leftover.length); bytes = joined; leftover = null; }
      if (bytes.length % 2) { leftover = bytes.slice(-1); bytes = bytes.slice(0, -1); }
      if (!bytes.length) continue;
      if (first) { first = false; if (onFirstAudio) onFirstAudio(); }
      const buf = toBuffer(bytes);
      const at = Math.max(next, c.currentTime + 0.02);
      schedule(buf, at);
      next = at + buf.duration;
    }
    const remaining = Math.max(0, next - c.currentTime);
    if (onLength) onLength(remaining);
    await new Promise((resolve) => {
      const timer = setTimeout(resolve, remaining * 1000 + 120);
      wake = () => { clearTimeout(timer); resolve(); };
    });
    wake = null;
  }

  function stop() {
    for (const src of playing) { try { src.stop(); } catch { /* already done */ } }
    playing.clear();
    if (wake) wake();
  }

  const playPcm = (bytes, delay = 0) => schedule(toBuffer(bytes), context().currentTime + delay);

  function tone(freqs, gap, level, length) {
    try {
      const c = context(), t0 = c.currentTime + 0.02;
      freqs.forEach((f, i) => {
        const osc = c.createOscillator(), amp = c.createGain(), t = t0 + i * gap;
        osc.type = 'sine'; osc.frequency.value = f;
        amp.gain.setValueAtTime(0, t);
        amp.gain.linearRampToValueAtTime(level, t + 0.02);
        amp.gain.exponentialRampToValueAtTime(0.001, t + length);
        osc.connect(amp); amp.connect(c.destination);
        osc.start(t); osc.stop(t + length + 0.05);
      });
    } catch { /* no audio yet */ }
  }
  const chime = () => tone([880, 1175, 1568], 0.22, 0.35, 0.5);   // alarm
  const ping = () => tone([660, 990], 0.09, 0.2, 0.2);             // "I'm listening"

  // Fillers: short pre-rendered clips ("hmm, let me think") that cover the wait for a reply.
  const fillers = [];
  let fillersRequested = false, filler = null;
  async function loadFillers() {
    if (fillersRequested) return;
    fillersRequested = true;
    try {
      const names = (await (await fetch('/api/bridges')).json()).bridges || [];
      for (const name of names) {
        try {
          const data = await (await fetch('/bridges/' + encodeURIComponent(name))).arrayBuffer();
          fillers.push(await context().decodeAudioData(data));
        } catch { /* skip a bad clip */ }
      }
    } catch { fillersRequested = false; }
  }
  function startFiller() {
    if (!fillers.length || !ctx) return;
    stopFiller();
    filler = ctx.createBufferSource();
    filler.buffer = fillers[Math.floor(Math.random() * fillers.length)];
    filler.connect(out); filler.start();
  }
  function stopFiller() { if (filler) { try { filler.stop(); } catch { /* ended */ } filler = null; } }

  return { context, stream, stop, playPcm, chime, ping, loadFillers, startFiller, stopFiller };
})();
function unlockAudio() { try { Sound.context(); Sound.loadFillers(); } catch { /* not allowed yet */ } }

// ---------------------------------------------------------------------------------------------
// Bubble: what you said and what Skippy said. Long replies scroll along with the speech.
const Bubble = (() => {
  let fadeTimer = 0, frame = 0;
  function show(heard, said) {
    clearTimeout(fadeTimer); stopFollow();
    ui.bubble.classList.remove('fading');
    ui.heard.textContent = heard || '';
    ui.said.textContent = said || '';
    ui.said.scrollTop = 0;
    ui.bubble.hidden = !heard && !said;
  }
  function hide() { clearTimeout(fadeTimer); ui.bubble.hidden = true; }
  function fadeLater(ms = 10000) {
    clearTimeout(fadeTimer);
    fadeTimer = setTimeout(() => {
      ui.bubble.classList.add('fading');
      fadeTimer = setTimeout(() => { hide(); ui.bubble.classList.remove('fading'); }, 600);
    }, ms);
  }
  function follow(seconds) {
    stopFollow();
    const span = ui.said.scrollHeight - ui.said.clientHeight;
    if (span < 5) return;
    const start = performance.now(), ms = Math.max(1500, seconds * 1000);
    const step = () => {
      const k = Math.min(1, (performance.now() - start) / ms);
      ui.said.scrollTop = span * k;
      frame = k < 1 ? requestAnimationFrame(step) : 0;
    };
    frame = requestAnimationFrame(step);
  }
  function stopFollow() { if (frame) cancelAnimationFrame(frame); frame = 0; }
  ui.said.addEventListener('wheel', stopFollow, { passive: true });
  ui.said.addEventListener('touchstart', stopFollow, { passive: true });
  return { show, hide, fadeLater, follow, stopFollow, keep: () => clearTimeout(fadeTimer) };
})();

// ---------------------------------------------------------------------------------------------
// A turn: send text (or a recording), show and play the reply, run its actions.
async function converse(input) {
  if (Turn.busy) return;
  Turn.busy = true;
  Turn.abort = new AbortController();
  let spoken = false;
  Bubble.hide();
  setMood('thinking');
  if (Speech.on) Sound.startFiller();
  try {
    const recorded = input instanceof Blob;
    const resp = await fetch(recorded ? '/api/talk' : '/api/say', withDevice({
      method: 'POST',
      signal: Turn.abort.signal,
      headers: recorded ? {} : { 'Content-Type': 'application/json' },
      body: recorded ? input : JSON.stringify({ text: input }),
    }));
    if (!resp.ok) {
      Bubble.show('', resp.status === 429 ? 'Whoa, one at a time, monkey.' : 'Something went sideways on my end. Try that again.');
      return;
    }
    const said = b64text(resp.headers.get('X-Skippy-Reply'));
    const heard = b64text(resp.headers.get('X-Skippy-Transcript'));
    let actions = [];
    try { actions = JSON.parse(b64text(resp.headers.get('X-Skippy-Actions')) || '[]'); } catch { /* none */ }
    runActions(actions);
    Bubble.show(heard, said);
    spoken = resp.headers.get('X-Skippy-Spoken') !== '0';
    if (spoken) setMood('speaking');
    await Sound.stream(resp, { onFirstAudio: Sound.stopFiller, onLength: spoken ? Bubble.follow : null });
  } catch (err) {
    if (err.name !== 'AbortError') console.warn('turn failed', err);
  } finally {
    Sound.stopFiller(); Sound.stop(); Bubble.stopFollow();
    Turn.busy = false; Turn.abort = null;
    setMood('idle');
    Bubble.fadeLater(spoken ? 10000 : 20000);
    if (listener && mic.on) Wake.open();      // follow-up questions don't need the name
  }
}
function interrupt() {
  if (Turn.abort) Turn.abort.abort();
  Sound.stop(); Sound.stopFiller(); Bubble.stopFollow();
}

// ---------------------------------------------------------------------------------------------
// Always-on listening with the browser's speech recognition.
// Chrome ends a session by itself after a few seconds of silence and every restart leaves a
// gap, so a fresh session is started in a quiet moment before the old one is let go. Sessions
// get a clone of our own microphone track where the browser allows it, and a watchdog replaces
// any session that never receives audio.
function makeListener({ onFinal, onPartial, onTrouble }) {
  const Recognition = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!Recognition) return null;
  const MS = { rotate: 6000, quiet: 1500, dedupe: 2500, watch: 2000, stall: 4000, attach: 2500, restart: 250 };
  let wanted = false, held = false, lastHeard = 0, rotateTimer = 0, backoffTimer = 0, backoff = 1000;
  let micStream = null, micRequest = null, trackOk = true, awaitingMic = false;
  const sessions = [];
  const recent = [];
  const note = (msg) => console.info('[listen]', msg);
  const active = () => sessions.some((s) => s.on && !s.retired);
  const liveTrack = () => {
    const t = micStream && micStream.getAudioTracks()[0];
    return t && t.readyState === 'live' ? t : null;
  };

  function repeated(text) {
    const now = Date.now(), key = text.toLowerCase();
    while (recent.length && now - recent[0].at > MS.dedupe) recent.shift();
    if (recent.some((r) => r.key === key)) return true;
    recent.push({ key, at: now });
    return false;
  }

  function requestMic() {
    if (liveTrack() || !trackOk) return Promise.resolve();
    if (!micRequest) {
      micRequest = navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } })
        .then((s) => { micStream = s; s.getAudioTracks()[0].addEventListener('ended', () => { micStream = null; }); })
        .catch((err) => note('own mic stream unavailable (' + (err && err.name) + '); browser captures instead'))
        .finally(() => { micRequest = null; });
    }
    return micRequest;
  }

  function retireAllBut(keep) {
    for (const s of sessions) {
      if (s === keep || s.retired || !s.on) continue;
      s.retired = true;
      try { s.rec.stop(); } catch { /* gone */ }    // stop, not abort: its last words still arrive
    }
  }

  function newSession() {
    const rec = new Recognition();
    rec.lang = 'en-US'; rec.continuous = true; rec.interimResults = true;
    const s = { rec, on: false, hearing: false, retired: false, began: 0, ended: 0 };
    rec.onstart = () => { s.on = true; s.began = Date.now(); backoff = 1000; };
    rec.onaudiostart = () => { s.hearing = true; retireAllBut(s); };
    rec.onaudioend = () => { s.hearing = false; };
    rec.onend = () => {
      s.on = false; s.hearing = false; s.ended = Date.now();
      // restarting from inside onend gives sessions that never hear again: defer it
      if (wanted && !held && !active()) setTimeout(() => { if (wanted && !held && !active()) spawn(); }, MS.restart);
    };
    rec.onresult = (ev) => {
      if (s.retired) return;
      lastHeard = Date.now();
      let partial = '';
      for (let i = ev.resultIndex; i < ev.results.length; i++) {
        const result = ev.results[i], text = result[0].transcript.trim();
        if (result.isFinal) { if (text && !repeated(text)) onFinal(text); } else partial += result[0].transcript;
      }
      if (partial.trim()) onPartial(partial.trim());
    };
    rec.onerror = (ev) => {
      const code = ev.error;
      if (code === 'not-allowed' || code === 'service-not-allowed') {
        onTrouble('mic blocked');
        clearTimeout(backoffTimer);
        const wait = backoff; backoff = Math.min(backoff * 2, 30000);
        backoffTimer = setTimeout(() => { backoffTimer = 0; if (wanted && !held) spawn(); }, wait);
      } else if (code === 'audio-capture') onTrouble('no microphone');
      else if (code === 'network') onTrouble('speech service offline');
      else if (code !== 'no-speech' && code !== 'aborted') onTrouble(code);
    };
    return s;
  }

  function spawn() {
    if (trackOk && !liveTrack()) {
      if (!awaitingMic) {
        awaitingMic = true;
        requestMic().then(() => { awaitingMic = false; if (wanted && !held) spawnNow(); });
      }
      return;
    }
    spawnNow();
  }
  function spawnNow() {
    for (let i = sessions.length - 1; i >= 0; i--) if (!sessions[i].on && sessions[i].retired) sessions.splice(i, 1);
    const s = newSession();
    sessions.push(s);
    const track = trackOk && liveTrack() ? liveTrack().clone() : null;
    if (track) {
      s.rec.addEventListener('end', () => track.stop());
      try { s.rec.start(track); return; } catch (err) {
        track.stop();
        if (!(err instanceof TypeError)) return;
        trackOk = false; note('this browser cannot take our mic track; browser captures instead');
      }
    }
    try { s.rec.start(); } catch { /* mid-transition; the watchdog retries */ }
  }

  function planRotation() {
    clearTimeout(rotateTimer);
    rotateTimer = setTimeout(() => {
      if (!wanted || held) { planRotation(); return; }
      const quietFor = Date.now() - lastHeard;
      if (quietFor < MS.quiet) { rotateTimer = setTimeout(planRotation, MS.quiet - quietFor); return; }
      spawn();
      planRotation();
    }, MS.rotate);
  }

  setInterval(() => {
    if (!wanted || held || backoffTimer) return;
    if (!active()) {
      const lastEnd = Math.max(0, ...sessions.map((s) => s.ended));
      if (Date.now() - lastEnd >= MS.stall) { note('watchdog: nothing listening, restarting'); spawn(); }
      return;
    }
    const deaf = sessions.find((s) => s.on && !s.retired && !s.hearing && Date.now() - s.began > MS.attach);
    if (deaf) {
      note('watchdog: session has no audio, replacing');
      deaf.retired = true;
      try { deaf.rec.abort(); } catch { /* gone */ }
      spawn();
    }
  }, MS.watch);

  function endAll() {
    clearTimeout(rotateTimer);
    for (const s of sessions) { s.retired = true; try { s.rec.abort(); } catch { /* gone */ } }
  }

  return {
    start() { wanted = true; held = false; if (!active()) spawn(); planRotation(); },
    stop() { wanted = false; held = false; endAll(); },
    // abort rather than stop: anything caught now is Skippy's own voice
    hold() { held = true; endAll(); },
    release() {
      if (!held) return;
      held = false; lastHeard = Date.now();
      if (wanted) setTimeout(() => { if (wanted && !held && !active()) spawn(); planRotation(); }, MS.restart);
    },
  };
}

const mic = { on: prefs.get('skippy.mic', 'on') !== 'off' };
const listener = makeListener({ onFinal: heardSentence, onPartial: heardPartial, onTrouble: (msg) => showStatus(msg) });
// Skippy shouldn't hear himself: listening pauses while he thinks and talks.
moodHooks.push((m) => {
  if (!listener) return;
  if (m === 'thinking' || m === 'speaking') listener.hold();
  else if (mic.on) listener.release();
});
function setMic(on) {
  mic.on = on;
  prefs.set('skippy.mic', on ? 'on' : 'off');
  ui.mic.classList.toggle('muted', !on);
  ui.micLabel.textContent = on ? 'Listening' : 'Muted';
  if (!listener) return;
  if (on && noticeAccepted() && !Turn.busy) listener.start();
  else if (!on) listener.stop();
  if (mood === 'listening') setMood('idle');
  showStatus();
}

// ---------------------------------------------------------------------------------------------
// Wake word: with it on, only sentences containing "Skippy" are for him. Saying just his name
// gives a ping and an 8-second window to ask; so does each answer, for follow-ups. Recognisers
// spell the name a few ways. Music always needs the name (the mic hears the music too).
const Wake = (() => {
  const NAME = '(?:skip+(?:y|ie|ey|i|ee)|skip\\s?(?:he|e))';
  const mentions = new RegExp('\\b' + NAME + '\\b', 'i');
  const onlyName = new RegExp('^\\s*(?:hey|hi|ok(?:ay)?|yo)?[\\s,]*' + NAME + '[\\s,.!?]*$', 'i');
  const WINDOW_MS = 8000;
  let enabled = prefs.get('skippy.wake', 'on') !== 'off', openUntil = 0, glowTimer = 0;
  function open(ms = WINDOW_MS) {
    openUntil = Date.now() + ms;
    document.body.classList.add('awake');
    clearTimeout(glowTimer);
    glowTimer = setTimeout(() => document.body.classList.remove('awake'), ms);
  }
  function close() { openUntil = 0; clearTimeout(glowTimer); document.body.classList.remove('awake'); }
  const required = () => (enabled || Media.playing()) && Date.now() >= openUntil;
  function render() {
    ui.wake.hidden = !listener;
    ui.wake.textContent = 'wake word: ' + (enabled ? 'on' : 'off');
    ui.wake.classList.toggle('off', !enabled);
  }
  ui.wake.addEventListener('click', () => {
    enabled = !enabled;
    prefs.set('skippy.wake', enabled ? 'on' : 'off');
    close(); render();
  });
  return { mentions: (t) => mentions.test(t), onlyName: (t) => onlyName.test(t), open, close, required, render };
})();

let settleTimer = 0;
function settleSoon(ms) {
  clearTimeout(settleTimer);
  settleTimer = setTimeout(() => { if (mood === 'listening' && !Turn.busy) { setMood('idle'); Bubble.hide(); } }, ms);
}
const STOP_WORDS = /^\s*(?:skippy[, ]*)?(?:stop|ok(?:ay)?|dismiss|enough|shut up|thanks?|thank you|got it)\b/i;
function heardSentence(text) {
  if (Turn.busy || !mic.on) return;
  if (Alerts.ringing() && STOP_WORDS.test(text)) { Alerts.silenceAll(); return; }   // like Alexa
  if (Wake.onlyName(text)) {
    Sound.ping(); Wake.open(); setMood('listening'); Bubble.show(text, ''); settleSoon(8000);
    return;
  }
  if (Wake.required() && !Wake.mentions(text)) return;
  Wake.close();
  hideTip();
  converse(text);
}
function heardPartial(text) {
  if (Turn.busy || !mic.on) return;
  if (Wake.required() && !Wake.mentions(text)) return;       // not for Skippy: show nothing
  Media.dipNow();
  Bubble.keep();
  Bubble.show(text, '');
  if (mood === 'idle') setMood('listening');
  settleSoon(3500);   // a cough or half a word with no final sentence: back to ready
}

// ---------------------------------------------------------------------------------------------
// Media: radio and library music in this page, Spotify status, or a remote for the desktop
// agent's player. Music dips while Skippy thinks, talks or an alarm rings.
const Media = (() => {
  const el = ui.music;
  let queue = [], index = 0, kind = '', volume = 0.8;      // kind: '', radio, library, spotify, agent
  let agentOn = false, remote = { playing: false, title: '' }, dipSent = false;
  const hasLocal = () => !!el.getAttribute('src');
  const shouldDip = () => mood === 'thinking' || mood === 'speaking' || Alerts.ringing() > 0;
  function level() { if (hasLocal()) el.volume = shouldDip() ? volume * 0.15 : volume; }
  const playing = () => kind === 'spotify' || (hasLocal() && !el.paused) || (agentOn && remote.playing);

  function showBar(title, toggle, next) {
    ui.playerTitle.textContent = title;
    ui.playerToggle.hidden = !toggle;
    ui.playerNext.hidden = !next;
    ui.player.hidden = false;
  }
  function dropLocal() { el.pause(); el.removeAttribute('src'); try { el.load(); } catch { /* fine */ } queue = []; index = 0; }
  function stop() { dropLocal(); kind = ''; ui.player.hidden = true; }
  function playCurrent() {
    const item = queue[index];
    if (!item) { stop(); return; }
    el.src = item.url;
    level();
    el.play().catch(() => { showStatus('tap ⏯ to play'); ui.playerToggle.textContent = '▶'; });
    ui.playerToggle.textContent = '⏸';
    showBar(item.title, true, kind === 'library' && index + 1 < queue.length);
  }
  function start(items, source) { dropLocal(); queue = items; index = 0; kind = source; playCurrent(); }
  function skip() { if (kind === 'library') { index++; playCurrent(); } }
  el.addEventListener('ended', () => (kind === 'library' ? skip() : stop()));
  el.addEventListener('error', () => {
    if (!hasLocal()) return;
    if (kind === 'library' && index + 1 < queue.length) { skip(); return; }
    showStatus('station unavailable'); stop();
  });

  function command(cmd) {
    if (kind === 'agent') { remoteCommand(cmd); return; }
    switch (cmd) {
      case 'pause': el.pause(); ui.playerToggle.textContent = '▶'; break;
      case 'resume': if (hasLocal()) { el.play().catch(() => {}); ui.playerToggle.textContent = '⏸'; } break;
      case 'stop': stop(); break;
      case 'next': skip(); break;
      case 'louder': volume = Math.min(1, volume + 0.2); level(); break;
      case 'quieter': volume = Math.max(0.05, volume - 0.2); level(); break;
    }
  }
  ui.playerToggle.addEventListener('click', () => {
    if (kind === 'agent') remoteCommand(remote.playing ? 'pause' : 'resume');
    else command(el.paused ? 'resume' : 'pause');
  });
  ui.playerNext.addEventListener('click', () => command('next'));
  ui.playerStop.addEventListener('click', () => command('stop'));

  // --- the desktop agent ---
  async function poll() {
    try {
      const r = await fetch('/api/player');
      if (!r.ok) return;
      remote = await r.json();
      agentOn = !!remote.agent;
      if (agentOn && remote.title && kind !== 'spotify' && !hasLocal()) {
        kind = 'agent';
        ui.playerToggle.textContent = remote.playing ? '⏸' : '▶';
        showBar(remote.title, true, !!remote.hasNext);
      } else if (kind === 'agent' && (!agentOn || !remote.title)) {
        kind = ''; ui.player.hidden = true;
      }
    } catch { /* server restarting */ }
  }
  function remoteCommand(cmd) {
    fetch('/api/player/' + encodeURIComponent(cmd), { method: 'POST' }).then(() => setTimeout(poll, 400)).catch(() => {});
  }
  function tellAgentToDip() {
    const dip = mood === 'thinking' || mood === 'speaking';
    if (!agentOn || dip === dipSent) return;
    dipSent = dip;
    fetch('/api/player/duck?on=' + (dip ? 1 : 0), { method: 'POST' }).catch(() => {});
  }
  moodHooks.push(() => { level(); tellAgentToDip(); });
  setInterval(poll, 3000);
  poll();

  function apply(action) {
    switch (action.do) {
      case 'play':
        if (Array.isArray(action.queue)) start(action.queue.filter((t) => t && typeof t.url === 'string'), action.source === 'library' ? 'library' : 'radio');
        break;
      case 'player': poll(); setTimeout(poll, 1500); break;      // the agent took it
      case 'spotify': dropLocal(); kind = 'spotify'; showBar('Spotify: ' + (action.title || ''), false, false); break;
      case 'media':
        if (kind === 'spotify' && action.cmd === 'stop') stop();
        else if (kind !== 'agent') command(action.cmd);        // the server already told the agent
        break;
    }
  }

  return {
    apply, level, playing, poll,
    get agent() { return agentOn; },
    set agent(v) { agentOn = v; },
    dipNow() { if (hasLocal()) el.volume = volume * 0.15; },
  };
})();

function addLink(label, url) {
  if (!/^https:\/\//.test(url)) return;
  const a = document.createElement('a');
  a.href = url; a.target = '_blank'; a.rel = 'noopener noreferrer';
  a.textContent = '↗ ' + label;
  a.addEventListener('click', () => setTimeout(() => a.remove(), 300));
  ui.links.append(a);
  setTimeout(() => a.remove(), 90000);
}

function runActions(list) {
  for (const action of Array.isArray(list) ? list : []) {
    if (!action || typeof action !== 'object') continue;
    if (action.do === 'alerts') Alerts.refresh();
    else if (action.do === 'open') addLink(String(action.label || 'Open'), String(action.url || ''));
    else Media.apply(action);
  }
}

// ---------------------------------------------------------------------------------------------
// Timers, alarms, reminders. The server stores them; this page counts down and, unless the
// desktop agent is running, rings them: chime plus spoken announcement every 12 s for about
// two minutes. Dismissing one anywhere silences it everywhere.
const Alerts = (() => {
  const ICONS = { timer: '⏲', alarm: '⏰', reminder: '📝' };
  const EVERY_MS = 12000, RINGS = 10, SPOKEN = 4;
  let list = [], skew = 0;
  const ringing = new Map();          // id -> { rings, timer }
  const serverNow = () => Date.now() + skew;

  async function refresh() {
    try {
      const r = await fetch('/api/alerts', withDevice());
      if (!r.ok) return;
      const data = await r.json();
      skew = (data.now || Date.now()) - Date.now();
      Media.agent = !!data.agent;
      list = data.alerts || [];
      for (const id of [...ringing.keys()]) if (!list.some((a) => a.id === id)) quiet(id);
      Media.level();
      render();
    } catch { /* server restarting */ }
  }

  function countdown(ms) {
    const s = Math.max(0, Math.round(ms / 1000)), h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
    const two = (n) => String(n).padStart(2, '0');
    return h ? `${h}:${two(m)}:${two(sec)}` : `${m}:${two(sec)}`;
  }

  function render() {
    const now = serverNow();
    for (const a of list) if (a.due <= now && !ringing.has(a.id)) ring(a);
    ui.alerts.replaceChildren(...list.map((a) => row(a, now)));
    ui.alerts.hidden = list.length === 0;
  }
  function row(a, now) {
    const isRinging = ringing.has(a.id), left = a.due - now;
    const div = document.createElement('div');
    div.className = 'alert' + (isRinging ? ' ringing' : '');
    const icon = document.createElement('span');
    icon.textContent = ICONS[a.kind] || ICONS.timer;
    const when = document.createElement('span');
    when.className = 'left';
    when.textContent = isRinging ? 'now'
      : a.kind === 'timer' || left < 3600e3 ? countdown(left)
      : new Date(a.due - skew).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
    const label = document.createElement('span');
    label.className = 'label'; label.textContent = a.label;
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.textContent = isRinging ? 'Stop' : '✕';
    btn.title = isRinging ? 'Silence' : 'Cancel';
    btn.addEventListener('click', () => dismiss(a.id));
    div.append(icon, when, label, btn);
    return div;
  }

  function quiet(id) { const r = ringing.get(id); if (r) clearTimeout(r.timer); ringing.delete(id); }
  async function dismiss(id) {
    quiet(id);
    list = list.filter((a) => a.id !== id);
    render(); Media.level();
    try { await fetch(`/api/alerts/${encodeURIComponent(id)}/done`, withDevice({ method: 'POST' })); } catch { /* retried by refresh */ }
  }

  function ring(a) {
    const state = { rings: 0, timer: 0 };
    ringing.set(a.id, state);
    Media.level();
    if (Media.agent) return;           // the desktop agent makes the noise; this page offers Stop
    const again = () => {
      if (!ringing.has(a.id)) return;
      Sound.chime();
      if (state.rings < SPOKEN) announce(a.id);
      if (++state.rings >= RINGS) { dismiss(a.id); return; }
      state.timer = setTimeout(again, EVERY_MS);
    };
    again();
  }

  async function announce(id) {
    if (Turn.busy) return;             // mid-reply: the chime is enough
    try {
      const r = await fetch(`/api/alerts/${encodeURIComponent(id)}/speak`, withDevice({ method: 'POST' }));
      if (!r.ok) return;
      const bytes = new Uint8Array(await r.arrayBuffer());
      if (bytes.length < 2) return;
      Bubble.show('', b64text(r.headers.get('X-Skippy-Reply')));
      Bubble.fadeLater();
      if (listener && mic.on) listener.hold();          // don't transcribe the announcement
      const src = Sound.playPcm(bytes, 0.9);            // after the chime
      src.addEventListener('ended', () => { if (listener && mic.on && mood === 'idle') listener.release(); });
    } catch { /* the chime still rings */ }
  }

  setInterval(render, 1000);
  setInterval(refresh, 15000);
  return { refresh, ringing: () => ringing.size, silenceAll() { for (const id of [...ringing.keys()]) dismiss(id); } };
})();

// ---------------------------------------------------------------------------------------------
// Tap-to-record, for browsers without speech recognition: tap to start, tap again to send.
const Recorder = (() => {
  const LIMIT_MS = 30000;
  let rec = null, chunks = [], stream = null, limitTimer = 0;
  const mimeType = () => ['audio/webm;codecs=opus', 'audio/webm', 'audio/mp4', 'audio/aac']
    .find((t) => window.MediaRecorder && MediaRecorder.isTypeSupported(t)) || '';
  async function begin() {
    if (Turn.busy || rec) return;
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) { showStatus('mic needs HTTPS'); return; }
    try { stream = await navigator.mediaDevices.getUserMedia({ audio: true }); } catch { showStatus('mic blocked'); return; }
    chunks = [];
    const type = mimeType();
    try { rec = new MediaRecorder(stream, type ? { mimeType: type } : undefined); } catch { rec = new MediaRecorder(stream); }
    rec.ondataavailable = (e) => { if (e.data && e.data.size) chunks.push(e.data); };
    rec.onstop = finish;
    rec.start();
    limitTimer = setTimeout(end, LIMIT_MS);
    ui.mic.classList.add('recording'); ui.micLabel.textContent = 'Send';
    setMood('listening');
  }
  function end() {
    clearTimeout(limitTimer);
    if (rec && rec.state !== 'inactive') rec.stop();
    ui.mic.classList.remove('recording'); ui.micLabel.textContent = 'Talk';
  }
  function finish() {
    if (stream) stream.getTracks().forEach((t) => t.stop());
    stream = null; rec = null;
    const blob = new Blob(chunks, { type: (chunks[0] && chunks[0].type) || 'audio/webm' });
    if (blob.size < 800) { setMood('idle'); return; }    // a tap, not speech
    converse(blob);
  }
  return { toggle() { if (rec) end(); else begin(); } };
})();

// ---------------------------------------------------------------------------------------------
// Controls, fan notice, start-up.
function hideTip() { ui.tip.classList.add('gone'); ui.mic.classList.remove('nudge'); }

ui.mic.addEventListener('click', () => {
  hideTip(); unlockAudio();
  if (listener) setMic(!mic.on);
  else if (!Turn.busy) Recorder.toggle();
});
ui.halt.addEventListener('click', interrupt);
ui.typeBtn.addEventListener('click', () => { ui.typebox.hidden = false; ui.typeText.focus(); });
ui.typeClose.addEventListener('click', () => { ui.typebox.hidden = true; ui.typeText.value = ''; });
ui.typebox.addEventListener('submit', (e) => {
  e.preventDefault();
  const text = ui.typeText.value.trim();
  if (!text) return;
  ui.typeText.value = ''; ui.typebox.hidden = true;
  hideTip(); unlockAudio();
  converse(text);
});

function noticeAccepted() { return prefs.get('skippy.notice', '') === '1'; }
ui.gate.hidden = noticeAccepted();
ui.gateOk.addEventListener('click', () => {
  prefs.set('skippy.notice', '1');
  ui.gate.hidden = true;
  unlockAudio();                       // this click counts as the gesture browsers want for sound
  if (listener && mic.on) listener.start();
});
// Browsers only allow sound after a tap or click: unlock on the first one anywhere.
document.addEventListener('pointerdown', unlockAudio, { once: true });

Wake.render();
if (listener) {
  ui.tip.textContent = 'Say "Skippy" and then your question. Tap the mic to mute, or ⌨ to type.';
  setMic(mic.on);
} else {
  ui.micLabel.textContent = 'Talk';
  ui.tip.textContent = 'Tap Talk and speak, then tap again to send. Or use ⌨ to type.';
  ui.mic.classList.add('nudge');
}
Speech.render();
Speech.load();
setInterval(() => Speech.load(), 60000);
showStatus();
Alerts.refresh();
if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => {});
