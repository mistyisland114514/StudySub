/* Real browser rendering/interaction of the production panel. Only browser/native
   services are replaced: this check never captures audio or reads a user profile. */
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require(process.env.STUDYSUB_PLAYWRIGHT_MODULE || 'playwright');
const root = path.resolve(__dirname, '..');
const panelRoot = path.join(root, 'extension-captions');
const output = path.join(root, 'build', 'theme-acceptance', 'browser');
fs.mkdirSync(output, { recursive: true });
const mime = { '.html':'text/html; charset=utf-8', '.js':'text/javascript; charset=utf-8', '.css':'text/css; charset=utf-8', '.svg':'image/svg+xml', '.png':'image/png', '.otf':'font/otf' };
const server = http.createServer((req, res) => {
  const file = path.resolve(panelRoot, '.' + new URL(req.url, 'http://localhost').pathname);
  if (!file.startsWith(panelRoot + path.sep)) { res.writeHead(403); res.end(); return; }
  if (req.url === '/favicon.ico') { res.writeHead(204); res.end(); return; }
  fs.readFile(file, (error, bytes) => {
    res.writeHead(error ? 404 : 200, { 'Content-Type':mime[path.extname(file)] || 'application/octet-stream' });
    res.end(error ? 'Not found' : bytes);
  });
});
let browser;
const report = { kind:'real-browser-theme-ui-with-isolated-services', passed:[], errors:[], audioTested:false, nativeMessagingTested:false };
(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  browser = await chromium.launch({ channel:process.env.STUDYSUB_BROWSER_CHANNEL || 'msedge', headless:true });
  const context = await browser.newContext();
  await context.addInitScript(() => {
    const event = () => ({ addListener(){}, removeListener(){} });
    const ports = [];
    const tab = { id:7, windowId:1, title:'示例课程 · Theme check', url:'https://example.test/lesson' };
    globalThis.chrome = { runtime:{ id:'isolated-theme-check', onMessage:event(),
      sendMessage:async m => {
        if (m.type === 'theme-set') ports.forEach(p => p.listener?.({ type:'theme_state', theme:m.theme, themeRevision:1, accepted:true }));
        return { ok:true, running:false };
      },
      connect:() => { const p = { onMessage:{ addListener(fn){ p.listener = fn; } }, onDisconnect:event(), postMessage(){}, disconnect(){} }; ports.push(p); return p; }
    }, tabs:{ query:async()=>[tab], get:async()=>tab, onUpdated:event(), onRemoved:event() } };
  });
  const page = await context.newPage();
  page.on('pageerror', error => report.errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') report.errors.push(message.text()); });
  page.on('response', response => { if (response.status() >= 400) report.errors.push(`${response.status()} ${response.url()}`); });
  const base = `http://127.0.0.1:${server.address().port}/panel.html?tabId=7`;
  await page.goto(base);
  await page.evaluate(() => document.fonts.ready);
  const peer = await context.newPage(); await peer.goto(base + '&mode=float');
  for (const theme of ['crimson-trial', 'electric-heart']) {
    for (const width of [1440, 900, 480, 360]) {
      await page.setViewportSize({ width, height:1000 });
      if (!await page.locator('.theme-menu').getAttribute('open').then(v => v !== null)) await page.locator('.theme-menu summary').click();
      await page.locator('#theme-selector').selectOption(theme);
      await page.waitForFunction(t => document.body.dataset.theme === t, theme);
      await peer.waitForFunction(t => document.body.dataset.theme === t, theme);
      assert.equal(await page.locator('#source-kind').inputValue(), 'browser-tab');
      assert.equal(await page.locator('#start').isEnabled(), true);
      assert.equal(await page.locator('#pause').isEnabled(), false);
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth > innerWidth);
      assert.equal(overflow, false, `${theme} ${width}: page overflows horizontally`);
      for (const id of ['theme-selector', 'start', 'pause', 'stop', 'source-kind', 'tab-list']) {
        const box = await page.locator('#' + id).boundingBox();
        assert.ok(box && box.x >= 0 && box.x + box.width <= width + 1, `${id} clipped at ${width}`);
      }
      await page.locator('.theme-menu summary').click();
      await page.evaluate(() => {
        document.getElementById('source').textContent = 'But what truly matters is not whether we fall, but whether we choose to rise again.';
        document.getElementById('chinese').textContent = '但真正重要的不是我们是否会跌倒，而在于我们是否选择再次站起来。';
        document.getElementById('status').textContent = '主题外观检查 · 示例字幕，未采集声音';
      });
      await page.screenshot({ path:path.join(output, `${theme}-${width}.png`), fullPage:true });
      report.passed.push(`${theme} ${width}px: selection, live cross-window storage, controls, layout, screenshot`);
    }
    await page.reload();
    await page.waitForFunction(t => document.body.dataset.theme === t, theme);
    report.passed.push(`${theme}: retained after reload`);
  }
  await page.locator('.theme-menu summary').click();
  await page.locator('#theme-selector').selectOption('light-gray');
  assert.equal(await page.evaluate(() => getComputedStyle(document.querySelector('.shell'), '::after').content), 'none');
  await page.locator('.theme-menu summary').click();
  await page.screenshot({ path:path.join(output, 'restored-light-gray-360.png'), fullPage:true });
  report.passed.push('Original light theme restored with no ornamental layer');
  assert.deepEqual(report.errors, [], 'Browser console or asset errors');
  console.log(`PASS ${report.passed.length} browser theme checks; 0 console/asset errors`);
})().catch(error => { report.errors.push(error.stack); console.error(error); process.exitCode = 1; }).finally(async () => {
  if (browser) await browser.close();
  server.close();
  fs.writeFileSync(path.join(output, 'report.json'), JSON.stringify(report, null, 2));
});
