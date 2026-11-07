"use strict";
const fs=require('node:fs'),path=require('node:path'),{spawnSync}=require('node:child_process');
const root=path.resolve(__dirname,'..');
const dir=fs.mkdtempSync(path.join(root,'build','browser-mutation-'));
fs.mkdirSync(path.join(dir,'extension-captions'));fs.mkdirSync(path.join(dir,'tests'));
fs.copyFileSync(path.join(root,'tests/offscreen_capture.test.cjs'),path.join(dir,'tests/offscreen_capture.test.cjs'));
const original=fs.readFileSync(path.join(root,'extension-captions/offscreen.js'),'utf8');
const needle='await nativeCommand("ensure_runtime");';
if(!original.includes(needle))throw new Error('Mutation no longer matches; review the test rather than silently skipping.');
function run(source){
 fs.writeFileSync(path.join(dir,'extension-captions/offscreen.js'),source);
 return spawnSync(process.execPath,['--test','--test-reporter=tap','--test-name-pattern=a user start launches a missing runtime','tests/offscreen_capture.test.cjs'],{cwd:dir,encoding:'utf8',timeout:15000});
}
const good=run(original),bad=run(original.replace(needle,'/* deliberate regression: missing runtime is not started */'));
fs.writeFileSync(path.join(dir,'baseline.log'),(good.stdout||'')+(good.stderr||''));
fs.writeFileSync(path.join(dir,'mutation.log'),(bad.stdout||'')+(bad.stderr||''));
const ok=good.status===0&&bad.status===1&&!bad.error&&/not ok/.test(bad.stdout||'');
fs.writeFileSync(path.join(dir,'report.json'),JSON.stringify({passed:ok,baseline:good.status,mutant:bad.status,originalProductFilesModified:false},null,2));
console.log(JSON.stringify({passed:ok,evidence:dir}));process.exitCode=ok?0:1;
