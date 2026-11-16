// Particle orb for the panel in the middle of the can.
// Drawn on a 2-D canvas: floating particles,
// lines between near neighbours, "electrons" running along lines while thinking,
// pulled in and pulsing with the voice while speaking.
// Exposes window.SkippyOrb = { setState(name), setAnalyser(node) }.
(function () {
  const canvas = document.getElementById('orb');
  if (!canvas || !canvas.getContext) return;
  const g = canvas.getContext('2d');
  const reduce = window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches;

  const N = 420;                       // fewer than Jplus's 2000: this is a small 2-D canvas
  const pos = new Float32Array(N * 3), vel = new Float32Array(N * 3), phase = new Float32Array(N);
  for (let i = 0; i < N; i++) {
    const th = Math.random() * Math.PI * 2, ph = Math.acos(2 * Math.random() - 1);
    const r = Math.sqrt(Math.random()) * 25;
    pos[i * 3] = r * Math.sin(ph) * Math.cos(th);
    pos[i * 3 + 1] = r * Math.sin(ph) * Math.sin(th);
    pos[i * 3 + 2] = r * Math.cos(ph);
    phase[i] = Math.random() * 1000;
  }

  // Skippy's page states -> Jplus orb states
  const MAP = { idle: 'idle', active: 'idle', listening: 'listening', thinking: 'thinking', speaking: 'speaking' };
  const COL = { idle: [76, 168, 232], listening: [76, 168, 232], thinking: [110, 196, 255], speaking: [90, 184, 240] };
  let state = 'idle', lastState = 'idle';
  let tR = 28, cR = 28, tS = 0.2, cS = 0.2, tB = 0.5, cB = 0.5, tL = 0.15, cL = 0.15, tE = 0, cE = 0;
  let col = [76, 168, 232];
  let spinX = 0, spinY = 0, spinZ = 0, energy = 0, cloudZ = 0, cloudZVel = 0;
  let analyser = null, freq = new Uint8Array(64), bass = 0, mid = 0;
  const electrons = []; let lastSpawn = 0;
  const t0 = performance.now();
  const sx = new Float32Array(N), sy = new Float32Array(N), sd = new Float32Array(N);

  // The canvas is a plain HTML element laid over the can's dark panel (an SVG rect), so it
  // works everywhere and under the page's CSP. Follow the panel whenever the layout changes.
  const panel = document.getElementById('orb-panel');
  function place() {
    if (!panel || !canvas.offsetParent) return;
    const p = panel.getBoundingClientRect(), w = canvas.offsetParent.getBoundingClientRect();
    const inset = Math.max(2, p.width * 0.02);
    const st = canvas.style;
    st.left = (p.left - w.left + inset) + 'px'; st.top = (p.top - w.top + inset) + 'px';
    st.width = Math.max(0, p.width - 2 * inset) + 'px'; st.height = Math.max(0, p.height - 2 * inset) + 'px';
    st.borderRadius = (p.width * 0.12) + 'px';
  }
  function size() {
    place();
    const r = canvas.getBoundingClientRect(), dpr = Math.min(2, window.devicePixelRatio || 1);
    const w = Math.max(1, Math.round(r.width * dpr)), h = Math.max(1, Math.round(r.height * dpr));
    if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
  }

  function frame() {
    requestAnimationFrame(frame);
    if (document.hidden) return;
    size();
    const t = (performance.now() - t0) / 1000;

    switch (state) {
      case 'idle':      tR = 28; tS = 0.2; tB = 0.5;  tL = 0.15; tE = 0; break;
      case 'listening': tR = 22; tS = 0.3; tB = 0.65; tL = 0.4;  tE = 0; break;
      case 'thinking':  tR = 16; tS = 0.5; tB = 0.7;  tL = 1.0;  tE = 0.015; break;
      case 'speaking':  tR = 18; tS = 0.2; tB = 0.7;  tL = 0.8;  tE = 0; break;
    }
    cR += (tR - cR) * 0.02; cS += (tS - cS) * 0.02; cB += (tB - cB) * 0.02;
    cL += (tL - cL) * 0.02; cE += (tE - cE) * 0.02;
    const tc = COL[state]; for (let k = 0; k < 3; k++) col[k] += (tc[k] - col[k]) * 0.015;

    if (state !== lastState) { energy = 1; lastState = state; }
    energy *= 0.985;
    if (energy > 0.05 && !reduce) {
      spinX += energy * 0.012 * Math.sin(t * 1.7);
      spinY += energy * 0.015;
      spinZ += energy * 0.008 * Math.cos(t * 1.3);
    }
    spinY += 0.0015;                   // slow drift so the 2-D view never looks flat

    bass = 0; mid = 0;
    if (analyser) {
      analyser.getByteFrequencyData(freq);
      let b = 0, m = 0;
      for (let i = 0; i < 8; i++) b += freq[i];
      for (let i = 8; i < 24; i++) m += freq[i];
      bass = b / (8 * 255); mid = m / (16 * 255);
    }

    let zT = Math.sin(t * 0.12) * 8;
    if (state === 'thinking') zT = Math.sin(t * 0.3) * 15 + Math.sin(t * 0.9) * 6;
    else if (state === 'speaking') zT = Math.sin(t * 0.15) * 6 - bass * 10;
    cloudZVel += (zT - cloudZ) * 0.008; cloudZVel *= 0.94; cloudZ += cloudZVel;

    // particles (same forces as Jplus)
    for (let i = 0; i < N; i++) {
      const i3 = i * 3; const x = pos[i3], y = pos[i3 + 1], z = pos[i3 + 2], p = phase[i];
      vel[i3]     += Math.sin(t * 0.05 + p) * 0.001 * cS + Math.sin(t * 0.02 + p * 2.1 + y * 0.1) * 0.0008 * cS;
      vel[i3 + 1] += Math.cos(t * 0.06 + p * 1.3) * 0.001 * cS + Math.cos(t * 0.025 + p * 1.7 + z * 0.1) * 0.0008 * cS;
      vel[i3 + 2] += Math.sin(t * 0.055 + p * 0.7) * 0.001 * cS + Math.sin(t * 0.022 + p * 0.9 + x * 0.1) * 0.0008 * cS;
      const d = Math.sqrt(x * x + y * y + z * z) || 0.01;
      const pull = Math.max(0, d - cR) * 0.002 + 0.0003;
      vel[i3] -= x / d * pull; vel[i3 + 1] -= y / d * pull; vel[i3 + 2] -= z / d * pull;
      if (bass > 0.05) { vel[i3] += x / d * bass * 0.02; vel[i3 + 1] += y / d * bass * 0.02; vel[i3 + 2] += z / d * bass * 0.02; }
      if (state === 'speaking' && mid > 0.1) {
        const pu = Math.sin(t * 8 + p);
        vel[i3] += x / d * mid * 0.012 * pu; vel[i3 + 1] += y / d * mid * 0.012 * pu;
      }
      vel[i3] *= 0.992; vel[i3 + 1] *= 0.992; vel[i3 + 2] *= 0.992;
      pos[i3] += vel[i3]; pos[i3 + 1] += vel[i3 + 1]; pos[i3 + 2] += vel[i3 + 2];
    }

    // rotate + perspective-project into the canvas
    const W = canvas.width, H = canvas.height, scale = Math.min(W, H) / 46, cam = 80;
    const cx = Math.cos(spinX), sxr = Math.sin(spinX), cy = Math.cos(spinY), syr = Math.sin(spinY);
    const cz = Math.cos(spinZ), szr = Math.sin(spinZ);
    for (let i = 0; i < N; i++) {
      let x = pos[i * 3], y = pos[i * 3 + 1], z = pos[i * 3 + 2], q;
      q = y * cx - z * sxr; z = y * sxr + z * cx; y = q;
      q = x * cy + z * syr; z = -x * syr + z * cy; x = q;
      q = x * cz - y * szr; y = x * szr + y * cz; x = q;
      const f = cam / Math.max(20, cam - (z + cloudZ));
      sx[i] = W / 2 + x * f * scale; sy[i] = H / 2 + y * f * scale; sd[i] = f;
    }

    g.clearRect(0, 0, W, H);
    g.globalCompositeOperation = 'lighter';
    const rgb = `${col[0] | 0},${col[1] | 0},${col[2] | 0}`;

    // lines between near neighbours (Jplus: 8 units, longer with bass)
    const conns = [];
    if (cL > 0.01) {
      const md = 8 * (1 + bass * 0.5), md2 = md * md;
      g.strokeStyle = `rgba(${rgb},${Math.min(1, cL * 0.3)})`;
      g.lineWidth = Math.max(0.5, scale * 0.08);
      g.beginPath();
      for (let i = 0; i < N; i++) {
        const i3 = i * 3;
        for (let j = i + 1; j < N; j++) {
          const j3 = j * 3, dx = pos[j3] - pos[i3], dy = pos[j3 + 1] - pos[i3 + 1], dz = pos[j3 + 2] - pos[i3 + 2];
          if (dx * dx + dy * dy + dz * dz < md2) {
            g.moveTo(sx[i], sy[i]); g.lineTo(sx[j], sy[j]);
            if (conns.length < 400) conns.push(i, j);
          }
        }
      }
      g.stroke();
    }

    // particles
    g.fillStyle = `rgba(${rgb},${Math.min(1, cB + 0.2 + bass * 0.08)})`;
    const ps = Math.max(1, scale * (0.4 + bass * 0.05));
    for (let i = 0; i < N; i++) { const s = ps * sd[i]; g.fillRect(sx[i] - s / 2, sy[i] - s / 2, s, s); }

    // electrons while thinking: one a second, at most three, 2-4 s each
    if (conns.length && cE > 0.005 && electrons.length < 3 && t - lastSpawn > 1) {
      const k = (Math.random() * (conns.length / 2)) | 0;
      electrons.push({ a: conns[k * 2], b: conns[k * 2 + 1], t: 0, sp: 0.003 + Math.random() * 0.003 });
      lastSpawn = t;
    }
    g.fillStyle = '#fff';
    for (let e = electrons.length - 1; e >= 0; e--) {
      const el = electrons[e]; el.t += el.sp;
      if (el.t >= 1) { electrons.splice(e, 1); continue; }
      const x = sx[el.a] + (sx[el.b] - sx[el.a]) * el.t, y = sy[el.a] + (sy[el.b] - sy[el.a]) * el.t;
      g.beginPath(); g.arc(x, y, Math.max(1.2, scale * 0.45), 0, Math.PI * 2); g.fill();
    }
    g.globalCompositeOperation = 'source-over';
  }
  requestAnimationFrame(frame);

  window.SkippyOrb = {
    setState(name) { state = MAP[name] || 'idle'; },
    setAnalyser(a) { analyser = a; if (a) freq = new Uint8Array(a.frequencyBinCount); },
  };
})();
