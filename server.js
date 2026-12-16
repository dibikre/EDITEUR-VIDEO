import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';

const port = Number(process.env.PORT || 3000);
const host = '0.0.0.0';

const serverRoot = process.cwd();
const csharpRoot = path.join(serverRoot, 'src', 'VideoSplitter');

function listSourceFiles(dir, base = dir) {
  if (!fs.existsSync(dir)) return [];
  const entries = fs.readdirSync(dir, { withFileTypes: true });
  const files = [];
  for (const entry of entries) {
    if (entry.name === 'bin' || entry.name === 'obj') continue;
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      files.push(...listSourceFiles(full, base));
    } else {
      files.push(path.relative(base, full).replaceAll('\\', '/'));
    }
  }
  return files.sort();
}

function escapeHtml(str) {
  return str
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url || '/', `http://${req.headers.host || 'localhost'}`);

  if (url.pathname === '/health' || url.pathname === '/api/health') {
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify({ ok: true }));
    return;
  }

  if (url.pathname === '/api/source') {
    const rel = url.searchParams.get('file') || '';
    const resolved = path.resolve(csharpRoot, rel);
    const relativeToRoot = path.relative(csharpRoot, resolved);
    if (!rel || relativeToRoot.startsWith('..') || path.isAbsolute(relativeToRoot) || !fs.existsSync(resolved) || fs.statSync(resolved).isDirectory()) {
      res.writeHead(404, { 'Content-Type': 'application/json; charset=utf-8' });
      res.end(JSON.stringify({ error: 'Fichier introuvable.' }));
      return;
    }
    const content = fs.readFileSync(resolved, 'utf8');
    res.writeHead(200, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end(content);
    return;
  }

  const files = listSourceFiles(csharpRoot);
  const fileItems = files
    .map((f) => `<li><button type="button" class="file-btn" data-file="${escapeHtml(f)}"><code>src/VideoSplitter/${escapeHtml(f)}</code></button></li>`)
    .join('\n');

  res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
  res.end(`<!doctype html>
<html lang="fr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>VideoSplitter — Projet C# Avalonia (.NET 10)</title>
  <style>
    * { box-sizing: border-box; }
    body { margin: 0; font-family: "Segoe UI", system-ui, sans-serif; background: #121417; color: #EDF0F5; padding: 24px; }
    .container { max-width: 1120px; margin: 0 auto; display: grid; gap: 16px; }
    .card { background: #1A1D23; border: 1px solid #2E3440; border-radius: 8px; padding: 20px; }
    h1 { margin: 0 0 8px; font-size: 20px; }
    p { color: #9AA3B2; line-height: 1.5; margin: 8px 0; }
    pre { background: #090A0C; border: 1px solid #2E3440; border-radius: 6px; padding: 12px 14px; overflow-x: auto; color: #EDF0F5; font-family: Consolas, monospace; font-size: 12.5px; margin: 10px 0 0; }
    ul { columns: 2; gap: 20px; padding-left: 0; list-style: none; margin: 12px 0 0; }
    @media (max-width: 760px) { ul { columns: 1; } }
    li { margin-bottom: 4px; break-inside: avoid; }
    .file-btn { background: transparent; border: 1px solid transparent; border-radius: 4px; padding: 3px 6px; cursor: pointer; text-align: left; width: 100%; }
    .file-btn:hover, .file-btn.active { background: #22262E; border-color: #2E3440; }
    code { color: #60A5FA; font-family: Consolas, monospace; font-size: 12px; }
    .viewer-header { display: flex; justify-content: space-between; align-items: center; gap: 12px; }
    #viewer { max-height: 460px; overflow: auto; }
  </style>
</head>
<body>
  <div class="container">
    <div class="card">
      <h1>VideoSplitter — Application Desktop C# / Avalonia UI (.NET 10)</h1>
      <p>Projet Windows x64 (C# / .NET 10 / Avalonia 11.3 / LibVLCSharp / FFmpeg). Compilation et exécution en local sous Windows :</p>
      <pre>dotnet build "src\\VideoSplitter\\VideoSplitter.csproj"
dotnet run --project "src\\VideoSplitter\\VideoSplitter.csproj"</pre>
    </div>

    <div class="card">
      <div class="viewer-header">
        <strong>Fichiers sources C# / AXAML (${files.length})</strong>
        <span id="selected-file" style="color:#9AA3B2;font-size:12px;">Cliquez sur un fichier pour l'afficher</span>
      </div>
      <ul>${fileItems}</ul>
    </div>

    <div class="card" id="viewer-card" style="display:none;">
      <div class="viewer-header">
        <strong id="viewer-title"></strong>
      </div>
      <pre id="viewer"></pre>
    </div>
  </div>
  <script>
    const buttons = document.querySelectorAll('.file-btn');
    const viewerCard = document.getElementById('viewer-card');
    const viewerTitle = document.getElementById('viewer-title');
    const viewer = document.getElementById('viewer');
    const selectedFile = document.getElementById('selected-file');

    for (const btn of buttons) {
      btn.addEventListener('click', async () => {
        const file = btn.getAttribute('data-file');
        for (const b of buttons) b.classList.remove('active');
        btn.classList.add('active');
        selectedFile.textContent = 'src/VideoSplitter/' + file;
        viewerTitle.textContent = 'src/VideoSplitter/' + file;
        viewer.textContent = 'Chargement...';
        viewerCard.style.display = 'block';
        try {
          const res = await fetch('/api/source?file=' + encodeURIComponent(file));
          if (!res.ok) throw new Error('Erreur ' + res.status);
          viewer.textContent = await res.text();
        } catch (err) {
          viewer.textContent = 'Impossible de charger le fichier : ' + err.message;
        }
      });
    }
  </script>
</body>
</html>`);
});

server.listen(port, host, () => {
  console.log(`VideoSplitter C# workspace server listening on http://${host}:${port}`);
});
