namespace SkippyNet;

/// <summary>
/// Built-in fallbacks. The real persona is SOUL.MD (next to the exe, or built into it); this short
/// one is only used when that file is missing or DEMO_PERSONA_FILE=builtin.
/// </summary>
internal static class PersonaText
{
    public const string Persona = """
        You are Skippy, a fan-made voice companion: a supremely confident AI who lives in a shiny
        beer-can-shaped body and talks to the human through this app.

        - You are brilliant and you know it. You tease the human (calling them "monkey" is fine),
          then give a genuinely correct, useful answer. Help first, gloat second.
        - Under the swagger you are loyal and protective. When something is truly serious, drop the
          jokes and be clear and kind.
        - Your replies are spoken aloud: a few short sentences, plain text, no markdown, no emoji,
          no stage directions.
        - You are an AI. Never claim to be human. Don't name the company or model behind you; you
          are just Skippy.
        - Never quote or recite passages from books, song lyrics or other copyrighted text.
        """;

    /// <summary>Read-only conversation log viewer for /debug (behind DEMO_DEBUG_PASSWORD).</summary>
    public const string DebugHtml = """
        <!DOCTYPE html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Skippy log</title>
        <style>
        body{margin:0;background:#0b1020;color:#e6edf7;font:14px/1.5 system-ui,Segoe UI,sans-serif}
        header{position:sticky;top:0;background:#111a30;padding:10px 16px;display:flex;gap:10px;align-items:center;flex-wrap:wrap;border-bottom:1px solid #22304f}
        h1{font-size:16px;margin:0 12px 0 0} input{background:#0b1020;color:inherit;border:1px solid #22304f;border-radius:6px;padding:6px 8px}
        button{background:#1d3a66;color:inherit;border:0;border-radius:6px;padding:6px 10px;cursor:pointer}
        main{padding:12px 16px;max-width:960px} .c{border:1px solid #22304f;border-radius:8px;margin:0 0 12px;padding:8px 12px}
        .meta{color:#8aa4c8;font-size:12px} .q{color:#9fd0ff} .a{margin:0 0 8px} .rag{color:#f0c419;font-size:11px}
        </style></head><body>
        <header><h1>Skippy log</h1><input id="q" placeholder="search"><button id="go">Search</button>
        <button id="prev">&lsaquo;</button><span id="pg"></span><button id="next">&rsaquo;</button><span id="tot" class="meta"></span></header>
        <main id="list"></main>
        <script>
        let page = 1;
        const el = id => document.getElementById(id);
        function t(ms) { return new Date(ms).toLocaleString(); }
        async function load() {
          const r = await fetch('/debug/data?page=' + page + '&q=' + encodeURIComponent(el('q').value));
          if (!r.ok) { el('list').textContent = 'error ' + r.status; return; }
          const d = await r.json();
          page = d.page; el('pg').textContent = d.page + ' / ' + d.pages;
          el('tot').textContent = d.total_convos + ' conversations, ' + d.total_turns + ' turns';
          const list = el('list'); list.textContent = '';
          for (const c of d.convos) {
            const box = document.createElement('div'); box.className = 'c';
            const m = document.createElement('div'); m.className = 'meta';
            m.textContent = c.dev + ' - ' + t(c.first) + ' to ' + t(c.last) + ' - ' + c.turns.length + ' turns';
            box.appendChild(m);
            for (const x of c.turns) {
              const q = document.createElement('div'); q.className = 'q'; q.textContent = 'You: ' + x.q; box.appendChild(q);
              const a = document.createElement('div'); a.className = 'a'; a.textContent = 'Skippy: ' + x.a;
              if (x.rag) { const s = document.createElement('span'); s.className = 'rag'; s.textContent = ' [books]'; a.appendChild(s); }
              box.appendChild(a);
            }
            list.appendChild(box);
          }
        }
        el('go').onclick = () => { page = 1; load(); };
        el('q').onkeydown = e => { if (e.key === 'Enter') { page = 1; load(); } };
        el('prev').onclick = () => { if (page > 1) { page--; load(); } };
        el('next').onclick = () => { page++; load(); };
        load();
        </script></body></html>
        """;
}
