"use strict";
// No browser profiles, audio, registration or installed programs are touched.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawnSync} = require('node:child_process');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'build', 'browser-tests', new Date().toISOString().replace(/[:.]/g, '-'));
fs.mkdirSync(output, {recursive:true});
const files = ['tests/extension_captions.test.cjs','tests/offscreen_capture.test.cjs','tests/extension_ui.test.cjs'];
const result = spawnSync(process.execPath, ['--test','--test-reporter=tap', ...files], {cwd:root,encoding:'utf8',timeout:120000,maxBuffer:16*1024*1024});
const log = (result.stdout || '') + (result.stderr || '');
fs.writeFileSync(path.join(output,'tests.tap'),log);
const count = name => Number(log.match(new RegExp('^# '+name+' (\\d+)$','m'))?.[1] ?? 0);
const sourceHashes = Object.fromEntries(['extension-captions/panel.js','extension-captions/offscreen.js','extension-captions/service-worker.js','extension-captions/manifest.json'].map(p => [p,crypto.createHash('sha256').update(fs.readFileSync(path.join(root,p))).digest('hex')]));
const report = {at:new Date().toISOString(),kind:'simulated-browser-regression',passed:result.status===0 && count('pass')>0,counts:{pass:count('pass'),fail:count('fail'),skipped:count('skipped')},error:result.error?.message || null,sourceHashes,
 realBrowser:{status:'not-run',reason:'This runner uses mocked browser/native/audio interfaces. It does not prove Edge permission, installation persistence, real sound, or translated subtitles.'}};
fs.writeFileSync(path.join(output,'report.json'),JSON.stringify(report,null,2));
console.log(JSON.stringify({report:path.join(output,'report.json'),...report},null,2));
process.exitCode=report.passed?0:1;
