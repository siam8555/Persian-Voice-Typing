const http = require('http');
const fs = require('fs');
const path = require('path');
const { chromium } = require('playwright');

const root = path.resolve(process.argv[2] || 'src/PersianVoiceTyping/TinyASR');
const mime = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.wasm': 'application/wasm', '.gz': 'application/gzip', '.onnx': 'application/octet-stream' };
const server = http.createServer((req, res) => {
  const pathname = decodeURIComponent(new URL(req.url, 'http://127.0.0.1').pathname);
  const file = path.resolve(root, '.' + pathname);
  if (!file.startsWith(root + path.sep) && file !== path.join(root, 'web', 'index.html')) { res.writeHead(403).end(); return; }
  fs.readFile(file, (err, data) => {
    if (err) { res.writeHead(404).end(String(err)); return; }
    res.setHeader('Cross-Origin-Opener-Policy', 'same-origin');
    res.setHeader('Cross-Origin-Embedder-Policy', 'require-corp');
    res.setHeader('Content-Type', mime[path.extname(file)] || 'application/octet-stream');
    res.end(data);
  });
});

(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const address = server.address();
  const browser = await chromium.launch({ headless: true, args: ['--enable-features=SharedArrayBuffer'] });
  try {
    const page = await browser.newPage();
    page.on('console', msg => { if (msg.type() === 'error') console.error('[browser]', msg.text()); });
    page.on('pageerror', err => console.error('[pageerror]', err.stack || err));
    await page.goto(`http://127.0.0.1:${address.port}/web/index.html`, { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => /^Ready/.test(document.getElementById('status')?.textContent || ''), null, { timeout: 120000 });
    const modelIndex = await page.evaluate(() => [...document.querySelector('#model').options].findIndex(o => /Persian/i.test(o.text)));
    if (modelIndex < 0) throw new Error('Persian model option is missing');
    const started = Date.now();
    await page.evaluate(async i => { await getModel(i); }, modelIndex);
    const modelLoadMs = Date.now() - started;
    const state = await page.evaluate(() => ({ loaded: Object.keys(loaded), ready, status: document.getElementById('status').textContent }));
    if (!state.loaded.some(x => x === 'fa.tzf')) throw new Error('Persian model did not reach loaded state: ' + JSON.stringify(state));
    await page.evaluate(() => {
      worker.postMessage({ type: 'start', file: 'fa.tzf', lang: 'fa' });
      worker.postMessage({ type: 'audio', x: new Float32Array(16000) });
      worker.postMessage({ type: 'stop' });
    });
    await page.waitForFunction(() => window.__pvtTestStopped === true, null, { timeout: 15000 }).catch(async () => {
      await page.evaluate(() => new Promise((resolve, reject) => {
        const old = worker.onmessage;
        const timeout = setTimeout(() => reject(new Error('TinyASR session stop timed out')), 15000);
        worker.addEventListener('message', function done(ev) {
          if (ev.data?.type === 'stopped') { clearTimeout(timeout); worker.removeEventListener('message', done); resolve(); }
        });
        worker.onmessage = old;
      }));
    });
    console.log(JSON.stringify({ result: 'PASS', engineReady: true, persianModelLoaded: true, modelLoadMs, silenceSession: 'PASS', status: state.status }, null, 2));
  } finally {
    await browser.close();
    server.close();
  }
})().catch(err => { console.error(err.stack || err); process.exit(1); });
