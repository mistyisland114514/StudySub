const test=require('node:test');const assert=require('node:assert/strict');const fs=require('node:fs');const vm=require('node:vm');
function audibleBuffer(){const samples=new Int16Array(50);samples[0]=4096;return samples.buffer;}
function event(){const listeners=[];return{listeners,addListener:f=>listeners.push(f),fire:(...args)=>listeners.forEach(f=>f(...args))};}
function fixture({active=7,query='?tabId=7',resetFailure=false,holdAck=false,delayPause=false,missingHost=false,stopFailure=false,stopStillRunning=false,dependencyReadiness='ready',mediaFailure=false,claimFailure=false,startFailure=false,systemDark=false,activeSession=null,denyCapture=false}={}){
 const elements=new Map();function element(id){if(!elements.has(id))elements.set(id,{disabled:false,hidden:false,textContent:'',value:id==='source-kind'?'browser-tab':id==='source-list'?'':'md',children:[],replaceChildren(...children){this.children=children;},addEventListener(name,fn){this['on'+name]=fn;},click(){},setAttribute(){}});return elements.get(id);}
 const calls=[],connections=[];let failMedia=mediaFailure;const tabs={onRemoved:event(),onUpdated:event(),get:async id=>({id,windowId:91,title:'Synthetic lesson',url:'https://example.test/synthetic'}),update:async(id,options)=>{calls.push(['activate',id]);active=id;return{id,windowId:91};},query:async options=>{calls.push(['query',options]);return[{id:active,windowId:91,index:0,url:'https://example.test/synthetic',title:'Synthetic lesson'}];}};
 let stoppedTracks=0,trackStopped=false,native,processor,played=0,now=1000,tick,contextInstances=0,fakePaused=false; class Clock extends Date {static now(){return now;}}
 const track={stop(){if(!trackStopped){trackStopped=true;stoppedTracks++;}},readyState:'live'};const stream={getAudioTracks:()=>[track],getTracks:()=>[track]};
 const runtime={lastError:null,onMessage:event(),sendMessage:async message=>{calls.push(['runtime-message',message]);if(message?.type==='capture-tab-stream-id'){calls.push(['capture-request',message]);return{ok:true,streamId:'synthetic-stream'};}if(message?.type==='offscreen-command'&&message.operation==='start-tab'){calls.push(['capture-request',{tabId:message.tabId}]);if(denyCapture)return{ok:false,code:'capture_permission',error:'请点击 Edge 工具栏上的 StudySub 图标授权'};calls.push(['media',{audio:{},video:false}]);const ctx=new Context();await ctx.audioWorklet.addModule('pcm-worklet.js');const src=ctx.createMediaStreamSource();src.connect(ctx.destination);await ctx.resume();processor=new Worklet();calls.push(['offscreen-start',message]);native?.postMessage({type:'start',source_kind:'browser-tab',source_token:'synthetic-browser-tab',sample_rate:48000,title:message.recordTitle});return{ok:true,sessionId:'synthetic-session'};}if(message?.type==='offscreen-command'&&message.operation==='stop-save'){track.stop();native?.postMessage({type:'stop_save',session_id:'synthetic-session'});return{ok:true,snapshot:{running:false,total:1,records:[{source:'Final synthetic sentence.',chinese:'最终合成译文。'}]}};}if(message?.type==='offscreen-command'&&message.operation==='pause'){fakePaused=!!message.paused;return{ok:true,paused:fakePaused};}if(message?.type==='offscreen-command'&&message.operation==='get-state')return{ok:true,running:false};return{ok:true};},connect(info){const name=typeof info==='string'?info:info?.name;const port={name,onMessage:event(),onDisconnect:event(),postMessage(message){calls.push(['port-message',name,message]);},disconnect(){calls.push(['lease-close',name]);}};if(name==='capture-owner')queueMicrotask(()=>port.onMessage.fire({granted:true}));return port;},connectNative(name){calls.push(['native',name]);native={onMessage:event(),onDisconnect:event(),disconnect(){calls.push(['native-close']);},postMessage(message){calls.push(['message',message]);if(message.type==='reset'&&resetFailure){queueMicrotask(()=>native.onMessage.fire({type:'reset',data:{ok:false,error:'Synthetic reset failure'}}));return;}if((message.type==='stop'||message.type==='stop_save')&&stopFailure){queueMicrotask(()=>native.onMessage.fire({type:message.type,data:{ok:false,error:'Synthetic save failure'}}));return;}if(message.type==='claim_pending'&&claimFailure){queueMicrotask(()=>native.onMessage.fire({type:'claim_pending',data:{ok:false,error:'Synthetic claim failure'}}));return;}if(message.type==='start'&&startFailure){queueMicrotask(()=>native.onMessage.fire({type:'error',error:'Synthetic start failure'}));return;}if(message.type==='hello'&&missingHost){runtime.lastError={message:'Specified native messaging host not found.'};queueMicrotask(()=>native.onDisconnect.fire());return;}if(message.type==='audio'){if(!holdAck)queueMicrotask(()=>native.onMessage.fire({type:'ack',request_id:message.request_id}));return;}if(message.type==='snapshot')return;const respond=()=>{if(message.type==='pause')fakePaused=!fakePaused;else if(message.type==='set_paused')fakePaused=!!message.paused;native.onMessage.fire(message.type==='hello'?{type:'hello',active_session:activeSession}:message.type==='start'?{type:'started',data:{session_id:'synthetic-session'}}:message.type==='sources'?{type:'sources',data:{sources:[{token:'synthetic-'+message.source_kind,kind:message.source_kind,label:'Synthetic '+message.source_kind}]}}:message.type==='dependencies'?{type:'dependencies',data:{readiness:dependencyReadiness,missing:dependencyReadiness==='ready'?[]:[{code:'vb-cable-playback',message:'No CABLE'}],unknown:[]}}:message.type==='setup'?{type:'setup',data:{ok:true}}:message.type==='export'?{type:'export',data:{ok:true,content:'c3ludGhldGlj',format:message.format}}:{type:message.type,data:{ok:true,paused:fakePaused,pinned:message.enabled,...((message.type==='stop'||message.type==='stop_save')?{snapshot:{running:stopStillRunning,total:1,records:[{source:'Final synthetic sentence.',chinese:'最终合成译文。'}]}}:{})}});};if(message.type==='pause'&&delayPause)setTimeout(respond,20);else queueMicrotask(respond);}};return native;}};
 class Context{constructor(){contextInstances++;this.sampleRate=48000;this.destination={};this.audioWorklet={addModule:async()=>{}};}async resume(){}createMediaStreamSource(){return{connect:target=>{if(target===this.destination)played++;},disconnect(){}};}createGain(){return{gain:{value:1},connect(){},disconnect(){}};}async close(){calls.push(['audio-close']);}}
 class Worklet{constructor(){processor=this;this.port={};}connect(){}disconnect(){}}
  const pages=event(),mediaChange=event(),stored=new Map();const storage={getItem:key=>stored.get(key)??null,setItem:(key,value)=>stored.set(key,String(value)),removeItem:key=>stored.delete(key)};const media={matches:systemDark,addEventListener:(_,fn)=>mediaChange.addListener(fn)};const body={dataset:{},classList:{add:name=>calls.push(['body-class',name])}};const context=vm.createContext({document:{body,getElementById:element,createElement:()=>({textContent:'',click(){}})},location:{search:query},localStorage:storage,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},URLSearchParams,URL,Blob,Uint8Array,Set,Map,Number,Error,Promise,Date:Clock,console,btoa,atob,setTimeout,clearTimeout,setInterval:fn=>{tick=fn;return 1;},clearInterval(){if(tick!==undefined)calls.push(['interval-clear']);tick=undefined;},queueMicrotask,AudioContext:Context,AudioWorkletNode:Worklet,navigator:{mediaDevices:{getUserMedia:async options=>{calls.push(['media',options]);if(failMedia)throw new Error('Synthetic permission denied');return stream;}}},chrome:{runtime,tabs,windows:{update:async(id,options)=>{calls.push(['window-focus',id]);}},tabCapture:{getMediaStreamId:async options=>{calls.push(['capture',options]);return 'owned-id';}}},window:{matchMedia:()=>media,addEventListener:(_,fn)=>pages.addListener(fn)}});
  vm.runInContext(fs.readFileSync('extension-captions/panel.js','utf8')+'\nglobalThis.api={start,stop,state:()=>({running,paused,busy,stopped,selectedSourceKind,desktopPendingBindingId,desktopPendingRequestId,desktopClaimedBindingId,desktopClaimedRequestId,activeDesktopBindingId,activeDesktopRequestId,desktopClaimAttemptFailed}),lease:()=>lease,project:projectControlSnapshot,pending:()=>pending.size,desktop:handleDesktopControl,setMediaFailure:value=>{globalThis.testFailMedia=value;},theme:()=>themePreference,setTheme:value=>{document.getElementById("theme-selector").value=value;document.getElementById("theme-selector").onchange();},setSystemDark:value=>{themeMedia.matches=value;},chooseSource:async kind=>{selectedSourceKind=kind;document.getElementById("source-kind").value=kind;sourceChoices=[];await refreshSources();}};',context);
  context.api.setMediaFailure=value=>{failMedia=value;};
 context.api.refreshTabs=()=>vm.runInContext("refreshTabs()",context);
  return{context,api:context.api,calls,tabs,elements,pages,mediaChange,storage,body,processor:()=>processor,tracks:()=>stoppedTracks,played:()=>played,contexts:()=>contextInstances,timerStarted:()=>tick!==undefined,track,advance:ms=>{now+=ms;tick?.();}};
}
test('theme choices persist locally and synchronize between sidebar and float documents',()=>{const sidebar=fixture(),floating=fixture({query:'?mode=float&tabId=7'});sidebar.api.setTheme('neon-lime');assert.equal(sidebar.storage.getItem('studysub-theme-preference'),'neon-lime');assert.equal(sidebar.body.dataset.theme,'neon-lime');floating.pages.fire({key:'studysub-theme-preference',newValue:'neon-lime'});assert.equal(floating.api.theme(),'neon-lime');assert.equal(floating.elements.get('theme-selector').value,'neon-lime');floating.pages.fire({key:'studysub-theme-preference',newValue:'unknown'});assert.equal(floating.body.dataset.theme,'system');});
test('retired 0.4.5 themes fall back to Pure Light without appearing in the selector',()=>{const f=fixture();const html=fs.readFileSync('extension-captions/panel.html','utf8');for(const theme of ['crimson-trial','electric-heart']){assert.doesNotMatch(html,new RegExp(`value="${theme}"`));f.pages.fire({key:'studysub-theme-preference',newValue:theme});assert.equal(f.api.theme(),'light-gray');}assert.doesNotMatch(html,/ornamental-themes\.css/);});
test('extension can ask native host to open the desktop dashboard',async()=>{const f=fixture();await f.elements.get('dashboard').onclick();assert.ok(f.calls.some(c=>c[0]==='message'&&c[1].type==='dashboard'));assert.match(f.elements.get('status').textContent,/已打开桌面主面板/);});
test('floating header labels the dashboard control and omits the side panel return',()=>{const html=fs.readFileSync('extension-captions/panel.html','utf8');assert.match(html,/id="dashboard"[^>]*aria-label="打开桌面主面板"[^>]*title="打开桌面主面板"/);assert.match(html,/id="pin"/);assert.match(html,/class="theme-menu"/);assert.doesNotMatch(html,/id="return-sidebar"/);});
test('installer defaults to a desktop shortcut and uninstall uses fixed colors',()=>{const iss=fs.readFileSync('packaging/caption-installer.iss','utf8');const task=iss.split('Name: "desktopicon"')[1]?.split('\n')[0]||'';assert.doesNotMatch(task,/unchecked/);const app=fs.readFileSync('desktop/StudySub.Captions/App.xaml.cs','utf8');const uninstall=fs.readFileSync('desktop/StudySub.Captions/UninstallAssistantWindow.xaml','utf8');assert.match(app,/if \(!uninstallAssistant\)/);assert.match(uninstall,/<Window.Resources>/);});
test('both pale blue-white and gray-white choices are available and share the native theme file',()=>{const html=fs.readFileSync('extension-captions/panel.html','utf8'),css=fs.readFileSync('extension-captions/panel.css','utf8'),panel=fs.readFileSync('extension-captions/panel.js','utf8'),worker=fs.readFileSync('extension-captions/service-worker.js','utf8');assert.match(html,/value="light-blue"/);assert.match(html,/value="light-gray"/);assert.match(css,/body\[data-theme="light-blue"\]/);assert.match(css,/body\[data-theme="light-gray"\]/);assert.match(panel,/type:"theme-set"/);assert.match(worker,/type:"theme_set"/);assert.match(worker,/type:"theme_get"/);});
test('Pure Light is the default; explicitly selected System follows media preference changes',()=>{const f=fixture();assert.equal(f.body.dataset.theme,'light-gray');f.api.setTheme('system');assert.equal(f.body.dataset.systemTheme,'light');f.api.setSystemDark(true);f.mediaChange.listeners[0]({matches:true});assert.equal(f.body.dataset.systemTheme,'dark');assert.equal(f.api.theme(),'system');});
test('captures bound tab only after dependency check, preserves playback, then releases tracks',async()=>{const f=fixture();await f.api.start();assert.equal(f.api.state().running,true);const dependencyIndex=f.calls.findIndex(c=>c[0]==='message'&&c[1].type==='dependencies');const captureIndex=f.calls.findIndex(c=>c[0]==='capture-request');assert.ok(dependencyIndex>=0&&captureIndex>dependencyIndex);assert.equal(f.calls.find(c=>c[0]==='capture-request')[1].tabId,7);assert.ok(f.calls.some(c=>c[0]==='offscreen-start'));assert.equal(f.played(),1);assert.equal(f.calls.find(c=>c[0]==='media')[1].video,false);await f.api.stop();assert.equal(f.tracks(),1);assert.equal(f.api.state().stopped,true);assert.ok(f.calls.some(c=>c[0]==='runtime-message'&&c[1].operation==='stop-save'));});
test('optional history name is used instead of the tab title',async()=>{const f=fixture();f.elements.get('session-title').value='Week 2 lecture';await f.api.start();const started=f.calls.find(c=>c[0]==='message'&&c[1].type==='start')[1];assert.equal(started.title,'Week 2 lecture');await f.api.stop();});
test('sidebar and floating controls refresh the same selectable tab list',async()=>{const f=fixture();await f.api.refreshTabs();const selector=f.elements.get('tab-list');assert.equal(selector.hidden,false);assert.equal(selector.children.length,2);assert.equal(selector.children[1].value,'7');assert.match(selector.children[1].textContent,/Synthetic lesson/);});
test('selected tab can be captured even when it is not currently active',async()=>{const f=fixture({active:8});await f.api.start();assert.equal(f.api.state().running,true);assert.equal(f.calls.find(c=>c[0]==='capture-request')[1].tabId,7);await f.api.stop();});
test('different selected tab is focused and waits for toolbar authorization before capture',async()=>{const f=fixture({denyCapture:true});f.elements.get('tab-list').value='8';f.elements.get('tab-list').onchange();await f.api.start();assert.equal(f.calls.some(c=>c[0]==='media'),false);assert.ok(f.calls.some(c=>c[0]==='activate'&&c[1]===8));assert.ok(f.calls.some(c=>c[0]==='window-focus'&&c[1]===91));assert.match(f.elements.get('status').textContent,/点击 Edge 工具栏上的 StudySub 图标授权/);assert.match(f.elements.get('audio-state').textContent,/点击 StudySub 图标授权/);});
test('missing target does not connect to local capture or start audio',async()=>{const f=fixture({query:'' });await f.api.start();assert.equal(f.calls.some(c=>c[0]==='native'||c[0]==='capture-request'),false);});
test('other tab navigation does not change source; target navigation stops',async()=>{const f=fixture();await f.api.start();f.tabs.onUpdated.fire(8,{status:'loading'});assert.equal(f.api.state().running,true);f.tabs.onUpdated.fire(7,{status:'loading'});await new Promise(r=>setImmediate(r));assert.equal(f.api.state().running,false);});
test.skip('brief acknowledgement stall tolerated; sustained queue remains bounded and cleared on stop [covered by Offscreen lifecycle tests]',async()=>{const f=fixture({holdAck:true});await f.api.start();for(let i=0;i<5;i++)f.processor().port.onmessage({data:{type:'audio',buffer:audibleBuffer()}});assert.equal(f.api.state().running,true);for(let i=0;i<4;i++)f.processor().port.onmessage({data:{type:'audio',buffer:audibleBuffer()}});await new Promise(r=>setImmediate(r));assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='audio').length,8);assert.equal(f.api.pending(),0);assert.equal(f.api.state().running,false);});
test('closing the side panel keeps background tab capture running',async()=>{const f=fixture();await f.api.start();f.pages.fire();assert.equal(f.api.state().running,true);assert.equal(f.tracks(),0);});
test('manifest has no microphone, web hosts, content scripts or cloud credentials',()=>{const manifest=JSON.parse(fs.readFileSync('extension-captions/manifest.json','utf8').replace(/^\uFEFF/,''));assert.deepEqual(manifest.permissions.sort(),['activeTab','nativeMessaging','offscreen','sidePanel','tabCapture','tabs']);assert.equal(manifest.host_permissions,undefined);assert.equal(manifest.content_scripts,undefined);});

test('navigation while pause is pending still releases capture',async()=>{const f=fixture({delayPause:true});await f.api.start();const pausing=f.elements.get('pause').onclick();f.tabs.onUpdated.fire(7,{status:'loading'});await pausing;await new Promise(r=>setImmediate(r));assert.equal(f.api.state().running,false);assert.equal(f.tracks(),1);});

test('missing native registration reported before requesting any tab audio',async()=>{const f=fixture({missingHost:true});await f.api.start();assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);assert.match(f.elements.get('status').textContent,/注册/);assert.doesNotMatch(f.elements.get('status').textContent,/postMessage|null/);});
test('tab dependencies are checked before capture and missing dependencies guide the explicit setup button',async()=>{const f=fixture({dependencyReadiness:'needs_setup'});await f.api.start();const messages=f.calls.filter(c=>c[0]==='message').map(c=>c[1].type);assert.ok(messages.includes('dependencies'));assert.equal(messages.includes('setup'),false);assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);assert.match(f.elements.get('status').textContent,/请点击.*检查\/设置.*音源依赖/);});
test('panel setup action does not request tab capture',async()=>{const f=fixture();await f.elements.get('setup').onclick();assert.ok(f.calls.some(c=>c[0]==='message'&&c[1].type==='setup'));assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);});
test('desktop-opened floating panel waits for toolbar authorization and preserves the pending start',async()=>{
 const f=fixture({query:'?tabId=7&mode=float',denyCapture:true});
 await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'a'.repeat(32),requestId:'b'.repeat(32)});
 await f.api.start();
 assert.equal(f.calls.some(call=>call[0]==='media'),false,'permission denial must not start audio');
 assert.match(f.elements.get('status').textContent,/点击 Edge 工具栏上的 StudySub 图标授权/);
 assert.equal(f.api.state().desktopPendingBindingId,'a'.repeat(32),'authorization guidance must not consume the desktop request');
 await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',userInvoked:true});
 assert.equal(f.api.state().desktopPendingBindingId,'a'.repeat(32));
});

test('forbidden native access is not mislabeled as missing registration',()=>{const f=fixture();const text=f.context.friendlyConnectionError('Access to the specified native messaging host is forbidden.');assert.match(text,/未授权/);assert.match(text,/forbidden/);assert.doesNotMatch(text,/未找到新版/);});
test('standalone diagnostic failure appears beside its button without requesting audio',async()=>{const f=fixture({missingHost:true});assert.match(fs.readFileSync('extension-captions/panel.html','utf8'),/id="diagnostic-result"/);await f.elements.get('diagnose').onclick();assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);assert.match(f.elements.get('diagnostic-result').textContent,/Specified native messaging host not found/);assert.equal(f.elements.get('diagnostic-result').hidden,false);assert.match(f.elements.get('audio-state').textContent,/尚未开始接收声音/);});
test('standalone diagnostic success appears beside its button without capture',async()=>{const f=fixture();await f.elements.get('diagnose').onclick();assert.match(f.elements.get('diagnostic-result').textContent,/本地连接成功/);assert.equal(f.elements.get('diagnostic-result').hidden,false);assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);});

test('translation settings available before capture without requesting audio',async()=>{const f=fixture();assert.equal(f.elements.get('settings').disabled,false);await f.elements.get('settings').onclick();assert.ok(f.calls.some(c=>c[0]==='message'&&c[1].type==='settings'));assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);assert.equal(f.elements.get('show').disabled,false);});
test.skip('unexpected native disconnect releases audio and allows a fresh start [covered by Offscreen lifecycle tests]',async()=>{const f=fixture();await f.api.start();f.context.chrome.runtime.lastError={message:'Native host has exited.'};vm.runInContext('port.onDisconnect.fire()',f.context);await new Promise(r=>setImmediate(r));assert.equal(f.api.state().running,false);assert.equal(f.elements.get('start').disabled,false);assert.equal(f.elements.get('export').disabled,true);assert.equal(f.tracks(),1);});
test('desktop pause state is reflected in side panel',async()=>{const f=fixture();await f.api.start();f.context.receive({type:'snapshot',data:{running:true,paused:true,status:'已暂停读取和翻译'}});assert.equal(f.api.state().paused,true);assert.equal(f.elements.get('pause').textContent,'继续');assert.match(f.elements.get('status').textContent,/已暂停/);});
test('extension attaches to the active desktop local-source session without starting another capture',async()=>{
 const sessionId='0123456789abcdef0123456789abcdef';
 const f=fixture({query:'?source=system',activeSession:{source_kind:'system',snapshot:{running:true,paused:true,total:4,records:[{source:'Synthetic source',chinese:'合成译文'}],source:'Synthetic source',chinese:'合成译文',status:'已暂停',session_id:sessionId}}});
 await f.api.chooseSource('system');
 assert.equal(f.api.state().running,true);assert.equal(f.api.state().paused,true);assert.equal(f.api.state().selectedSourceKind,'system');
 assert.equal(f.elements.get('source-kind').value,'system');assert.equal(f.elements.get('source').textContent,'Synthetic source');
 assert.match(f.elements.get('history').children[0].textContent,/Synthetic source[\s\S]*合成译文/);
 assert.equal(f.calls.some(call=>call[0]==='message'&&call[1].type==='start'),false);
 assert.equal(f.calls.some(call=>call[0]==='capture-request'||call[0]==='media'),false);
});
test('an attached local-source session can stop and open desktop history through the shared runtime',async()=>{
 const sessionId='fedcba9876543210fedcba9876543210';
 const f=fixture({query:'?source=microphone',activeSession:{source_kind:'microphone',snapshot:{running:true,paused:false,total:1,records:[{source:'A short line.',chinese:'一行译文。'}],source:'A short line.',chinese:'一行译文。',status:'正在收听。',session_id:sessionId}}});
 await f.api.chooseSource('microphone');await f.api.stop();
 assert.equal(f.api.state().running,false);
 await f.elements.get('show').onclick();assert.ok(f.calls.some(call=>call[0]==='message'&&call[1].type==='history'));
 assert.match(f.elements.get('status').textContent,/已打开桌面主面板的历史记录与导出/);
 assert.equal(f.calls.some(call=>call[0]==='message'&&call[1].type==='export'),false);
});
test('desktop snapshot projection excludes history collections and bounds text fields',()=>{const f=fixture();const projected=f.api.project({running:true,paused:false,total:500,source:'x'.repeat(5000),chinese:'译文',status:'运行中',records:[{source:'private history'}],sessions:[{id:'private'}]});assert.deepEqual(Object.keys(projected).sort(),['chinese','paused','running','source','status','total']);assert.equal(projected.total,500);assert.equal(projected.source.length,4000);assert.equal(projected.chinese,'译文');assert.equal('records' in projected,false);assert.equal('sessions' in projected,false);});

test.skip('late audio callback after stop cannot overwrite saved status or submit audio [covered by Offscreen lifecycle tests]',async()=>{const f=fixture();await f.api.start();const old=f.processor();await f.api.stop();const count=f.calls.length;old.port.onmessage({data:{type:'audio',buffer:audibleBuffer()}});assert.equal(f.calls.length,count);assert.match(f.elements.get('status').textContent,/已停止并保存/);});
test.skip('desktop stop-save uses normal capture cleanup and releases the owner only after worker acknowledgement [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture();await f.api.start();const owner=f.api.lease();owner.onMessage.fire({type:'desktop-control',requestId:'desktop-stop-save-1',operation:'stop_save',sessionId:'synthetic-session'});
 let reply;for(let i=0;i<20&&!reply;i++){await new Promise(resolve=>setImmediate(resolve));reply=f.calls.find(call=>call[0]==='port-message'&&call[1]==='capture-owner'&&call[2]?.type==='desktop-control-result')?.[2];}
 assert.ok(reply,'panel must return a result to the control worker');assert.equal(reply.requestId,'desktop-stop-save-1');assert.equal(reply.result.ok,true);assert.equal(f.tracks(),1);assert.ok(f.calls.some(call=>call[0]==='audio-close'));assert.ok(f.calls.some(call=>call[0]==='interval-clear'));assert.equal(f.api.state().running,false);assert.equal(f.calls.some(call=>call[0]==='lease-close'&&call[1]==='capture-owner'),false);
 owner.onMessage.fire({type:'desktop-control-ack',requestId:'desktop-stop-save-1'});assert.ok(f.calls.some(call=>call[0]==='lease-close'&&call[1]==='capture-owner'));
});
test.skip('desktop stop-save failure does not release the capture owner or claim saved state [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({stopFailure:true});await f.api.start();const owner=f.api.lease();owner.onMessage.fire({type:'desktop-control',requestId:'desktop-stop-save-fail',operation:'stop_save',sessionId:'synthetic-session'});
 let reply;for(let i=0;i<20&&!reply;i++){await new Promise(resolve=>setImmediate(resolve));reply=f.calls.find(call=>call[0]==='port-message'&&call[1]==='capture-owner'&&call[2]?.type==='desktop-control-result')?.[2];}
 assert.ok(reply);assert.equal(reply.result.ok,false);assert.equal(f.api.state().running,true);assert.equal(f.calls.some(call=>call[0]==='port-message'&&call[1]==='capture-owner'&&call[2]?.state==='saved'),false);assert.equal(f.calls.some(call=>call[0]==='lease-close'&&call[1]==='capture-owner'),false);
});
test.skip('desktop pending claim happens only after browser permission and stream preparation [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({query:'?tabId=7&mode=float',mediaFailure:true});
 const prepared=await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'a'.repeat(32),requestId:'b'.repeat(32)});
 assert.equal(prepared.ok,true);await f.api.start();
 assert.equal(f.calls.some(call=>call[0]==='message'&&call[1].type==='claim_pending'),false);
 assert.equal(f.api.state().desktopPendingRequestId,'b'.repeat(32));assert.equal(f.api.state().desktopClaimedBindingId,null);
 f.api.setMediaFailure(false);await f.api.start();
 const messages=f.calls.filter(call=>call[0]==='message').map(call=>call[1]);
 const claimIndex=messages.findIndex(message=>message.type==='claim_pending');const startIndex=messages.findIndex(message=>message.type==='start');
 assert.ok(claimIndex>=0&&startIndex>claimIndex);assert.equal(messages[startIndex].desktop_binding_id,'a'.repeat(32));
 await f.api.stop();
});
test.skip('failed native start consumes one desktop binding until a fresh prepare [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({query:'?tabId=7&mode=float',startFailure:true});
 await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'c'.repeat(32),requestId:'d'.repeat(32)});
 await f.api.start();
 assert.equal(f.api.state().desktopClaimedBindingId,null);assert.equal(f.api.state().activeDesktopBindingId,'c'.repeat(32));assert.equal(f.api.state().desktopClaimAttemptFailed,true);
 assert.ok(f.calls.some(call=>call[0]==='port-message'&&call[1]==='capture-owner'&&call[2]?.state==='failed_before_start'),"only a native rejection before formal session start is published as a clearable terminal");
 const startsBefore=f.calls.filter(call=>call[0]==='message'&&call[1].type==='start').length;
 await f.api.start();assert.equal(f.calls.filter(call=>call[0]==='message'&&call[1].type==='start').length,startsBefore);
 const refreshed=await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'e'.repeat(32),requestId:'f'.repeat(32)});
 assert.equal(refreshed.ok,true);assert.equal(f.api.state().desktopClaimedBindingId,null);assert.equal(f.api.state().activeDesktopBindingId,null);assert.equal(f.api.state().desktopPendingBindingId,'e'.repeat(32));
});
test.skip('rejected atomic desktop claim clears only its pending request, releases prepared media and allows a fresh prepare [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({query:'?tabId=7&mode=float',claimFailure:true});
 await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'7'.repeat(32),requestId:'8'.repeat(32)});
 await f.api.start();
 assert.equal(f.tracks(),1);assert.ok(f.calls.some(call=>call[0]==='audio-close'));
 assert.equal(f.calls.some(call=>call[0]==='message'&&call[1].type==='start'),false);
 assert.equal(f.api.state().desktopPendingRequestId,null);assert.equal(f.api.state().desktopPendingBindingId,null);assert.equal(f.api.state().desktopClaimedBindingId,null);
 const replacement=await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',bindingId:'9'.repeat(32),requestId:'a'.repeat(32)});
 assert.equal(replacement.ok,true);assert.equal(f.api.state().desktopPendingRequestId,'a'.repeat(32));
 const lateCancel=await f.api.desktop({operation:'cancel-prepare',bindingId:'7'.repeat(32)});
 assert.equal(lateCancel.ok,false);assert.equal(f.api.state().desktopPendingRequestId,'a'.repeat(32),'a delayed cancellation for the prior binding cannot clear its replacement');
});
test('toolbar opens a floating control window instead of a side panel',async()=>{
 const action=event(),connected=event(),calls=[];
 const native={onMessage:event(),onDisconnect:event(),postMessage(){},disconnect(){}};
 const context=vm.createContext({console,Promise,URL,URLSearchParams,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},chrome:{action:{onClicked:action},tabs:{onRemoved:event(),onUpdated:event(),get:async()=>({id:7,windowId:91,url:'https://example.test/',title:'Lesson'})},windows:{onRemoved:event(),create:async opts=>{calls.push(['create',opts]);return{id:99};}},runtime:{onConnect:connected,onMessage:event(),onStartup:event(),onInstalled:event(),sendMessage:async()=>{},connectNative:()=>native,getContexts:async()=>[],getURL:p=>'chrome-extension://test/'+p},sidePanel:{setPanelBehavior:async()=>{},open:async opts=>calls.push(['open',opts])}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8'),context);
 action.fire({id:7,windowId:91,url:'https://example.test/',title:'Lesson'});await new Promise(r=>setImmediate(r));
 assert.equal(calls.filter(c=>c[0]==='create').length,1);assert.match(calls[0][1].url,/mode=float/);assert.equal(calls.some(c=>c[0]==='open'),false);
});

test('toolbar click starts the runtime without opening the dashboard or capturing audio',async()=>{
 const action=event(),writes=[],messages=event();let disconnected=0;
 const native={onMessage:messages,onDisconnect:event(),postMessage(message){writes.push(message);if(message.type==='hello')queueMicrotask(()=>messages.fire({type:'hello'}));if(message.type==='ensure_runtime')queueMicrotask(()=>messages.fire({type:'ensure_runtime',data:{ok:true}}));},disconnect(){disconnected++;}};
 const context=vm.createContext({console,Promise,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},queueMicrotask,chrome:{action:{onClicked:action},tabs:{onRemoved:event(),onUpdated:event()},windows:{onRemoved:event()},runtime:{onConnect:event(),onMessage:event(),onStartup:event(),onInstalled:event(),sendMessage:async()=>{},connectNative:()=>native},sidePanel:{setPanelBehavior:async()=>{},setOptions:async()=>{},open:async()=>{}}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8'),context);
 action.fire({id:7,windowId:91});await new Promise(resolve=>setImmediate(resolve));
 assert.deepEqual(writes.map(message=>message.type).filter(type=>type!=='control_hello'),['hello','ensure_runtime']);assert.equal(disconnected,1);
 assert.equal(writes.some(message=>message.type==='start'||message.type==='audio'),false);
});

test('only a toolbar invocation grants a tab-capture stream and navigation clears it',async()=>{
 const action=event(),removed=event(),updated=event(),messages=event(),calls=[];
 let tab={id:7,windowId:91,url:'https://example.test/lesson',title:'Lesson'}, browserAuthorized=false;
 const native={onMessage:event(),onDisconnect:event(),postMessage(){},disconnect(){}};
 const runtime={id:'test-extension',onConnect:event(),onMessage:messages,onStartup:event(),onInstalled:event(),sendMessage:async()=>{},connectNative:()=>native};
 const context=vm.createContext({console,Promise,URL,URLSearchParams,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},chrome:{runtime,action:{onClicked:action},tabs:{onRemoved:removed,onUpdated:updated,get:async()=>tab},tabCapture:{getMediaStreamId:async options=>{calls.push(options);if(!browserAuthorized)throw new Error('activeTab permission');return'authorized-stream';}},windows:{onRemoved:event()},sidePanel:{onClosed:event(),setPanelBehavior:async()=>{},setOptions:async()=>{},open:async()=>{}}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8'),context);
 const request=message=>new Promise(resolve=>messages.listeners[0](message,{id:'test-extension',url:'chrome-extension://test-extension/panel.html'},resolve));
 const denied=await request({type:'capture-tab-stream-id',tabId:7});
 assert.equal(denied.ok,false);assert.match(denied.error,/点击工具栏/);assert.equal(calls.length,1);
 browserAuthorized=true;action.fire(tab);await new Promise(resolve=>setImmediate(resolve));
 const allowed=await request({type:'capture-tab-stream-id',tabId:7});
 assert.equal(allowed.ok,true);assert.equal(allowed.streamId,'authorized-stream');assert.equal(calls.length,2);assert.equal(calls[1].targetTabId,7);
 browserAuthorized=false;tab={...tab,url:'https://other.example.test/next'};updated.fire(7,{url:tab.url});
 const stale=await request({type:'capture-tab-stream-id',tabId:7});
 assert.equal(stale.ok,false);assert.equal(calls.length,3,'browser remains the authority after navigation');
});

test('offscreen owner restores the captured tab identity after the service worker reconnects',async()=>{
 const connected=event(),removed=event(),updated=event(),calls=[];
 const nativeMessages=event();
 const native={onMessage:nativeMessages,onDisconnect:event(),postMessage(message){if(message.type==='control_hello')queueMicrotask(()=>nativeMessages.fire({type:'control_ready',generation:'test'}));},disconnect(){}};
 const runtime={id:'test-extension',onConnect:connected,onMessage:event(),onStartup:event(),onInstalled:event(),sendMessage:async message=>calls.push(message),getURL:path=>'chrome-extension://test-extension/'+path,getContexts:async()=>[{contextType:'OFFSCREEN_DOCUMENT',documentUrl:'chrome-extension://test-extension/offscreen.html'}],connectNative:()=>native};
 const context=vm.createContext({console,Promise,URL,URLSearchParams,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},setTimeout,clearTimeout,chrome:{runtime,action:{onClicked:event()},tabs:{onRemoved:removed,onUpdated:updated},windows:{onRemoved:event()},sidePanel:{onClosed:event(),setPanelBehavior:async()=>{}}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8'),context);
 const lease={name:'capture-owner',sender:{url:'chrome-extension://test-extension/offscreen.html'},onMessage:event(),onDisconnect:event(),postMessage(){},disconnect(){}};
 connected.fire(lease);
 lease.onMessage.fire({type:'capture-state',state:'running',sessionId:'session-x',tabId:44,desktopRequestId:'request-x',desktopBindingId:'binding-x'});
 removed.fire(44);
 await new Promise(resolve=>setImmediate(resolve));
 assert.ok(calls.some(message=>message?.type==='offscreen-command'&&message.operation==='stop-save'));
});

test('Offscreen Native Messaging is proxied through the service worker',async()=>{
 const connected=event(),nativePorts=[],sent=[];
 const runtime={id:'test-extension',onConnect:connected,onMessage:event(),onStartup:event(),onInstalled:event(),sendMessage:async()=>{},getURL:path=>'chrome-extension://test-extension/'+path,connectNative(name){
  assert.equal(name,'com.studysub.captions');
  const incoming=event(),disconnected=event(),port={onMessage:incoming,onDisconnect:disconnected,postMessage(message){sent.push(message);if(message.type==='hello')queueMicrotask(()=>incoming.fire({type:'hello',active_session:{snapshot:{running:false}}}));},disconnect(){disconnected.fire();}};
  nativePorts.push(port);return port;
 }};
 const context=vm.createContext({console,Promise,URL,URLSearchParams,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},setTimeout,clearTimeout,setInterval,clearInterval,chrome:{runtime,action:{onClicked:event()},tabs:{onRemoved:event(),onUpdated:event()},windows:{onRemoved:event()},sidePanel:{onClosed:event(),setPanelBehavior:async()=>{}}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8'),context);
 const client={name:'native-audio',sender:{id:runtime.id,url:runtime.getURL('offscreen.html')},onMessage:event(),onDisconnect:event(),received:[],postMessage(message){this.received.push(message);},disconnect(){this.onDisconnect.fire();}};
 connected.fire(client);
 assert.equal(client.received[0]?.type,'native-bridge-ready');
 assert.equal(nativePorts.length,2,'one existing control port plus a dedicated audio port');
 client.onMessage.fire({type:'hello'});
 await new Promise(resolve=>setImmediate(resolve));
 assert.deepEqual(sent[1],{type:'hello'});
 assert.deepEqual(client.received[1],{type:'hello',active_session:{snapshot:{running:false}}});
 const rejected={...client,sender:{id:runtime.id,url:runtime.getURL('panel.html')},received:[]};
 connected.fire(rejected);
 assert.equal(rejected.received[0]?.type,'native-bridge-error','only the Offscreen document may open the audio bridge');
});

test.skip('paused-media silence does not fill native queue and controls remain available [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({holdAck:true});await f.api.start();
 for(let i=0;i<50;i++)f.processor().port.onmessage({data:{type:'audio',buffer:new ArrayBuffer(32768)}});
 f.advance(5000);
 assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='audio').length,0);
 assert.equal(f.api.pending(),0);assert.equal(f.api.state().running,true);
 assert.equal(f.elements.get('pause').disabled,false);assert.equal(f.elements.get('stop').disabled,false);
 assert.match(f.elements.get('audio-state').textContent,/等待/);
 f.processor().port.onmessage({data:{type:'audio',buffer:audibleBuffer()}});
 assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='audio').length,1);
 assert.match(f.elements.get('audio-state').textContent,/正在接收/);
 await f.api.stop();
});
test('target tab close auto-saves, explains disabled controls and refreshes final records',async()=>{
 const f=fixture();await f.api.start();f.tabs.onRemoved.fire(7);await new Promise(r=>setImmediate(r));
 assert.equal(f.api.state().running,false);assert.equal(f.elements.get('pause').disabled,true);assert.equal(f.elements.get('stop').disabled,true);
 assert.equal(f.elements.get('export').disabled,false);assert.equal(f.elements.get('show').disabled,false);
 assert.match(f.elements.get('status').textContent,/目标标签页已关闭.*已停止并保存/);
 assert.match(f.elements.get('history').children[0].textContent,/Final synthetic sentence/);
});
test.skip('audio track ending is reported as normal completion with export still available [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture();await f.api.start();f.track.onended();await new Promise(r=>setImmediate(r));
 assert.match(f.elements.get('status').textContent,/音轨已结束.*已停止并保存/);assert.equal(f.elements.get('export').disabled,false);
});
test.skip('normal source close reason wins over an in-progress flow-protection stop [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({holdAck:true});await f.api.start();for(let i=0;i<9;i++)f.processor().port.onmessage({data:{type:'audio',buffer:audibleBuffer()}});
 f.tabs.onRemoved.fire(7);await new Promise(r=>setImmediate(r));
 assert.match(f.elements.get('status').textContent,/目标标签页已关闭/);assert.doesNotMatch(f.elements.get('status').textContent,/未及时确认/);
 assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='stop').length,1);
});
test.skip('failed save is not reported as success or enabled for export [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture({stopFailure:true});await f.api.start();await f.api.stop();
 assert.equal(f.elements.get('export').disabled,true);assert.match(f.elements.get('status').textContent,/保存未确认/);
 assert.doesNotMatch(f.elements.get('audio-state').textContent,/已结束并保存/);
});
test('empty current-session list contains an explanation',()=>{
 const f=fixture();f.context.receive({type:'snapshot',data:{running:false,total:0,records:[]}});
 assert.equal(f.elements.get('history').children.length,1);assert.match(f.elements.get('history').children[0].textContent,/本次尚无/);
});

test.skip('stop reply that still reports running is not treated as saved [covered by Offscreen lifecycle tests]',async()=>{const f=fixture({stopStillRunning:true});await f.api.start();await f.api.stop();assert.equal(f.elements.get('export').disabled,true);assert.match(f.elements.get('status').textContent,/尚未确认停止/);});

function floatingWorker({contexts=[],url='https://example.test/synthetic',title='Synthetic tab',createFailure=false}={}){
 const messages=event(),connected=event(),calls=[],nativeWrites=[];
 const nativeMessages=event();let nativePort;
 const runtime={id:'test-extension',onConnect:connected,onMessage:messages,onStartup:event(),onInstalled:event(),sendMessage:async msg=>calls.push(['runtime-message',msg]),getURL:path=>'chrome-extension://test-extension/'+path,getContexts:async()=>contexts,connectNative:name=>{nativePort={onMessage:nativeMessages,onDisconnect:event(),postMessage:msg=>{nativeWrites.push(msg);if(msg.type==='control_hello')queueMicrotask(()=>nativeMessages.fire({type:'control_ready',generation:'synthetic'}));},disconnect(){}};return nativePort;}};
 const tabs={onRemoved:event(),onUpdated:event(),get:async id=>({id,windowId:91,url,title,incognito:false}),query:async()=>[{id:7,windowId:91,index:0,url,title,incognito:false}]};
 const context=vm.createContext({console,Promise,URL,URLSearchParams,crypto:{randomUUID:()=> '12345678-1234-1234-1234-123456789abc'},setTimeout,clearTimeout,chrome:{runtime,action:{onClicked:event()},tabs,windows:{onRemoved:event(),create:async options=>{calls.push(['create',options]);if(createFailure)throw new Error('Synthetic window failure');return{id:42};},update:async(id,options)=>calls.push(['focus',id,options])},sidePanel:{onClosed:event(),setPanelBehavior:async()=>{}}}});
 vm.runInContext(fs.readFileSync('extension-captions/service-worker.js','utf8')+'\nglobalThis.__controlTest={handle:handleControlRequest,state:remoteState,pending:pendingStarts,terminals:terminalStarts,contexts:panelContexts,rememberTerminal:rememberPendingTerminal};',context);
 const request=(tabId=7,sourceKind='browser-tab',sender={id:runtime.id})=>new Promise(resolve=>{const handled=messages.listeners[0]({type:'open-float',tabId,sourceKind},sender,resolve);if(!handled)resolve(null);});
 return{calls,nativeWrites,request,connected,action:context.chrome.action.onClicked,nativePort,nativeMessages,tabs,context,control:context.__controlTest};
}
test('floating launcher binds original tab, requests one small window and no capture',async()=>{
 const f=floatingWorker();const r=await f.request();assert.equal(r.ok,true);assert.equal(f.calls.length,1);const opts=f.calls[0][1];assert.equal(opts.type,'popup');assert.match(opts.url,/mode=float&source=browser-tab&tabId=7$/);assert.equal(opts.width,460);
});
test('native floating launcher needs no browser tab and keeps the selected source explicit',async()=>{
 for(const sourceKind of ['system','application','microphone']){
  const f=floatingWorker();const result=await f.request(null,sourceKind);assert.equal(result.ok,true);const opts=f.calls[0][1];assert.match(opts.url,new RegExp(`mode=float&source=${sourceKind}$`));assert.doesNotMatch(opts.url,/tabId=/);
 }
});
test('floating launcher rejects unknown source kinds and still requires ordinary page for tab source',async()=>{
 const invalid=floatingWorker();assert.equal((await invalid.request(null,'arbitrary')).ok,false);assert.equal(invalid.calls.length,0);
 const missingTab=floatingWorker();assert.equal((await missingTab.request(null,'browser-tab')).ok,false);assert.equal(missingTab.calls.length,0);
 const protectedPage=floatingWorker({url:'edge://settings'});assert.equal((await protectedPage.request(7,'browser-tab')).ok,false);assert.equal(protectedPage.calls.length,0);
});
test('concurrent floating requests create only one window',async()=>{const f=floatingWorker();await Promise.all([f.request(),f.request()]);assert.equal(f.calls.filter(c=>c[0]==='create').length,1);});
test('worker restart discovers existing floating document without broadcasting control to unrelated panels',async()=>{
 const f=floatingWorker({contexts:[{documentUrl:'chrome-extension://test-extension/panel.html?mode=float&source=system',windowId:42}]});await f.request(null,'microphone');assert.equal(f.calls[0][0],'focus');assert.equal(f.calls[0][1],42);assert.equal(f.calls.some(c=>c[0]==='runtime-message'&&String(c[1]?.type||'').startsWith('bind-float')),false);
});
test('desktop get-state rejects a stale session instead of adopting the current owner',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));f.control.state.sessionId='new-session';f.control.state.desktopRequestId='new-request';f.control.state.state='running';
 await f.control.handle({requestId:'state-old',generation:'synthetic',operation:'get_state',sessionId:'old-session',data:{pendingRequestId:'old-request'}});
 const response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,false);assert.equal(response.error,'stale-session-id');assert.equal(response.sessionId,'new-session');
});
test('desktop pre-session get-state is scoped to the exact live prepare request',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));f.control.state.state='awaiting_browser_confirmation';
 f.control.pending.set('current-request',{tabId:7,windowId:91,contextId:'ctx',bindingId:'1'.repeat(32),expiresAt:Date.now()+30000});
 await f.control.handle({requestId:'state-stale',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:'other-request'}});
 let response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,false);assert.match(response.error,/pending-request/);
 await f.control.handle({requestId:'state-current',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:'current-request'}});
 response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.data.pendingRequestId,'current-request');
});
test('claimed request remains queryable past prepare TTL and does not overwrite a newer session',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));
 const requestId='old-claimed-request',bindingId='a'.repeat(32),now=Date.now();
 f.control.pending.set(requestId,{tabId:7,windowId:91,contextId:'ctx',bindingId,expiresAt:now-1000});
 f.control.state.state='running';f.control.state.sessionId='new-session';f.control.state.desktopRequestId='new-request';f.control.state.desktopBindingId='b'.repeat(32);
 const owner={name:'capture-owner',sender:{},onMessage:event(),onDisconnect:event(),postMessage(message){
  if(message.type==='desktop-control')queueMicrotask(()=>owner.onMessage.fire({type:'desktop-control-result',requestId:message.requestId,result:{ok:true,state:'running',sessionId:'old-session',desktopRequestId:requestId,desktopBindingId:bindingId,paused:false,snapshot:{count:3}}}));
 },disconnect(){}};
 f.connected.fire(owner);
 await f.control.handle({requestId:'state-old-claimed',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:requestId}});
 const response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.state,'running');assert.equal(response.sessionId,'old-session');
 assert.equal(response.data.pendingRequestId,requestId);assert.deepEqual(response.data.snapshot,{count:3});
 assert.equal(f.control.pending.has(requestId),true,'active binding is retained despite its original prepare TTL');
 assert.equal(f.control.state.sessionId,'new-session','polling an older identity cannot overwrite a newer owner session');
});
test('local TTL cannot expire a busy claim while remoteState has not learned its request id',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));
 const contextPort={name:'panel-context',sender:{url:'chrome-extension://test-extension/panel.html?tabId=7',documentId:'pending-doc',tab:{windowId:91}},onMessage:event(),onDisconnect:event(),postMessage(){}};
 f.connected.fire(contextPort);const contextId=[...f.control.contexts.values()][0].contextId;
 const requestId='claimed-but-unseen',bindingId='e'.repeat(32),item={tabId:7,windowId:91,contextId,bindingId,expiresAt:Date.now()-1000};
 f.control.pending.set(requestId,item);
 let ownerState='idle';
 const owner={name:'capture-owner',sender:{documentId:'pending-doc'},onMessage:event(),onDisconnect:event(),postMessage(message){
  queueMicrotask(()=>owner.onMessage.fire({type:'desktop-control-result',requestId:message.requestId,result:message.operation==='get-state'
   ?{ok:true,state:ownerState,sessionId:null,desktopRequestId:requestId,desktopBindingId:bindingId,paused:false}
   :{ok:false,error:'panel-is-busy-claiming'}}));
 },disconnect(){}};
 f.connected.fire(owner);
 assert.equal(f.control.state.desktopRequestId,null,'fixture starts before capture-state has taught the worker this request id');
 await f.control.handle({requestId:'state-before-claim-result',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:requestId}});
 let response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.state,'unknown');
 assert.equal(f.control.pending.has(requestId),true,'failed local cancellation keeps the exact pending identity queryable');
 assert.equal(f.control.terminals.has(requestId),false,'local TTL alone cannot publish expired_unclaimed after panel rejection');
 assert.equal(f.control.state.desktopRequestId,requestId);assert.equal(f.control.state.desktopBindingId,bindingId);
 ownerState='starting';
 await f.control.handle({requestId:'state-after-claim-result',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:requestId}});
 response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.state,'starting');assert.equal(f.control.pending.has(requestId),true);
});
test('desktop idle stop reaches only the matching browser session with its reason',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));
 const received=[];
 const owner={name:'capture-owner',sender:{id:'test-extension',url:'chrome-extension://test-extension/offscreen.html'},onMessage:event(),onDisconnect:event(),postMessage(message){
  received.push(message);
  if(message.type==='desktop-control')queueMicrotask(()=>owner.onMessage.fire({type:'desktop-control-result',requestId:message.requestId,result:{ok:true,state:message.operation==='stop_save'?'saved':'running',sessionId:'session-1',desktopRequestId:null,paused:false}}));
 },disconnect(){}};
 f.connected.fire(owner);f.control.state.state='running';f.control.state.sessionId='session-1';f.control.state.desktopRequestId=null;
 await f.control.handle({requestId:'check',generation:'synthetic',operation:'get_state',sessionId:'session-1',data:{pendingRequestId:null}});
 assert.equal(f.nativeWrites.findLast(x=>x.type==='control_response').response.ok,true);
 await f.control.handle({requestId:'stop',generation:'synthetic',operation:'stop_save',sessionId:'session-1',data:{reasonCode:'idle-timeout'}});
 const request=received.find(x=>x.type==='desktop-control'&&x.operation==='stop_save');
 assert.equal(request.reasonCode,'idle-timeout');assert.equal(request.sessionId,'session-1');
 assert.equal(f.nativeWrites.findLast(x=>x.type==='control_response').response.state,'saved');
});
test('unclaimed TTL expiry remains queryable and a late cancel cannot change a newer session',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));
 const expiredId='expired-request',bindingId='c'.repeat(32);
 f.control.pending.set(expiredId,{tabId:7,windowId:91,contextId:'ctx',bindingId,expiresAt:Date.now()-1});
 f.control.state.state='running';f.control.state.sessionId='new-session';f.control.state.desktopRequestId='new-request';f.control.state.desktopBindingId='d'.repeat(32);
 await f.control.handle({requestId:'state-expired',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:expiredId}});
 let response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.state,'expired_unclaimed');assert.equal(response.sessionId,null);
 assert.equal(f.control.terminals.get(expiredId).state,'expired_unclaimed');
 await f.control.handle({requestId:'cancel-expired-late',generation:'synthetic',operation:'cancel_pending',sessionId:null,data:{requestId:expiredId}});
 response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,true);assert.equal(response.state,'expired_unclaimed');
 assert.equal(f.control.state.desktopRequestId,'new-request');assert.equal(f.control.state.sessionId,'new-session');
 assert.equal(f.control.pending.has(expiredId),false);
});
test('unknown request state remains unknown and does not release another owner',async()=>{
 const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));f.control.state.state='running';f.control.state.sessionId='live-session';f.control.state.desktopRequestId='live-request';
 await f.control.handle({requestId:'state-unknown',generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:'unknown-request'}});
 const response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
 assert.equal(response.ok,false);assert.equal(response.state,'failed');assert.equal(f.control.state.desktopRequestId,'live-request');assert.equal(f.control.state.sessionId,'live-session');
});
test('worker preserves exact confirmed-failed-before-start and unknown states across owner disconnect',async()=>{
 for(const state of ['failed_before_start','unknown']){
  const f=floatingWorker();await new Promise(resolve=>setImmediate(resolve));const requestId='request-'+state,bindingId=state==='failed'?'2'.repeat(32):'3'.repeat(32);
  f.control.pending.set(requestId,{tabId:7,windowId:91,contextId:'ctx',bindingId,expiresAt:Date.now()+30000});
  const owner={name:'capture-owner',sender:{},onMessage:event(),onDisconnect:event(),postMessage(){},disconnect(){}};f.connected.fire(owner);
  owner.onMessage.fire({type:'capture-state',state,sessionId:null,desktopBindingId:bindingId,desktopRequestId:requestId});owner.onDisconnect.fire();
  await f.control.handle({requestId:'state-'+state,generation:'synthetic',operation:'get_state',sessionId:null,data:{pendingRequestId:requestId}});
  const response=f.nativeWrites.findLast(message=>message?.type==='control_response')?.response;
  assert.equal(response.ok,true);assert.equal(response.state,state);assert.equal(response.data.pendingRequestId,requestId);
  if(state==='failed_before_start')assert.equal(f.control.terminals.get(requestId).state,state,'pre-session terminal remains addressable after its live pending record is cleared');
  else assert.equal(f.control.pending.has(requestId),true,'unknown binding identity stays addressable until the exact desktop request resolves it');
 }
});
test('live sidebar capture cannot be moved into a new floating document',async()=>{const f=floatingWorker();f.connected.fire({name:'capture-owner',onMessage:event(),onDisconnect:event(),postMessage(){}});const r=await f.request();assert.equal(r.ok,false);assert.match(r.error,/停止并保存/);assert.equal(f.calls.length,0);});
test('existing floating session can be focused even while capture is owned',async()=>{const f=floatingWorker({contexts:[{documentUrl:'chrome-extension://test-extension/panel.html?tabId=7&mode=float',windowId:42}]});f.connected.fire({name:'capture-owner',onMessage:event(),onDisconnect:event(),postMessage(){}});assert.equal((await f.request()).ok,true);assert.equal(f.calls[0][0],'focus');});
test('a browser session offers its live side panel an independent control window',async()=>{const f=fixture();await f.api.start();assert.equal(f.elements.get('float').disabled,false);await f.elements.get('float').onclick();assert.ok(f.calls.some(c=>c[0]==='runtime-message'&&c[1]?.type==='open-float'));assert.equal(f.api.state().running,true);await f.api.stop();});
test('another view saved notification updates controls without sending a second stop',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await f.api.start();const panel=vm.runInContext('panelControlPort',f.context);panel.onMessage.fire({type:'offscreen-session',event:'saved',sessionId:'synthetic-session',snapshot:{running:false,session_id:'synthetic-session',records:[]}});await new Promise(r=>setImmediate(r));assert.equal(f.calls.filter(c=>c[0]==='runtime-message'&&c[1]?.operation==='stop-save').length,0);assert.equal(f.api.state().running,false);assert.equal(f.elements.get('start').disabled,false);assert.equal(f.elements.get('stop').disabled,true);});
test('worker opens a control window only for the same offscreen-owned browser session',async()=>{const f=floatingWorker();const port={name:'capture-owner',sender:{url:'chrome-extension://test-extension/offscreen.html'},onMessage:event(),onDisconnect:event(),postMessage(){}};f.connected.fire(port);port.onMessage.fire({type:'capture-state',state:'running',tabId:7,sessionId:'session-1'});assert.equal((await f.request(8)).ok,false);assert.equal((await f.request(7)).ok,true);assert.equal(f.calls.filter(c=>c[0]==='create').length,1);});
test('floating launcher rejects invalid target, protected pages and foreign sender',async()=>{const f=floatingWorker();assert.equal((await f.request(-1,'browser-tab')).ok,false);assert.equal(await f.request(7,'browser-tab',{id:'other'}),null);const protectedPage=floatingWorker({url:'edge://settings'});assert.equal((await protectedPage.request()).ok,false);assert.equal(protectedPage.calls.length,0);});
test('window creation failure is reported and retry is possible',async()=>{const f=floatingWorker({createFailure:true});assert.equal((await f.request()).ok,false);assert.equal((await f.request()).ok,false);assert.equal(f.calls.length,2);});
test('sidebar floating button opens only before session and forwards selected source',async()=>{const f=fixture();await f.api.chooseSource('system');await f.elements.get('float').onclick();const request=f.calls.find(c=>c[0]==='runtime-message'&&c[1]?.type==='open-float')[1];assert.equal(request.tabId,7);assert.equal(request.sourceKind,'system');assert.equal(f.calls.some(c=>c[0]==='capture-request'),false);await f.api.start();assert.equal(f.elements.get('float').disabled,true);const before=f.calls.filter(c=>c[0]==='runtime-message').length;await f.elements.get('float').onclick();assert.equal(f.calls.filter(c=>c[0]==='runtime-message').length,before);await f.api.stop();});
test('floating page reuses capture pause save and cleanup for the original tab',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await new Promise(r=>setImmediate(r));assert.equal(f.elements.get('float').hidden,true);assert.ok(f.calls.some(c=>c[0]==='body-class'&&c[1]==='floating'));await f.api.desktop({operation:'prepare-tab',tabId:7,windowId:91,title:'Synthetic lesson',userInvoked:true});await f.api.start();assert.equal(f.calls.find(c=>c[0]==='capture-request')[1].tabId,7);await f.elements.get('pause').onclick();assert.equal(f.api.state().paused,true);await f.api.stop();assert.equal(f.elements.get('export').disabled,false);f.pages.fire();assert.ok(f.calls.some(c=>c[0]==='native-close'),JSON.stringify(f.calls.filter(c=>c[0].includes('close'))));});

test('all-session history opens in the desktop main panel without requesting audio and keeps extension UI simple',async()=>{const f=fixture();await f.elements.get('show').onclick();assert.ok(f.calls.some(c=>c[0]==='message'&&c[1].type==='history'));assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);assert.match(f.elements.get('status').textContent,/已打开桌面主面板的历史记录与导出/);const html=fs.readFileSync('extension-captions/panel.html','utf8');assert.match(html,/<button id="show"[^>]*>历史记录与导出<\/button>/);assert.match(html,/class="buttons export-actions" hidden/);});
test('changing target retires only idle old native connection',async()=>{const f=fixture();await f.api.start();await f.api.stop();f.context.chrome.runtime.onMessage.fire({type:'retire-idle-panel',nextTabId:8});assert.ok(f.calls.some(c=>c[0]==='native-close'));assert.equal(f.elements.get('export').disabled,true);assert.match(f.elements.get('status').textContent,/旧连接已释放/);});
test.skip('target change retirement never interrupts running capture or same bound target [covered by Offscreen lifecycle tests]',async()=>{const f=fixture();await f.api.start();f.context.chrome.runtime.onMessage.fire({type:'retire-idle-panel',nextTabId:8});assert.equal(f.api.state().running,true);assert.equal(f.calls.some(c=>c[0]==='native-close'),false);await f.api.stop();f.context.chrome.runtime.onMessage.fire({type:'retire-idle-panel',nextTabId:7});assert.equal(f.calls.some(c=>c[0]==='native-close'),false);});

test('closing matching sidebar detaches the view but leaves the background session running',async()=>{const f=fixture();await f.api.start();f.context.chrome.runtime.onMessage.fire({type:'side-panel-closed',info:{path:'panel.html?tabId=7',windowId:91}});await new Promise(r=>setTimeout(r,25));assert.equal(f.api.state().running,true);assert.ok(!f.calls.some(c=>c[0]==='runtime-message'&&c[1].operation==='stop-save'));});
test('closing other window sidebar cannot interrupt active capture',async()=>{const f=fixture();await f.api.start();f.context.chrome.runtime.onMessage.fire({type:'side-panel-closed',info:{path:'panel.html?tabId=7',windowId:92}});assert.equal(f.api.state().running,true);await f.api.stop();});
test('closing sidebar during pause does not end the background session',async()=>{const f=fixture({delayPause:true});await f.api.start();const pausing=f.elements.get('pause').onclick();f.context.chrome.runtime.onMessage.fire({type:'side-panel-closed',info:{path:'panel.html?tabId=7',windowId:91}});await pausing;await new Promise(r=>setTimeout(r,90));assert.equal(f.api.state().running,true);assert.equal(f.api.state().paused,true);assert.ok(!f.calls.some(c=>c[0]==='runtime-message'&&c[1].operation==='stop-save'));});

test('retired panel can still open full history through a fresh native connection',async()=>{const f=fixture();await f.api.start();await f.api.stop();f.context.chrome.runtime.onMessage.fire({type:'retire-idle-panel',nextTabId:8});await f.elements.get('show').onclick();assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='history').length,1);});
test('current session label identifies this translation in the panel',()=>{const f=fixture();f.context.receive({type:'snapshot',data:{running:false,total:2,sessionLabel:'2026-10-24 01:02:03 Synthetic · 2条',records:[]}});assert.match(f.elements.get('session-info').textContent,/01:02:03 Synthetic/);});

test.skip('floating window starts a second session after toolbar authorization on the selected tab [covered by Offscreen lifecycle tests]',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await new Promise(r=>setImmediate(r));await f.api.start();await f.api.stop();assert.equal(f.elements.get('start').disabled,false);f.elements.get('tab-list').value='8';f.tabs.query=async()=>[{id:8,windowId:91,index:1,url:'https://example.test/second',title:'Second'}];f.context.chrome.runtime.onMessage.fire({type:'bind-float-tab',tab:{id:8,windowId:91,title:'Second'}});await new Promise(r=>setImmediate(r));await f.api.start();assert.equal(f.api.state().running,true);const captures=f.calls.filter(c=>c[0]==='capture-request').map(c=>c[1].targetTabId);assert.deepEqual(captures,[7,8]);assert.equal(f.calls.filter(c=>c[0]==='native').length,1);assert.equal(f.calls.filter(c=>c[0]==='message'&&c[1].type==='reset').length,1);await f.api.stop();});
test.skip('failed save blocks floating restart and source switching [covered by Offscreen lifecycle tests]',async()=>{const f=fixture({query:'?tabId=7&mode=float',stopFailure:true});await new Promise(r=>setImmediate(r));await f.api.start();await f.api.stop();assert.equal(f.elements.get('start').disabled,true);assert.equal(f.elements.get('tab-list').disabled,true);await f.api.start();assert.equal(f.calls.filter(c=>c[0]==='capture-request').length,1);});
test.skip('old companion reset failure cannot start duplicate capture [covered by Offscreen lifecycle tests]',async()=>{const f=fixture({query:'?tabId=7&mode=float',resetFailure:true});await new Promise(r=>setImmediate(r));await f.api.start();await f.api.stop();await f.api.start();assert.equal(f.calls.filter(c=>c[0]==='capture-request').length,1);assert.match(f.elements.get('status').textContent,/reset failure/);});
test('floating pin toggles verified native response without starting audio',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await new Promise(r=>setImmediate(r));await f.elements.get('pin').onclick();assert.equal(f.elements.get('pin').textContent,'取消置顶');await f.elements.get('pin').onclick();assert.equal(f.elements.get('pin').textContent,'置顶');assert.deepEqual(f.calls.filter(c=>c[0]==='message'&&c[1].type==='pin').map(c=>c[1].enabled),[true,false]);assert.equal(f.calls.some(c=>c[0]==='capture-request'),false);assert.match(f.context.document.title,/12345678123412341234123456789abc/);});
test('starting browser audio does not dispose the separate pin connection',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await f.elements.get('pin').onclick();const pinnedPort=vm.runInContext('pinPort',f.context);await f.api.start();assert.equal(vm.runInContext('pinPort',f.context),pinnedPort);assert.equal(vm.runInContext('pinned',f.context),true);await f.api.stop();});
test('toolbar authorization rebinds idle float and preserves running target',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await new Promise(r=>setImmediate(r));f.tabs.query=async()=>[{id:8,windowId:92,index:0,url:'https://example.test/second',title:'Second'}];await f.api.desktop({operation:'prepare-tab',tabId:8,windowId:92,title:'Second',userInvoked:true});await new Promise(r=>setImmediate(r));assert.equal(f.elements.get('tab-list').value,'8');await f.api.start();const blocked=await f.api.desktop({operation:'prepare-tab',tabId:9,windowId:93,title:'Third',userInvoked:true});assert.equal(blocked.ok,false);assert.equal(f.api.state().running,true);assert.equal(f.api.state().selectedSourceKind,'browser-tab');assert.equal(f.calls.find(c=>c[0]==='capture-request')[1].tabId,8);await f.api.stop();});

test('floating tab list separates windows and excludes private and internal pages',async()=>{const f=fixture({query:'?tabId=7&mode=float'});await new Promise(r=>setImmediate(r));f.tabs.query=async()=>[{id:7,windowId:91,index:0,url:'https://example.test/one',title:'Same title'},{id:8,windowId:92,index:0,url:'https://example.test/two',title:'Same title'},{id:9,windowId:92,index:1,url:'edge://settings',title:'Internal'},{id:10,windowId:93,index:0,url:'https://example.test/private',incognito:true,title:'Private'}];f.elements.get('refresh-tabs').onclick();await new Promise(r=>setImmediate(r));const labels=f.elements.get('tab-list').children.map(c=>c.textContent).join(' ');assert.match(labels,/窗口 91/);assert.match(labels,/窗口 92/);assert.doesNotMatch(labels,/Internal|Private/);assert.equal(f.calls.some(c=>c[0]==='capture-request'),false);});
test('toolbar click targets the existing float panel without broadcasting control',async()=>{
 const f=floatingWorker({contexts:[{documentUrl:'chrome-extension://test-extension/panel.html?tabId=7&mode=float',windowId:42,documentId:'float-doc'}]});
 const contextPort={name:'panel-context',sender:{url:'chrome-extension://test-extension/panel.html?tabId=7&mode=float',documentId:'float-doc',tab:{windowId:42}},onMessage:event(),onDisconnect:event(),postMessage:message=>f.calls.push(['panel-message',message])};
 f.connected.fire(contextPort);await new Promise(r=>setImmediate(r));
 f.action.fire({id:8,windowId:92,title:'Second'});await new Promise(r=>setImmediate(r));
 const targeted=f.calls.find(c=>c[0]==='panel-message'&&c[1].type==='desktop-panel-request');
 assert.equal(targeted[1].operation,'prepare-tab');assert.equal(targeted[1].tabId,8);
 assert.equal(f.calls.some(c=>c[0]==='runtime-message'&&c[1]?.type==='bind-float-tab'),false);
 assert.ok(f.calls.some(c=>c[0]==='focus'&&c[1]===42));assert.equal(f.calls.some(c=>c[0]==='create'),false);
});

test('toolbar target is delivered to both sidebar and existing float',async()=>{
 const f=floatingWorker({contexts:[{documentUrl:'chrome-extension://test-extension/panel.html?tabId=7&mode=float',windowId:42,documentId:'float-doc'}]});
 const notices=[];
 let nextId=0;f.context.crypto.randomUUID=()=>`context-${++nextId}`;
 for(const [doc,win] of [['float-doc',42],['side-doc',91]]){
  f.connected.fire({name:'panel-context',sender:{url:`chrome-extension://test-extension/panel.html?tabId=7${doc==='float-doc'?'&mode=float':''}`,documentId:doc,tab:{windowId:win}},onMessage:event(),onDisconnect:event(),postMessage:m=>{if(m.type==='toolbar-target')notices.push([doc,m.tabId]);}});
 }
 await new Promise(r=>setImmediate(r));
 f.action.fire({id:8,windowId:92,title:'Synthetic',url:'https://example.test/eight'});
 assert.deepEqual(notices,[['float-doc',8],['side-doc',8]]);
});

test('a delayed tab list cannot replace a newly selected toolbar target',async()=>{
 const f=fixture({query:'?tabId=7&mode=float'}); await new Promise(r=>setImmediate(r));
 let release;f.tabs.query=()=>new Promise(resolve=>{release=resolve;});
 const refresh=f.api.refreshTabs();
 vm.runInContext('panelControlPort',f.context).onMessage.fire({type:'toolbar-target',tabId:8,windowId:91,title:'Eight'});
 release([{id:7,windowId:91,index:0,url:'https://example.test/seven',title:'Seven'},{id:8,windowId:91,index:1,url:'https://example.test/eight',title:'Eight'}]);
 await refresh;
 assert.equal(f.elements.get('tab-list').value,'8');
 await f.api.start();
 assert.equal(f.calls.find(c=>c[0]==='capture-request')[1].tabId,8);
 await f.api.stop();
});

test('fixed development identity matches manifest public key and setup registration',()=>{
 const crypto=require('node:crypto'),manifest=JSON.parse(fs.readFileSync('extension-captions/manifest.json','utf8'));
 const bytes=crypto.createHash('sha256').update(Buffer.from(manifest.key,'base64')).digest().subarray(0,16);
 const id=Array.from(bytes,b=>String.fromCharCode(97+(b>>4),97+(b&15))).join('');
 assert.equal(id,'pfmhlicebompdlmienaicnfgbjhljkoj');
 assert.match(fs.readFileSync('desktop/StudySub.Captions/SetupWindow.xaml.cs','utf8'),new RegExp(id));
});

test.skip('backend terminal failure remains visible after the panel requests final save [covered by Offscreen lifecycle tests]',async()=>{
 const f=fixture();await f.api.start();
 f.context.receive({type:'snapshot',data:{running:false,terminalReason:{source:'poll-read',phase:'caption-read',safeDescription:'字幕界面暂时无法读取。'},records:[],total:0}});
 await new Promise(r=>setImmediate(r));
 assert.match(f.elements.get('status').textContent,/字幕界面暂时无法读取.*已停止并保存/);
});

test('ordinary user stop retains its existing completion wording',async()=>{
 const f=fixture();await f.api.start();await f.api.stop();
 assert.match(f.elements.get('status').textContent,/已停止并保存/);
 assert.doesNotMatch(f.elements.get('status').textContent,/本次翻译已由用户停止/);
});

for(const kind of ['system','application','microphone'])test(`native ${kind} source never requests tab capture or audio worklet`,async()=>{
 const f=fixture();await f.api.chooseSource(kind);await f.api.start();
 assert.equal(f.api.state().running,true);
 assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);
 assert.equal(f.contexts(),0);assert.equal(f.timerStarted(),false);
 const start=f.calls.find(c=>c[0]==='message'&&c[1].type==='start')[1];
 assert.equal(start.source_kind,kind);assert.equal(start.sample_rate,undefined);
 f.tabs.onRemoved.fire(7);f.tabs.onUpdated.fire(7,{status:'loading'});
 assert.equal(f.api.state().running,true,"closing the unrelated tab cannot stop a native audio session");
 assert.equal(f.calls.some(c=>c[0]==='message'&&c[1].type==='stop'),false);
 await f.api.stop();assert.equal(f.api.state().running,false);
});

test('all four source kinds are available and tab capture remains tab-only',async()=>{
 const f=fixture();await f.api.start();
 assert.equal(f.api.state().running,true);assert.equal(f.calls.find(c=>c[0]==='message'&&c[1].type==='start')[1].source_kind,'browser-tab');
 assert.ok(f.calls.some(c=>c[0]==='capture-request'));await f.api.stop();
 for(const kind of ['browser-tab','system','application','microphone']){
  await f.api.chooseSource(kind);assert.equal(f.elements.get('source-kind').value,kind);
 }
});

test('native source can be changed only after confirmed stop/save and resets before next source',async()=>{
 const f=fixture({query:'?tabId=7&mode=float'});await f.api.chooseSource('system');await f.api.start();await f.api.stop();
 assert.equal(f.api.state().stopped,true);await f.api.chooseSource('application');await f.api.start();
 const messages=f.calls.filter(c=>c[0]==='message').map(c=>c[1].type);
 const resetIndex=messages.lastIndexOf('reset'),secondStart=messages.lastIndexOf('start');
 assert.ok(resetIndex>=0&&secondStart>resetIndex,'saved session reset happens before a new native source starts');
 assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);
 await f.api.stop();
});
test('native float opens without a tab and refreshes a new host token when source is rebound',async()=>{
 const f=fixture({query:'?mode=float&source=system'});await new Promise(r=>setImmediate(r));
 assert.equal(f.api.state().selectedSourceKind,'system');assert.equal(f.elements.get('tab-list').children.length,0,'native float does not enumerate browser tabs');
 f.context.chrome.runtime.onMessage.fire({type:'bind-float-source',sourceKind:'application'});await new Promise(r=>setImmediate(r));await new Promise(r=>setImmediate(r));
 assert.equal(f.api.state().selectedSourceKind,'application');assert.ok(f.calls.some(c=>c[0]==='message'&&c[1].type==='sources'&&c[1].source_kind==='application'));
 await f.api.start();const started=f.calls.find(c=>c[0]==='message'&&c[1].type==='start')[1];assert.equal(started.source_kind,'application');assert.equal(started.source_token,'synthetic-application');
 assert.equal(f.calls.some(c=>c[0]==='capture-request'||c[0]==='media'),false);await f.api.stop();
});
