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
    res.setHeader('Content-Type', mime[path.extname(file)] || 'application/octet-stream');
    res.setHeader('Cross-Origin-Opener-Policy', 'same-origin');
    res.setHeader('Cross-Origin-Embedder-Policy', 'require-corp');
    res.setHeader('Cross-Origin-Resource-Policy', 'same-origin');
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
    try {
      await page.waitForFunction(() => /^Ready/.test(document.getElementById('status')?.textContent || ''), null, { timeout: 60000 });
    } catch (err) {
      const diagnostics = await page.evaluate(() => ({ status: document.getElementById('status')?.textContent, isolated: crossOriginIsolated, resources: performance.getEntriesByType('resource').filter(x => x.responseStatus >= 400).map(x => ({ name: x.name, status: x.responseStatus })) }));
      throw new Error('TinyASR engine did not become ready: ' + JSON.stringify(diagnostics) + '\\n' + err.message);
    }
    const modelIndex = await page.evaluate(() => Number([...document.querySelector('#model').options].find(o => /Persian/i.test(o.text))?.value));
    if (modelIndex < 0) throw new Error('Persian model option is missing');
    const started = Date.now();
    await page.evaluate(async i => { await getModel(i); }, modelIndex);
    const modelLoadMs = Date.now() - started;
    const state = await page.evaluate(() => ({
      loaded: Object.keys(loaded), ready, threads, isolated: crossOriginIsolated,
      hardwareConcurrency: navigator.hardwareConcurrency, status: document.getElementById('status').textContent
    }));
    if (!state.loaded.some(x => x === 'fa.tzf')) throw new Error('Persian model did not reach loaded state: ' + JSON.stringify(state));
    if (!state.isolated) throw new Error('COOP/COEP isolation is unavailable; shared-memory WebAssembly threads cannot run: ' + JSON.stringify(state));
    if (Math.min(4, state.hardwareConcurrency || 1) > 1 && state.threads < 2)
      throw new Error('TinyASR did not start its multi-threaded engine: ' + JSON.stringify(state));
    const reset = await page.evaluate(() => {
      paras = [[{ text: 'PREVIOUS_SESSION_TEXT', join: false }]];
      renderFrozen();
      show();
      document.getElementById('clear').click();
      return { output: document.getElementById('out').textContent, frozenCount: paras.flat().length };
    });
    if (reset.output.includes('PREVIOUS_SESSION_TEXT') || reset.frozenCount !== 0)
      throw new Error('TinyASR clear-session regression: ' + JSON.stringify(reset));
    await page.evaluate(() => new Promise((resolve, reject) => {
      const timeout = setTimeout(() => reject(new Error('TinyASR session stop timed out')), 15000);
      const done = ev => {
        if (ev.data?.type === 'error') { clearTimeout(timeout); worker.removeEventListener('message', done); reject(new Error(ev.data.text)); }
        if (ev.data?.type === 'stopped') { clearTimeout(timeout); worker.removeEventListener('message', done); resolve(); }
      };
      worker.addEventListener('message', done);
      worker.postMessage({ type: 'start', file: 'fa.tzf', lang: 'fa' });
      worker.postMessage({ type: 'audio', x: new Float32Array(16000) });
      worker.postMessage({ type: 'stop' });
    }));
    console.log(JSON.stringify({ result: 'PASS', engineReady: true, persianModelLoaded: true, modelLoadMs, crossOriginIsolated: state.isolated, engineThreads: state.threads, silenceSession: 'PASS', status: state.status }, null, 2));
  } finally {
    await browser.close();
    server.close();
  }
})().catch(err => { console.error(err.stack || err); process.exit(1); });
