"use strict";
const $=id=>document.getElementById(id);
$("source").addEventListener("scroll",()=>$("source").classList?.toggle("has-earlier-text",$("source").scrollTop>0));
const query=new URLSearchParams(location.search);
const raw=query.get("tabId");
let tabId=raw===null?null:Number(raw);
const floating=query.get("mode")==="float";
// A tabId identifies a requested target; it is not evidence that the browser
// granted activeTab. Floating panels opened by the desktop start unauthorised.
let authorizedTabId=floating?null:tabId;
let targetRevision=0;
const supportedSourceKinds=new Set(["browser-tab","system","application","microphone"]);
const requestedSourceKind=query.get("source");
let selectedSourceKind=supportedSourceKinds.has(requestedSourceKind)?requestedSourceKind:"browser-tab";
const themeStorageKey="studysub-theme-preference";
const supportedThemes=new Set(["system","light-blue","light-gray","pure-dark","neon-lime","violet-signal"]);
let themePreference="light-gray";
let themeMedia=null;
let themeRevision=0;
function normalizeTheme(value){if(value==="pure-light"||value==="crimson-trial"||value==="electric-heart")return"light-gray";return supportedThemes.has(value)?value:"system";}
function applyTheme(value){
 themePreference=normalizeTheme(value);
 const dark=!!themeMedia?.matches;
 document.body.dataset.theme=themePreference;
 document.body.dataset.systemTheme=dark?"dark":"light";
 const selector=$("theme-selector");if(selector)selector.value=themePreference;
}
try{themePreference=localStorage.getItem(themeStorageKey)||"light-gray";}catch{}
try{themeMedia=window.matchMedia?.("(prefers-color-scheme: dark)")||null;}catch{}
applyTheme(themePreference);
themeMedia?.addEventListener?.("change",event=>applyTheme(themePreference));
window.addEventListener("storage",event=>{if(event?.key===themeStorageKey)applyTheme(event.newValue||"light-gray");});
$("theme-selector").addEventListener("change",()=>{
 const value=normalizeTheme($("theme-selector").value);
 applyTheme(value);try{localStorage.setItem(themeStorageKey,value);}catch{}
 const themeSync=$("theme-sync-status");if(themeSync)themeSync.textContent="主题已保存在扩展中，正在同步到桌面…";
 chrome.runtime.sendMessage({type:"theme-set",theme:value,baseRevision:themeRevision}).catch(()=>{if(themeSync)themeSync.textContent="主题仅保存在扩展中；连接本机组件后才会同步。";});
});
const floatToken=floating?crypto.randomUUID().replaceAll("-",""):null;
let pinned=false,listing=false,pinPort=null,pinWaiter=null;
if(floating){document.title=`StudySub 控制窗 [${floatToken}]`;document.body.classList.add("floating");$("float").hidden=true;$("pin").hidden=false;}
let port,lease,stream,context,source,worklet,mute,timer,panelControlPort=null,panelContextId=null,desktopPendingBindingId=null,desktopPendingRequestId=null,desktopClaimedBindingId=null,desktopClaimedRequestId=null,desktopClaimAttemptFailed=false,activeDesktopBindingId=null,activeDesktopRequestId=null,deferredOwnerReleaseRequestId=null;
let running=false,paused=false,busy=false,stopped=false,savePending=false,sequence=0,stopRequested=null;
let pending=new Set(),waiter=null,title="网页翻译",targetWindow;
let connectionError=null,snapshotPending=false;
let nativeSession=false;
let nativeSessionId=null,lastNativeSnapshot=null;
let flowStopping=false;
let terminalReason=null,nativeTerminalReason=null,saveConfirmed=false,lastAudibleAt=0,audioTelemetry=null,awaitingAuthorization=false;
let sourceChoices=[];
function friendlyConnectionError(message){
 if(/connectNative.*not a function|connectNative.*undefined/i.test(message))return "当前浏览器扩展上下文没有本机消息接口。请确认此 StudySub 扩展来自当前安装目录并含 nativeMessaging 权限，然后在浏览器扩展管理页重新加载。原始提示："+message;
 if(/not found|not registered|host manifest|找不到|注册清单/i.test(message))return "未找到新版 StudySub 本地组件注册。请检查注册与扩展 ID。原始提示："+message;
 if(/forbidden|not allowed|access.*denied/i.test(message))return "本机连接未授权当前扩展。请打开桌面“音源与组件”，使用“准备本机连接”，并检查浏览器加载的是当前安装目录。原始提示："+message;
 return message;
}
function sendNative(message){
 const current=port;
 if(!current)throw new Error(connectionError||"本地组件未连接，请重新打开面板再试。 ");
 try{current.postMessage(message);}catch{throw new Error(connectionError||"本地组件连接已断开，请重新打开面板再试。 ");}
}
const status=text=>{$("status").textContent=text;};
const diagnosticStatus=text=>{const result=$("diagnostic-result");result.hidden=false;result.textContent=text;status(text);};
if(typeof MutationObserver!=="undefined")new MutationObserver(()=>{$("target").title=$("target").textContent;}).observe($("target"),{childList:true,characterData:true,subtree:true});
function audioState(){
 $("audio-state").textContent=busy?"正在处理操作…":running?(paused?"翻译已暂停。":selectedSourceKind==="browser-tab"?(audioTelemetry?.audible?"检测到网页声音，等待新字幕。":audioTelemetry?.blocks?"暂未检测到网页声音；播放后会继续识别。":"已开始，正在等待音频数据。 "):"本机字幕会话运行中；声音活动状态未单独确认。"):
  awaitingAuthorization?"请在目标网页点击 StudySub 图标授权，再回到此控制窗点击开始。":stopped?(saveConfirmed?"本次已结束并保存，可查看记录或导出。":"本次已停止，保存结果尚未确认，请查看错误提示或本机历史。 "):"尚未开始接收声音。";
}
function startStatePolling(){
 clearInterval(timer);
 timer=setInterval(()=>{void chrome.runtime.sendMessage({type:"offscreen-command",operation:"get-state"}).then(result=>{if(result?.sessionId&&nativeSessionId&&result.sessionId!==nativeSessionId)return;audioTelemetry=result?.audio||null;audioState();if(result?.snapshot)receive({type:"snapshot",data:result.snapshot});}).catch(()=>{});},1000);
}
function controls(){
 $("float").disabled=busy||(running&&selectedSourceKind!=="browser-tab")||stopped&&!saveConfirmed||floating;
 $("start").disabled=busy||running||listing||stopped&&!saveConfirmed;
 $("tab-list").disabled=$("refresh-tabs").disabled=busy||running||listing||stopped&&!saveConfirmed;
 $("source-kind").disabled=busy||running||stopped&&!saveConfirmed;
 $("source-list").disabled=$("refresh-sources").disabled=busy||running||listing||stopped&&!saveConfirmed;
 $("session-title").disabled=busy||running||stopped&&!saveConfirmed;
 const isTab=selectedSourceKind==="browser-tab";
 $("source-list").hidden=isTab||selectedSourceKind==="system";
 $("refresh-sources").hidden=isTab;
 $("tab-target-controls").hidden=!isTab;
 $("start").textContent=isTab?"开始此标签页":"开始所选音源";
 $("pin").disabled=busy||!floating;
 $("pause").disabled=busy||!running;$("stop").disabled=busy||(!running&&!savePending);
 $("settings").disabled=busy||running;$("setup").disabled=$("diagnose").disabled=busy||running;$("show").disabled=$("dashboard").disabled=busy;
 $("export").disabled=busy||running||!saveConfirmed||(!port&&!(selectedSourceKind==="browser-tab"&&nativeSession));
 $("pause").textContent=paused?"继续":"暂停";
 audioState();
}
function projectControlSnapshot(snapshot){if(!snapshot||typeof snapshot!="object")return null;return{running:!!snapshot.running,paused:!!snapshot.paused,total:Number(snapshot.total)||0,source:String(snapshot.source||"").slice(0,4000),chinese:String(snapshot.chinese||"").slice(0,4000),status:String(snapshot.status||"").slice(0,500)};}
function publishCaptureState(stateOverride=null){if(lease)try{lease.postMessage({type:"capture-state",state:stateOverride|| (running?(paused?"paused":"running"):stopped&&saveConfirmed?"saved":stopped?"unknown":"idle"),sessionId:nativeSessionId,desktopBindingId:activeDesktopBindingId||desktopClaimedBindingId||desktopPendingBindingId,desktopRequestId:activeDesktopRequestId||desktopClaimedRequestId||desktopPendingRequestId,paused,snapshot:projectControlSnapshot(lastNativeSnapshot)});}catch{}}
function receive(message){
 if(message.type==="ack"){pending.delete(message.request_id);return;}
 if(message.type==="snapshot"){
  snapshotPending=false;
  const data=message.data;
  if(running&&nativeSessionId&&typeof data.session_id==="string"&&data.session_id!==nativeSessionId)return;
  lastNativeSnapshot=data;
  if(typeof data.session_id==="string")nativeSessionId=data.session_id;
  if(data.terminalReason&&data.terminalReason.source!=="user-stop"&&typeof data.terminalReason.safeDescription==="string")nativeTerminalReason=data.terminalReason.safeDescription;
  $("session-info").textContent=data.sessionLabel?"本次记录："+data.sessionLabel:"";
  const sourceText=data.source||"";const sourceElement=$("source");
  if(sourceElement.textContent!==sourceText){sourceElement.textContent=sourceText;sourceElement.scrollTop=sourceElement.scrollHeight;sourceElement.classList?.toggle("has-earlier-text",sourceElement.scrollTop>0);}
  $("chinese").textContent=data.chinese||"";
  $("count").textContent=`本次共 ${data.total||0} 条 · 显示最近20条`;
  const rows=(data.records||[]).map(row=>{const p=document.createElement("p");p.textContent=row.source+"\n"+row.chinese;return p;});
  if(!rows.length){const empty=document.createElement("p");empty.textContent=saveConfirmed?"本次没有识别到可显示的记录。":"本次尚无整理出的记录，识别到内容后会更新。";rows.push(empty);}
  $("history").replaceChildren(...rows);
  if(!busy&&running){paused=!!data.paused;controls();status(data.status||(paused?"已暂停":(selectedSourceKind==="browser-tab"?"正在识别此标签页":"本机字幕会话运行中；声音活动状态未单独确认")));}
  // Offscreen owns browser-tab teardown; a read-only snapshot must never
  // start a second stop/save while another view is completing the first.
  if(selectedSourceKind!=="browser-tab"&&!data.running&&running&&!busy)void stop("本地组件已停止");
  publishCaptureState();
  return;
 }
 if(message.type==="sources"){
  sourceChoices=message.data?.sources||[];renderSourceChoices();
  if(waiter?.type==="sources"){const current=waiter;waiter=null;current.resolve(message.data||{});}
  return;
 }
 if(message.type==="error"){
  const error=new Error(message.error||"本地组件发生错误");
  error.nativeRejected=true;
  if(waiter){const current=waiter;waiter=null;current.reject(error);}else{status(error.message);void disconnectAudio();running=false;stopped=true;port?.disconnect();port=null;lease?.disconnect();controls();}
  return;
 }
 if(waiter&&(message.type==="started"?"start":message.type)===waiter.type){const current=waiter;waiter=null;if(message.data?.ok===false){const error=new Error(message.data.error);error.nativeRejected=true;current.reject(error);}else current.resolve(message.data||message);}
}
function command(type,extra={}){
 if(waiter)return Promise.reject(new Error("正在处理上一项操作，请稍候。"));
 return new Promise((resolve,reject)=>{
  const timeout=setTimeout(()=>{if(waiter?.type===type){waiter=null;reject(new Error("本地组件响应超时；结果可能仍在确认，请查询会话状态后再操作。"));}},type==="start"?95000:type==="stop_save"?65000:type==="set_paused"?60000:35000);
  waiter={type,resolve:value=>{clearTimeout(timeout);resolve(value);},reject:error=>{clearTimeout(timeout);reject(error);}};
  try{sendNative({type,...extra});}catch(error){const current=waiter;waiter=null;current?.reject(error);}
 });
}
async function handleDesktopControl(message){
 try{
  if(message.operation==="prepare-tab"){
   if(running||busy||stopped&&!saveConfirmed&&!desktopClaimAttemptFailed)throw new Error("当前面板正处理会话，请先停止并保存。");
  if(message.userInvoked&&desktopPendingBindingId){if(message.tabId!==tabId)throw new Error("桌面已准备了其他标签页，请回到桌面重新选择后再授权。");authorizedTabId=message.tabId;tabId=message.tabId;targetRevision++;$("tab-list").value=String(tabId);$("target").textContent=`目标网页：窗口 ${message.windowId} · ${message.title||"网页"}`;return{ok:true,state:"awaiting_browser_confirmation"};}
   if(desktopClaimAttemptFailed){stopped=false;saveConfirmed=false;desktopClaimAttemptFailed=false;nativeSession=false;}
   selectedSourceKind="browser-tab";$("source-kind").value=selectedSourceKind;tabId=message.tabId;title=message.title||"网页翻译";desktopPendingBindingId=message.bindingId||null;desktopPendingRequestId=message.requestId||null;desktopClaimedBindingId=null;desktopClaimedRequestId=null;desktopClaimAttemptFailed=false;activeDesktopBindingId=null;activeDesktopRequestId=null;
   if(message.userInvoked){authorizedTabId=message.tabId;awaitingAuthorization=false;}
   targetRevision++;$("tab-list").value=String(tabId);
   sourceChoices=[];renderSourceChoices();$("target").textContent=message.userInvoked?"已授权目标标签页；请回到此浮窗开始。":"桌面已选定标签页；请先在该网页点击工具栏图标授权，再回到浮窗开始。";
   await refreshTabs(tabId);
   return{ok:true,state:"awaiting_browser_confirmation"};
  }
  if(message.operation==="select-source"){
   if(running||busy||stopped&&!saveConfirmed)throw new Error("当前面板正处理会话，请先停止并保存。");
   if(!supportedSourceKinds.has(message.sourceKind))throw new Error("声音来源无效。");
   selectedSourceKind=message.sourceKind;$("source-kind").value=selectedSourceKind;sourceChoices=[];renderSourceChoices();
   return{ok:true,state:"ready"};
  }
  if(message.operation==="cancel-prepare"){
   if(!running&&!busy&&(!message.bindingId||message.bindingId===desktopPendingBindingId)){selectedSourceKind="browser-tab";if(floating)tabId=null;desktopPendingBindingId=null;desktopPendingRequestId=null;sourceChoices=[];renderSourceChoices();return{ok:true,state:"idle"};}
   return{ok:false,error:"当前会话已开始，不能取消为开始请求。"};
  }
  if(message.operation==="get-state"){
   if(message.sessionId&&message.sessionId!==nativeSessionId)throw new Error("会话已变化，请刷新桌面状态后重试。");
   if(message.pendingRequestId&&message.pendingRequestId!==desktopPendingRequestId&&message.pendingRequestId!==activeDesktopRequestId&&message.pendingRequestId!==desktopClaimedRequestId)throw new Error("桌面开始请求已变化，请重新准备标签页。");
   if(message.bindingId&&message.bindingId!==desktopPendingBindingId&&message.bindingId!==activeDesktopBindingId&&message.bindingId!==desktopClaimedBindingId)throw new Error("桌面授权已变化，请重新准备标签页。");
   const state=running?(paused?"paused":"running"):stopped&&saveConfirmed?"saved":desktopClaimedBindingId?(desktopClaimAttemptFailed?"failed_before_start":"starting"):stopped?"unknown":"idle";
   return{ok:true,state,sessionId:nativeSessionId,desktopRequestId:activeDesktopRequestId||desktopPendingRequestId||desktopClaimedRequestId,desktopBindingId:activeDesktopBindingId||desktopPendingBindingId||desktopClaimedBindingId,paused,snapshot:projectControlSnapshot(lastNativeSnapshot)};
  }
  if(message.operation==="set_paused"){
   if(!running||message.sessionId!==nativeSessionId)throw new Error("会话已变化，请刷新桌面状态后重试。");
   const result=selectedSourceKind==="browser-tab"
    ? await chrome.runtime.sendMessage({type:"offscreen-command",operation:"pause",paused:!!message.paused,sessionId:message.sessionId})
    : await command("set_paused",{session_id:message.sessionId,paused:!!message.paused});
   if(!result?.ok)throw new Error(result?.error||"暂停或继续未确认。");paused=!!result.paused;lastNativeSnapshot=result.snapshot||lastNativeSnapshot;controls();publishCaptureState();
   return{ok:true,state:paused?"paused":"running",paused,sessionId:nativeSessionId,snapshot:projectControlSnapshot(lastNativeSnapshot)};
  }
  if(message.operation==="stop_save"){
   if(!running||message.sessionId!==nativeSessionId)throw new Error("会话已变化，未执行停止请求。");
   const result=selectedSourceKind==="browser-tab"
    ? await chrome.runtime.sendMessage({type:"offscreen-command",operation:"stop-save",sessionId:message.sessionId})
    : await stop("桌面已请求停止并保存。","stop_save",message.sessionId,true);
   if(!result?.ok)throw new Error(result?.error||"本机尚未确认停止或保存。");saveConfirmed=true;savePending=false;running=false;stopped=true;paused=false;
   return{ok:true,state:"saved",paused:false,sessionId:message.sessionId,snapshot:projectControlSnapshot(lastNativeSnapshot)};
  }
  throw new Error("不支持的桌面控制请求。");
 }catch(error){return{ok:false,error:String(error?.message||"control-failed").slice(0,240)};}
}
async function claim(){
 return new Promise((resolve,reject)=>{
  lease=chrome.runtime.connect({name:"capture-owner"});let answered=false;
  const timeout=setTimeout(()=>reject(new Error("无法确认标签页占用状态")),3000);
  lease.onMessage.addListener(message=>{if(message?.type==="desktop-control"){const activeLease=lease;void handleDesktopControl(message).then(result=>{if(message.operation==="stop_save"&&result?.ok)deferredOwnerReleaseRequestId=message.requestId;activeLease?.postMessage({type:"desktop-control-result",requestId:message.requestId,result});});return;}if(message?.type==="desktop-control-ack"&&message.requestId===deferredOwnerReleaseRequestId){deferredOwnerReleaseRequestId=null;const activeLease=lease;activeLease?.disconnect();if(lease===activeLease)lease=null;return;}answered=true;clearTimeout(timeout);message.granted?resolve():reject(new Error("已有另一个标签页正在识别，请先停止并关闭那个面板。"));});
  lease.onDisconnect.addListener(()=>{if(!answered){clearTimeout(timeout);reject(new Error("无法获取捕获权限"));}});
 });
}
function base64(buffer){let text="";for(const value of new Uint8Array(buffer))text+=String.fromCharCode(value);return btoa(text);}
async function disconnectAudio(){
 clearInterval(timer);timer=null;snapshotPending=false;
 pending.clear();
 for(const track of stream?.getTracks()||[])track.stop();stream=null;
 source?.disconnect();worklet?.disconnect();mute?.disconnect();source=worklet=mute=null;
 const old=context;context=null;if(old)await old.close().catch(()=>{});
}
function attachActiveRuntimeSession(activeSession){
 const snapshot=activeSession?.snapshot;
 if(!snapshot?.running||typeof snapshot.session_id!=="string")return false;
 const kind=activeSession.source_kind;
 if(!supportedSourceKinds.has(kind)||kind==="browser-tab")return false;
 selectedSourceKind=kind;nativeSessionId=snapshot.session_id;lastNativeSnapshot=snapshot;
 $("source-kind").value=kind;
 nativeSession=true;running=true;paused=!!snapshot.paused;stopped=false;saveConfirmed=false;
 receive({type:"snapshot",data:snapshot});
 status("已连接到 StudySub 当前翻译会话；桌面与扩展正在共同显示同一记录。");
 controls();publishCaptureState();
 return true;
}
async function connectNative(){
 if(port)return;
 nativeSession=false;
 connectionError=null;
 if(typeof chrome.runtime?.connectNative!=="function")throw new Error(friendlyConnectionError("chrome.runtime.connectNative is not a function"));
 const connection=chrome.runtime.connectNative("com.studysub.captions");port=connection;
 connection.onMessage.addListener(message=>{if(port===connection)receive(message);});
 connection.onDisconnect.addListener(()=>{
  const reported=chrome.runtime.lastError?.message;
  if(port!==connection)return;
  const error=friendlyConnectionError(reported||"本地组件连接已关闭，请重新开始此标签页。");connectionError=error;
  if(waiter){const current=waiter;waiter=null;current.reject(new Error(error));}
  void disconnectAudio();port=null;running=false;stopped=false;paused=false;pending.clear();lease?.disconnect();controls();status(error);
 });
 try{
  const hello=await command("hello");if(port!==connection)throw new Error(connectionError||"本地组件已断开");
  if(hello.active_session)attachActiveRuntimeSession(hello.active_session);
 }
 catch(error){if(port===connection){port=null;connection.disconnect();}throw error;}
}
function renderSourceChoices(){
 const choices=sourceChoices.filter(item=>item.kind===selectedSourceKind);
 const select=$("source-list"),old=select.value;
 const options=choices.map(item=>{const option=document.createElement("option");option.value=item.token;option.textContent=item.label;return option;});
 const empty=document.createElement("option");empty.value="";empty.textContent=choices.length?"请选择声音来源":"没有可用来源，请刷新或检查本机依赖";
 select.replaceChildren(empty,...options);select.value=choices.some(item=>item.token===old)?old:(choices[0]?.token||"");
 controls();
}
async function refreshSources(){
 if(busy||running)return;listing=true;controls();
 try{await connectNative();const result=await command("sources",{source_kind:selectedSourceKind});sourceChoices=result.sources||[];renderSourceChoices();status(sourceChoices.length?"来源列表已刷新。选择后开始；旧令牌过期时请重新刷新。":"没有枚举到此类来源，请检查依赖或重新刷新。");}
 catch(error){status("来源列表刷新失败："+error.message);}finally{listing=false;controls();}
}
async function start(){
 if(running||busy||stopped&&!saveConfirmed)return;
 if(desktopClaimedBindingId){status("上次桌面授权已用于一次启动尝试。请回到桌面控制面板重新准备此标签页，再点击开始。");return;}
 stopRequested=null;terminalReason=null;nativeTerminalReason=null;flowStopping=false;busy=true;controls();status("正在连接本地组件…");
 try{
  const isTab=selectedSourceKind==="browser-tab";
  if(isTab){const chosen=$("tab-list").value;const selected=/^\d+$/.test(chosen)?chosen:String(tabId??"");if(!/^\d+$/.test(selected))throw new Error("请选择要翻译的标签页。");tabId=Number(selected);}
  if(isTab){
   if(!Number.isInteger(tabId)||tabId<0)throw new Error("请回到目标标签页，点击 StudySub 图标打开。 ");
   const tab=await chrome.tabs.get(tabId);
   if(tab.incognito||!/^https?:\/\//i.test(tab.url||""))throw new Error("此页面不能用于标签页翻译，请选择普通网页。");
   title=tab.title||"网页翻译";targetWindow=tab.windowId;
  } else {title="网页翻译";targetWindow=undefined;}
  if(!isTab)await claim();await connectNative();
  if(running&&nativeSession){status("已连接到正在进行的 StudySub 会话；不会重复开始捕获。");return;}
  if(nativeSession){await command("reset");nativeSession=false;}
  stopped=false;savePending=false;saveConfirmed=false;
  if(!sourceChoices.some(item=>item.kind===selectedSourceKind&&item.token===$("source-list").value)){
   const sources=await command("sources",{source_kind:selectedSourceKind});sourceChoices=sources.sources||[];renderSourceChoices();
  }
  const selectedSource=sourceChoices.find(item=>item.kind===selectedSourceKind&&item.token===$("source-list").value);
  if(!selectedSource)throw new Error("所选音源已不可用，请刷新来源列表后重试。");
  if(selectedSourceKind==="application"||selectedSourceKind==="microphone")title=selectedSource.label;
  const dependencies=await command("dependencies",{source_kind:selectedSourceKind});
  if(dependencies.readiness!=="ready"){
   const details=(dependencies.missing||[]).map(item=>item.message).concat((dependencies.unknown||[]).map(item=>item.message||item)).join("；");
   throw new Error("所选音源依赖尚未就绪。请点击“检查/设置所选音源依赖”打开本地检查窗口，完成后再重新开始。"+(details?" "+details:""));
  }
  const recordTitle=$("session-title").value.trim()||title;
  let startedResult;
  if(isTab){
   if(desktopPendingBindingId){desktopClaimedBindingId=desktopPendingBindingId;desktopClaimedRequestId=desktopPendingRequestId;desktopPendingBindingId=null;desktopPendingRequestId=null;}
   const preflightPort=port;port=null;preflightPort?.disconnect();
   const response=await chrome.runtime.sendMessage({type:"offscreen-command",operation:"start-tab",tabId,title,recordTitle,sourceToken:selectedSource.token,desktopBindingId:desktopClaimedBindingId,desktopRequestId:desktopClaimedRequestId});
   if(!response?.ok){
    if(response?.code==="capture_permission"&&desktopClaimedBindingId){desktopPendingBindingId=desktopClaimedBindingId;desktopPendingRequestId=desktopClaimedRequestId;desktopClaimedBindingId=null;desktopClaimedRequestId=null;}
    if(response?.code==="capture_permission"){awaitingAuthorization=true;await chrome.tabs.update(tabId,{active:true});await chrome.windows.update(targetWindow,{focused:true});}
    throw new Error(response?.error||"后台标签页会话启动失败");
   }
   startedResult={session_id:response.sessionId};
  }else startedResult=await command("start",{source_kind:selectedSourceKind,source_token:selectedSource.token,...(desktopClaimedBindingId?{desktop_binding_id:desktopClaimedBindingId}:{}),title:recordTitle});
  activeDesktopBindingId=desktopClaimedBindingId;activeDesktopRequestId=desktopClaimedRequestId;desktopClaimedBindingId=null;desktopClaimedRequestId=null;desktopClaimAttemptFailed=false;
  nativeSessionId=startedResult.session_id||startedResult.sessionId||null;lastNativeSnapshot=null;
  awaitingAuthorization=false;
  nativeSession=true;
  if(isTab){
   $("target").textContent=`正在翻译：${title}`;
  } else $("target").textContent=`本机来源：${selectedSource.label} · 不依赖浏览器标签页音频`;
  running=true;paused=false;lastAudibleAt=Date.now();status(isTab?"正在识别此标签页 · 音频仅在本机处理":"已连接本机音源；声音活动状态未单独确认");publishCaptureState();
  if(isTab){audioTelemetry=null;startStatePolling();}
 }catch(error){if(desktopClaimedBindingId){desktopClaimAttemptFailed=true;activeDesktopBindingId=desktopClaimedBindingId;activeDesktopRequestId=desktopClaimedRequestId;desktopClaimedBindingId=null;desktopClaimedRequestId=null;desktopPendingBindingId=null;desktopPendingRequestId=null;running=false;stopped=true;saveConfirmed=false;publishCaptureState(error.nativeRejected===true?"failed_before_start":"unknown");}else if(desktopPendingBindingId&&error.nativeRejected===true){const rejectedBindingId=desktopPendingBindingId;desktopPendingBindingId=null;desktopPendingRequestId=null;if(selectedSourceKind==="browser-tab"&&(!activeDesktopBindingId||activeDesktopBindingId!==rejectedBindingId)){selectedSourceKind="browser-tab";sourceChoices=[];renderSourceChoices();}}const reason=connectionError||error.message;await disconnectAudio();const failed=port;port=null;failed?.disconnect();lease?.disconnect();status(reason);}
 finally{busy=false;controls();if(stopRequested&&running)void stop(stopRequested);}
}
function finishSource(reason){terminalReason=reason;void stop(reason);}
async function stop(message="本次翻译已结束",nativeAction="stop",expectedSessionId=null,deferOwnerRelease=false){
 if(selectedSourceKind==="browser-tab"&&nativeSession){
  if(expectedSessionId&&expectedSessionId!==nativeSessionId)throw new Error("会话已变化，未执行停止请求。");
  clearInterval(timer);timer=null;busy=true;controls();status("正在停止并保存翻译，请稍候…");
  try{const result=await chrome.runtime.sendMessage({type:"offscreen-command",operation:"stop-save",sessionId:nativeSessionId});if(!result?.ok)throw new Error(result?.error||"停止或保存尚未确认");
   if(result.snapshot)receive({type:"snapshot",data:result.snapshot});saveConfirmed=true;savePending=false;running=false;stopped=true;paused=false;status((message||"本次翻译已结束")+"；已停止并保存。可查看记录或导出。");publishCaptureState();return{ok:true,snapshot:result.snapshot||lastNativeSnapshot};
  }catch(error){running=false;paused=false;stopped=true;savePending=true;status("采集已停止，但保存尚未确认；请重试保存或检查本机历史："+error.message);publishCaptureState("save_failed");return null;}finally{busy=false;controls();}
 }
 if(busy){stopRequested=message;return null;}if(!running&&!savePending)return null;
 if(expectedSessionId&&expectedSessionId!==nativeSessionId)throw new Error("会话已变化，未执行停止请求。");busy=true;controls();
 status("正在停止并保存翻译，请稍候…");
 await disconnectAudio();
 let confirmed=false;
 try{
  if(!port)throw new Error("本地连接已断开，尚未确认保存；请到本机历史检查。");
  const result=await command(nativeAction,nativeAction==="stop_save"?{session_id:expectedSessionId}:{});
  if(result.snapshot?.running===true)throw new Error("本机组件仍在运行，尚未确认停止。");
  saveConfirmed=true;savePending=false;
  confirmed=true;
  if(result.snapshot)receive({type:"snapshot",data:result.snapshot});
  const safeBackendReason=result.snapshot?.terminalReason?.source!=="user-stop"?result.snapshot?.terminalReason?.safeDescription:null;
  status((nativeTerminalReason||safeBackendReason||terminalReason||message)+"；已停止并保存。可查看记录或导出。");
 }catch(error){saveConfirmed=false;status("停止或保存未确认："+error.message);}
 finally{
  busy=false;
  if(confirmed){running=false;stopped=true;publishCaptureState();if(!deferOwnerRelease)lease?.disconnect();}
  else {const failure=$("status").textContent;running=false;paused=false;stopped=true;savePending=true;status("采集已停止，但保存尚未确认；请重试保存或检查本机历史。 "+failure);}
  controls();
  return confirmed?{ok:true,snapshot:lastNativeSnapshot}:null;
 }
}
$("start").onclick=()=>void start();$("stop").onclick=()=>void stop();
$("float").onclick=async()=>{
 if(busy||(running&&selectedSourceKind!=="browser-tab")||stopped&&!saveConfirmed||floating)return;busy=true;controls();
 try{const result=await chrome.runtime.sendMessage({type:"open-float",tabId,sourceKind:selectedSourceKind});if(!result?.ok)throw new Error(result?.error||"无法打开独立控制窗");status(running?"独立控制窗已打开，正在接回当前翻译。":"独立控制窗已打开，可在其中开始翻译。");
  if(selectedSourceKind==="browser-tab"&&Number.isInteger(targetWindow)&&typeof chrome.sidePanel?.close==="function"){
   const ready=await chrome.runtime.sendMessage({type:"float-view-ready",windowId:result.windowId});
   if(ready?.ok)try{await chrome.sidePanel.close({windowId:targetWindow});}catch{status("独立控制窗已打开；可手动关闭此侧栏，翻译会继续。");}
  }
 }
 catch(error){status(error.message);}finally{busy=false;controls();}
};
$("settings").onclick=async()=>{
 if(busy||running)return;busy=true;controls();
 try{await connectNative();await command("settings");status("已打开本地翻译设置。请保存并关闭设置窗口，再开始翻译；密钥只保存在本机。");}
 catch(error){status(error.message);}finally{busy=false;controls();}
};
$("setup").onclick=async()=>{
 if(busy||running)return;busy=true;controls();status("正在打开本地依赖检查…");
 try{await connectNative();await command("setup",{source_kind:selectedSourceKind});status("已打开本地首次设置窗口；未捕获声音。");}
 catch(error){status(error.message);}finally{busy=false;controls();}
};
$("show").onclick=async()=>{if(busy)return;busy=true;controls();try{await connectNative();await command("history");status("已打开桌面主面板的历史记录与导出。");}catch(error){status(error.message);}finally{busy=false;controls();}};
$("dashboard").onclick=async()=>{if(busy)return;busy=true;controls();try{await connectNative();await command("dashboard");status("已打开桌面主面板。");}catch(error){status(error.message);}finally{busy=false;controls();}};
$("export").onclick=async()=>{
 busy=true;controls();try{const result=await command("export",{format:$("format").value});const bytes=Uint8Array.from(atob(result.content),c=>c.charCodeAt(0));
 const url=URL.createObjectURL(new Blob([bytes],{type:"application/octet-stream"}));const a=document.createElement("a");a.href=url;a.download="StudySub-翻译."+result.format;a.click();setTimeout(()=>URL.revokeObjectURL(url),30000);status("已导出本次翻译");
 }catch(error){status(error.message);}finally{busy=false;controls();}
};
chrome.tabs.onRemoved.addListener(id=>{if(selectedSourceKind==="browser-tab"&&id===tabId)finishSource("目标标签页已关闭");});
chrome.runtime.onMessage.addListener(message=>{
 if(message?.type==="bind-float-tab"&&floating){
  if(running||busy||stopped&&!saveConfirmed){status("请先停止并保存当前翻译，再切换目标标签页。");return;}
  selectedSourceKind="browser-tab";$("source-kind").value=selectedSourceKind;sourceChoices=[];renderSourceChoices();
  tabId=message.tab.id;authorizedTabId=message.userInvoked===true?tabId:null;void (async()=>{await refreshSources();await refreshTabs(tabId);})();status(authorizedTabId===tabId?`已授权目标：窗口 ${message.tab.windowId} · ${message.tab.title||"所选网页"}，正在刷新标签页来源。`:`目标已切换；请在网页工具栏点击 StudySub 授权后再开始。`);return;
 }
 if(message?.type==="bind-float-source"&&floating){
  if(running||busy||stopped&&!saveConfirmed){status("请先停止并保存当前翻译，再切换声音来源。");return;}
  if(!supportedSourceKinds.has(message.sourceKind)){status("所选声音来源无效，请重新选择。");return;}
  selectedSourceKind=message.sourceKind;$("source-kind").value=selectedSourceKind;sourceChoices=[];renderSourceChoices();
  void (async()=>{await refreshSources();if(selectedSourceKind==="browser-tab")await refreshTabs();})();
  status("已切换声音来源，正在刷新可用选项；请确认选择后开始。");return;
 }
 if(message?.type==="side-panel-closed"){
  if(floating||message.info?.path!=="panel.html"+location.search||targetWindow!==undefined&&message.info.windowId!==targetWindow)return;
  void closePanelConnection();return;
 }
 if(message?.type!=="retire-idle-panel"||floating||message.nextTabId===tabId||running||busy)return;
 const old=port;port=null;old?.disconnect();lease?.disconnect();
 stopped=false;saveConfirmed=false;controls();status("已切换到新的标签页，旧连接已释放。请选择网页并开始。");
});
async function closePanelConnection(){
 if(selectedSourceKind==="browser-tab"&&running){status("后台标签页会话继续运行；重新打开扩展面板即可接回控制。 ");return;}
 terminalReason="侧栏已关闭";stopRequested=terminalReason;
 while(busy)await new Promise(resolve=>setTimeout(resolve,50));
 if(running)await stop(terminalReason);
 const old=port;port=null;old?.disconnect();lease?.disconnect();controls();
}
chrome.tabs.onUpdated.addListener((id,change)=>{if(selectedSourceKind==="browser-tab"&&id===tabId&&change.status==="loading")finishSource("目标页面已重新加载，请重新打开面板再开始");});
window.addEventListener("pagehide",()=>{clearInterval(timer);for(const track of stream?.getTracks()||[])track.stop();port?.disconnect();pinPort?.disconnect();lease?.disconnect();});
if(Number.isInteger(tabId)&&tabId>=0)chrome.tabs.get(tabId).then(tab=>{targetWindow=tab.windowId;$("target").textContent=`待翻译：${tab.title||"目标网页"}`;}).catch(()=>status("目标标签页已关闭"));
$("source-kind").value=selectedSourceKind;
controls();
$("source-kind").addEventListener("change",()=>{
 if(running||busy)return;selectedSourceKind=$("source-kind").value;sourceChoices=[];renderSourceChoices();status("正在刷新所选来源…");void refreshSources();if(selectedSourceKind==="browser-tab")void refreshTabs();
});
$("refresh-sources").onclick=()=>void refreshSources();
$("source-list").addEventListener("change",()=>{const item=sourceChoices.find(entry=>entry.token===$("source-list").value);if(item)$("target").textContent=`已选择本机来源：${item.label}`;});
async function refreshTabs(preferred=Number($("tab-list").value)||tabId){
 if(running||busy||listing)return;listing=true;controls();
 const revision=targetRevision;
 try{
  const tabs=(await chrome.tabs.query({})).filter(tab=>!tab.incognito&&/^https?:\/\//i.test(tab.url||""));
  tabs.sort((a,b)=>a.windowId-b.windowId||a.index-b.index);
  const options=tabs.map(tab=>{const option=document.createElement("option");option.value=String(tab.id);option.textContent=`窗口 ${tab.windowId} · ${tab.audible?"正在发声 · ":""}${tab.title||new URL(tab.url).hostname} (#${tab.id})`;return option;});
  const empty=document.createElement("option");empty.value="";empty.textContent="请选择要翻译的网页";
  const selected=revision===targetRevision?preferred:tabId;
  $("tab-list").replaceChildren(empty,...options);$("tab-list").value=tabs.some(t=>t.id===selected)?String(selected):"";
 }catch(error){status("标签页列表读取失败："+error.message);}finally{listing=false;controls();}
}
$("refresh-tabs").onclick=()=>void refreshTabs();
 $("tab-list").addEventListener("change",()=>{const selected=Number($("tab-list").value);if(!Number.isInteger(selected))return;tabId=selected;awaitingAuthorization=false;const revision=++targetRevision;void chrome.tabs.get(selected).then(tab=>{if(revision!==targetRevision)return;targetWindow=tab.windowId;$("target").textContent=`待翻译：${tab.title||"网页"}`;}).catch(()=>status("此标签页已关闭，请刷新列表。"));});
function pinCommand(enabled){
 if(pinWaiter)return Promise.reject(new Error("置顶操作正在进行"));
 return new Promise((resolve,reject)=>{
  const timeout=setTimeout(()=>{pinWaiter=null;const expired=pinPort;pinPort=null;expired?.disconnect();reject(new Error("置顶操作超时"));},7000);
  pinWaiter={resolve:value=>{clearTimeout(timeout);pinWaiter=null;resolve(value);},reject:error=>{clearTimeout(timeout);pinWaiter=null;reject(error);}};
  try{
   if(!pinPort){
    if(typeof chrome.runtime?.connectNative!=="function")throw new Error("本机消息接口不可用");
    const connection=chrome.runtime.connectNative("com.studysub.captions");pinPort=connection;
    connection.onMessage.addListener(message=>{
     if(pinPort!==connection)return;
     if(message.type==="hello"){try{connection.postMessage({type:"pin",token:floatToken,enabled});}catch(error){pinWaiter?.reject(error);}}
     else if(message.type==="pin"){message.data?.ok===false?pinWaiter?.reject(new Error(message.data.error||"置顶失败")):pinWaiter?.resolve(message.data||{});}
     else if(message.type==="error")pinWaiter?.reject(new Error(message.error||"置顶失败"));
    });
    connection.onDisconnect.addListener(()=>{if(pinPort!==connection)return;pinPort=null;pinned=false;$("pin").textContent="置顶";$("pin").setAttribute("aria-label","置顶控制窗");$("pin").title="置顶控制窗";$("pin").setAttribute("aria-pressed","false");pinWaiter?.reject(new Error(chrome.runtime.lastError?.message||"置顶连接已断开"));});
    connection.postMessage({type:"hello"});
   }else pinPort.postMessage({type:"pin",token:floatToken,enabled});
  }catch(error){pinWaiter?.reject(error);}
 });
}
$("pin").onclick=async()=>{if(!floating||busy)return;busy=true;controls();try{const result=await pinCommand(!pinned);pinned=!!result.pinned;$("pin").textContent=pinned?"取消置顶":"置顶";$("pin").setAttribute("aria-label",pinned?"取消置顶控制窗":"置顶控制窗");$("pin").title=pinned?"取消置顶控制窗":"置顶控制窗";$("pin").setAttribute("aria-pressed",String(pinned));}catch(error){status("浮窗置顶未确认："+error.message);}finally{busy=false;controls();}};
if(selectedSourceKind==="browser-tab")void refreshTabs();

panelControlPort=chrome.runtime.connect({name:"panel-context"});
panelControlPort.onMessage.addListener(message=>{
 if(message?.type==="toolbar-dashboard-error"){status("本机程序未能启动："+message.error+"。请检查本地连接后重试。");return;}
 if(message?.type==="panel-context-ready"){panelContextId=message.contextId;return;}
 if(message?.type==="toolbar-target"){
  if(running||busy||selectedSourceKind!=="browser-tab"||desktopPendingBindingId&&message.tabId!==tabId)return;
  tabId=message.tabId;targetWindow=message.windowId;authorizedTabId=tabId;awaitingAuthorization=false;targetRevision++;$("tab-list").value=String(tabId);
  $("target").textContent=`待翻译：${message.title||"网页"}`;
  status("已选择目标网页，请点击开始翻译。");void refreshTabs(tabId);return;
 }
 if(message?.type==="offscreen-session"){
  if(message.event!=="running"&&running&&nativeSessionId&&message.sessionId&&message.sessionId!==nativeSessionId)return;
  if(message.event==="running"){
   if(running&&nativeSessionId&&message.sessionId&&message.sessionId!==nativeSessionId)return;
   selectedSourceKind="browser-tab";$("source-kind").value="browser-tab";nativeSession=true;running=true;paused=false;stopped=false;savePending=false;saveConfirmed=false;nativeSessionId=message.sessionId||nativeSessionId;
   if(Number.isInteger(message.tabId)){tabId=message.tabId;title=message.title||"网页";$("target").textContent=`正在翻译：${title}`;}
   startStatePolling();
   status("正在识别此标签页；关闭侧栏后会继续运行。 ");controls();return;
  }
  if(message.event==="paused"){paused=!!message.paused;running=true;controls();status(paused?"已暂停":"继续识别绑定标签页");return;}
  if(message.event==="snapshot"&&message.snapshot){receive({type:"snapshot",data:message.snapshot});return;}
  if(message.event==="saved"){
   clearInterval(timer);timer=null;
   running=false;stopped=true;savePending=false;saveConfirmed=true;paused=false;if(message.snapshot)receive({type:"snapshot",data:message.snapshot});status((message.reason||"本次翻译已结束")+"；已停止并保存。可查看记录或导出。");controls();return;
  }
  if(message.event==="disconnected"){
   clearInterval(timer);timer=null;
   running=false;paused=false;stopped=false;saveConfirmed=false;nativeSession=false;nativeSessionId=null;
   status((message.error||"本机连接已断开")+"；当前声音已停止接收，请检查本机历史后再重新开始。");controls();return;
  }
  if(message.event==="save-error"){
   clearInterval(timer);timer=null;
   running=false;paused=false;stopped=true;savePending=true;saveConfirmed=false;status("采集已停止，但保存尚未确认；请重试保存或检查本机历史。 "+(message.error||""));controls();return;
  }
 }
 if(message?.type==="theme-state"||message?.type==="theme_state"){
  if(Number.isInteger(message.themeRevision)&&message.themeRevision<themeRevision)return;
  if(Number.isInteger(message.themeRevision))themeRevision=message.themeRevision;
  const value=normalizeTheme(message.theme);applyTheme(value);try{localStorage.setItem(themeStorageKey,value);}catch{}
  const sync=$("theme-sync-status");if(sync)sync.textContent=message.accepted===false?"检测到另一端刚更新主题；已采用桌面端较新的选择。":"";
  return;
 }
 if(message?.type==="theme_sync_pending")return;
 if(message?.type==="theme_connection_error"){
  const currentId=chrome.runtime.id||"未知";
  const base=message.message||"本机组件连接失败";
  $("theme-sync-status").textContent=/forbidden|not allowed|access.*denied/i.test(base)
   ?"本机组件未授权当前扩展。请在桌面“音源与组件”中准备本机连接，并检查加载目录。"
   :"主题暂时只保存在扩展中，连接本机组件后才会同步。扩展 ID："+currentId;
  return;
 }
 if(message?.type==="desktop-panel-request")void handleDesktopControl(message).then(result=>panelControlPort?.postMessage({type:"desktop-panel-result",requestId:message.requestId,result}));
});
$("extension-id").textContent=chrome.runtime.id||"未知";

// Browser-tab controls belong to the Offscreen owner, not this disposable panel.
$("pause").onclick=async()=>{if(busy||!running)return;busy=true;controls();status(paused?"正在继续识别…":"正在暂停识别…");try{const data=selectedSourceKind==="browser-tab"?await chrome.runtime.sendMessage({type:"offscreen-command",operation:"pause",paused:!paused,sessionId:nativeSessionId}):await command("set_paused",{session_id:nativeSessionId,paused:!paused});if(!data?.ok)throw new Error(data?.error||"会话操作失败");paused=!!data.paused;status(paused?"已暂停":"继续识别");publishCaptureState();}catch(error){status(error.message);}finally{busy=false;controls();}};

const originalExport=$("export").onclick;
$("export").onclick=async()=>{
 if(selectedSourceKind!=="browser-tab"||!nativeSession)return originalExport?.();
 busy=true;controls();try{await connectNative();const result=await command("export",{format:$("format").value});
  const bytes=Uint8Array.from(atob(result.content),c=>c.charCodeAt(0));const url=URL.createObjectURL(new Blob([bytes],{type:"application/octet-stream"}));const a=document.createElement("a");a.href=url;a.download="StudySub-翻译."+result.format;a.click();setTimeout(()=>URL.revokeObjectURL(url),30000);status("已导出本次翻译");
 }catch(error){status(error.message);}finally{busy=false;controls();}
};

// When the side panel is reopened, attach to the persistent background owner.
void chrome.runtime.sendMessage({type:"offscreen-command",operation:"get-state"}).then(state=>{
 if(!state?.ok||(!state.running&&state.state!=="save_failed"))return;
 selectedSourceKind="browser-tab";$("source-kind").value="browser-tab";nativeSession=true;nativeSessionId=state.sessionId||null;running=!!state.running;paused=!!state.paused;stopped=!state.running;savePending=state.state==="save_failed";saveConfirmed=false;
 if(Number.isInteger(state.tabId)){tabId=state.tabId;title=state.title||"网页";$("target").textContent=`正在翻译：${title}`;}
 if(running)startStatePolling();
 if(state.snapshot)receive({type:"snapshot",data:state.snapshot});status(savePending?"采集已停止，但保存尚未确认；可重试保存。":paused?"已接回后台会话（暂停中）。":"已接回后台会话；关闭侧栏后会继续运行。");controls();
}).catch(()=>{});

$("diagnose").onclick=async()=>{
 if(busy||running)return;busy=true;controls();diagnosticStatus("正在检查本地连接；不会捕获声音…");
 let connection;
 try{
  const result=await new Promise((resolve,reject)=>{
   let done=false;const timeout=setTimeout(()=>{if(!done){done=true;reject(new Error("本地组件自检超时"));}},7000);
   if(typeof chrome.runtime?.connectNative!=="function"){clearTimeout(timeout);done=true;reject(new Error("chrome.runtime.connectNative is not a function"));return;}
   connection=chrome.runtime.connectNative("com.studysub.captions");
   connection.onMessage.addListener(message=>{if(!done&&message.type==="hello"){done=true;clearTimeout(timeout);resolve(message);}});
   connection.onDisconnect.addListener(()=>{const error=chrome.runtime.lastError?.message;if(!done){done=true;clearTimeout(timeout);reject(new Error(error||"本地组件在握手前退出"));}});
   connection.postMessage({type:"hello"});
  });
  diagnosticStatus("本地连接成功，组件版本 "+(result.version||"未知")+"；未捕获声音。扩展 ID："+(chrome.runtime.id||"未知"));
 }catch(error){diagnosticStatus(friendlyConnectionError(error.message)+"；当前扩展 ID："+(chrome.runtime.id||"未知"));}
 finally{connection?.disconnect();busy=false;controls();}
};
