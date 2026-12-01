"use strict";
chrome.sidePanel.setPanelBehavior({openPanelOnActionClick:false}).catch(()=>{});
let owner=null;
let floatWindowId=null;
// Only a real toolbar invocation grants temporary access to the target tab.
// This in-memory map is intentionally cleared on navigation and worker restart.
const authorizedTabs=new Map();
async function findFloat(){
 const contexts=await chrome.runtime.getContexts({contextTypes:["TAB"]});
 const prefix=chrome.runtime.getURL("panel.html")+"?";
 return contexts.find(c=>c.documentUrl?.startsWith(prefix)&&new URL(c.documentUrl).searchParams.get("mode")==="float");
}
if(chrome.runtime.getContexts)void findFloat().then(existing=>{if(existing)floatWindowId=existing.windowId;}).catch(()=>{});
chrome.windows?.onRemoved?.addListener(id=>{if(id===floatWindowId)floatWindowId=null;});
chrome.tabs.onRemoved.addListener(id=>{authorizedTabs.delete(id);for(const[token,item]of tabTokens)if(item.tabId===id)tabTokens.delete(token);if(remoteState.tabId===id)void offscreenCommand("stop-save").catch(()=>{});});
chrome.tabs.onUpdated.addListener((id,change)=>{if(change.url)authorizedTabs.delete(id);if(change.status==="loading"){for(const[token,item]of tabTokens)if(item.tabId===id)tabTokens.delete(token);if(remoteState.tabId===id)void offscreenCommand("stop-save").catch(()=>{});}});
chrome.sidePanel.onClosed?.addListener(info=>{
 chrome.runtime.sendMessage({type:"side-panel-closed",info}).catch(()=>{});
});
let openingFloat=null;
let lastDashboardError=null;
function openDesktopDashboardFromToolbar(){
 let port;
 try{port=chrome.runtime.connectNative("com.studysub.captions");}
 catch(error){lastDashboardError=String(error?.message||"本机组件无法连接");return;}
 let done=false,requested=false;
 const timer=typeof setTimeout==="function"?setTimeout(()=>fail("本机程序启动超时"),30000):null;
 timer?.unref?.();
 function finish(){if(done)return;done=true;if(timer!==null)clearTimeout(timer);try{port.disconnect();}catch{}}
 function fail(message){lastDashboardError=message;for(const context of panelContexts.values())try{context.port.postMessage({type:"toolbar-dashboard-error",error:message});}catch{}finish();}
 port.onMessage.addListener(message=>{
  if(done)return;
  if(message?.type==="hello"&&!requested){requested=true;try{port.postMessage({type:"ensure_runtime"});}catch(error){fail(String(error?.message||"主程序启动请求失败"));}}
  else if(message?.type==="ensure_runtime"){if(message.data?.ok===false)fail(message.data.error||"主程序没有响应");else{lastDashboardError=null;finish();}}
  else if(message?.type==="error")fail(message.error||"本机程序无法启动");
 });
 port.onDisconnect.addListener(()=>{if(!done)fail(chrome.runtime.lastError?.message||"本机组件连接中断");});
 try{port.postMessage({type:"hello"});}catch(error){fail(String(error?.message||"本机组件握手失败"));}
}
const tabTokens=new Map(),controlWaiters=new Map(),pendingStarts=new Map(),terminalStarts=new Map(),panelContexts=new Map(),panelWaiters=new Map();
let controlPort=null,controlGeneration=null,tokenGeneration=crypto.randomUUID();
let ownerContextId=null,pendingTargetContext=null;
let nativeAudioBridge=null;
const remoteState={state:"disconnected",sessionId:null,paused:false,snapshot:null,desktopBindingId:null,desktopRequestId:null};
let offscreenCreation=null;
async function ensureOffscreen(){
 const documentUrl=chrome.runtime.getURL("offscreen.html");
 const contexts=await chrome.runtime.getContexts({contextTypes:["OFFSCREEN_DOCUMENT"],documentUrls:[documentUrl]});
 if(contexts.some(item=>item.documentUrl===documentUrl))return;
 if(!offscreenCreation)offscreenCreation=chrome.offscreen.createDocument({url:"offscreen.html",reasons:["USER_MEDIA"],justification:"持续持有用户明确选择的浏览器标签页音频，并维持本地字幕会话；侧栏关闭后仍可停止或重新连接。"}).finally(()=>{offscreenCreation=null;});
 try{await offscreenCreation;}catch(error){const after=await chrome.runtime.getContexts({contextTypes:["OFFSCREEN_DOCUMENT"],documentUrls:[documentUrl]});if(!after.some(item=>item.documentUrl===documentUrl))throw error;}
}
async function offscreenCommand(operation,fields={}){
 if(operation==="get-state"&&chrome.runtime.getContexts){
  const existing=await chrome.runtime.getContexts({contextTypes:["OFFSCREEN_DOCUMENT"],documentUrls:[chrome.runtime.getURL("offscreen.html")]});
  if(!existing.some(item=>item.documentUrl===chrome.runtime.getURL("offscreen.html")))return{ok:true,running:false,paused:false,state:"idle",sessionId:null,snapshot:null};
 }
 await ensureOffscreen();
 return chrome.runtime.sendMessage({...fields,type:"offscreen-command",operation,toOffscreen:true});
}
let themeRevision=0,themePolling=null,pendingThemeSet=null;
let sharedTheme={type:"theme_state",accepted:true,theme:"light-gray",themeRevision:0};
function broadcastTheme(message){sharedTheme=message;for(const context of panelContexts.values()){try{context.port.postMessage(message);}catch{}}}
function requestSharedTheme(){if(!controlPort||!controlGeneration)return;try{controlPort.postMessage({type:"theme_get",requestId:crypto.randomUUID()});}catch{}}
function sendPendingTheme(){if(!pendingThemeSet||!controlPort||!controlGeneration)return;const pending=pendingThemeSet;pendingThemeSet=null;try{controlPort.postMessage({type:"theme_set",requestId:pending.requestId,theme:pending.theme,baseRevision:pending.baseRevision});}catch(error){pendingThemeSet=pending;broadcastTheme({type:"theme_connection_error",message:error.message||"本机组件连接已断开"});}}
function controlConnect(){
 if(controlPort)return;let port;try{
  if(typeof chrome.runtime?.connectNative!=="function")throw new Error("当前浏览器扩展环境不支持本机消息，请在扩展管理页重新加载 StudySub 扩展。");
  port=chrome.runtime.connectNative("com.studysub.captions");controlPort=port;
 }catch(error){broadcastTheme({type:"theme_connection_error",message:error?.message||"无法连接本机组件"});return;}
 port.onMessage.addListener(message=>{
  if(port!==controlPort)return;
  if(message?.type==="control_ready"){
   controlGeneration=message.generation;
   if(typeof message.theme==="string"&&Number.isInteger(message.themeRevision))broadcastTheme({type:"theme_state",accepted:true,theme:message.theme,themeRevision:message.themeRevision});
   sendPendingTheme();requestSharedTheme();
   if(themePolling===null&&typeof setInterval==="function")themePolling=setInterval(()=>{if(panelContexts.size)requestSharedTheme();else if(themePolling!==null){clearInterval(themePolling);themePolling=null;}},1300);
   return;
  }
  if(message?.type==="theme_state"&&Number.isInteger(message.themeRevision)){
   themeRevision=message.themeRevision;
   broadcastTheme({type:"theme_state",accepted:message.accepted!==false,theme:message.theme,themeRevision:message.themeRevision,requestId:message.requestId});
   return;
  }
  if(message?.type==="control_request")void handleControlRequest(message);
  if(message?.type==="control_cancel_pending")void cancelExpiredPending(message.bindingId,message.state,true);
 });
 port.onDisconnect.addListener(()=>{const reportedError=chrome.runtime.lastError?.message;if(controlPort!==port)return;controlPort=null;controlGeneration=null;tabTokens.clear();remoteState.state="disconnected";if(themePolling!==null){clearInterval(themePolling);themePolling=null;}broadcastTheme({type:"theme_connection_error",message:reportedError||"本机组件已断开"});});
 port.postMessage({type:"control_hello",protocol:1});
}
function respondControl(request,ok,state,data=null,error=null,sessionId=remoteState.sessionId){
 if(!controlPort||!controlGeneration)return;
 controlPort.postMessage({type:"control_response",response:{requestId:request.requestId,generation:request.generation,ok,state,sessionId,data,error}});
}
const terminalPendingStates=new Set(["cancelled","expired_unclaimed","failed_before_start","saved"]);
const activePendingStates=new Set(["claimed","starting","running","paused","unknown"]);
function rememberPendingTerminal(requestId,item,state,sessionId=null){
 if(!requestId||!terminalPendingStates.has(state))return;
 terminalStarts.set(requestId,{...item,state,sessionId:sessionId||null,terminalAt:Date.now()});
 while(terminalStarts.size>128)terminalStarts.delete(terminalStarts.keys().next().value);
 pendingStarts.delete(requestId);
 if(pendingTargetContext===item?.contextId)pendingTargetContext=null;
 if(remoteState.desktopRequestId===requestId){remoteState.state=state;remoteState.sessionId=sessionId||null;}
}
function prunePendingTerminals(){for(const[id,item]of terminalStarts)if(Date.now()-item.terminalAt>600000)terminalStarts.delete(id);}
async function cancelExpiredPending(bindingId,terminalState="expired_unclaimed",hostConfirmedUnclaimed=false){
 const pending=[...pendingStarts.entries()].find(([,item])=>item.bindingId===bindingId);
 if(!pending)return;
 const [requestId,item]=pending,context=panelContexts.get(item.contextId);
 if(context){
  const result=owner&&ownerContextId===item.contextId
   ?await ownerRequest("cancel-prepare",{bindingId:item.bindingId})
   :await panelRequest(context.port,"cancel-prepare",{bindingId:item.bindingId});
  if(!result?.ok&&!hostConfirmedUnclaimed){
   // Local TTL alone cannot win the claim race. A busy/rejecting panel may be
   // between media preparation and the Host's atomic claim decision.
   remoteState.desktopBindingId=bindingId;remoteState.desktopRequestId=requestId;remoteState.state="unknown";
   return{terminal:false,state:"unknown",sessionId:remoteState.sessionId};
  }
  if(!result?.ok&&!hostConfirmedUnclaimed&&remoteState.desktopRequestId===requestId&&activePendingStates.has(remoteState.state))
   return{terminal:false,state:remoteState.state,sessionId:remoteState.sessionId};
 }else if(!hostConfirmedUnclaimed){
  remoteState.desktopBindingId=bindingId;remoteState.desktopRequestId=requestId;remoteState.state="unknown";
  return{terminal:false,state:"unknown",sessionId:remoteState.sessionId};
 }
 const finalState=terminalState==="cancelled"?"cancelled":"expired_unclaimed";
 rememberPendingTerminal(requestId,item,finalState);
 if(remoteState.state==="awaiting_browser_confirmation")remoteState.state=finalState;
 return{terminal:true,state:finalState,sessionId:null};
}
function ownerRequest(operation,fields={}){
 if(!owner)return Promise.resolve(null);const requestId=crypto.randomUUID();
 const timeoutMs=operation==="set_paused"||operation==="stop_save"?80000:operation==="prepare-tab"?15000:10000;
 return new Promise(resolve=>{const timer=setTimeout(()=>{controlWaiters.delete(requestId);resolve(null);},timeoutMs);controlWaiters.set(requestId,value=>{clearTimeout(timer);resolve(value);});owner.postMessage({type:"desktop-control",requestId,operation,...fields});});
}
function panelForWindow(windowId){return [...panelContexts.values()].find(item=>item.windowId===windowId&&item.floating)?.port||null;}
function panelRequest(port,operation,fields={}){
 if(!port)return Promise.resolve(null);const requestId=crypto.randomUUID();
 return new Promise(resolve=>{const timer=setTimeout(()=>{panelWaiters.delete(requestId);resolve(null);},8000);panelWaiters.set(requestId,value=>{clearTimeout(timer);resolve(value);});port.postMessage({type:"desktop-panel-request",requestId,operation,...fields});});
}
async function waitPanelWindow(windowId){const deadline=Date.now()+8000;while(Date.now()<deadline){const panel=panelForWindow(windowId);if(panel)return panel;await new Promise(resolve=>setTimeout(resolve,100));}return null;}
function safeTab(tab){return !tab.incognito&&Number.isInteger(tab.id)&&Number.isInteger(tab.windowId)&&/^https?:\/\//i.test(tab.url||"");}
async function handleControlRequest(request){
 const requestId=request.requestId;
 try{
  if(!["list_tabs","prepare_start","get_state","set_paused","stop_save","cancel_pending","focus_controls"].includes(request.operation))throw new Error("unsupported-operation");
  if(request.operation==="list_tabs"){
   const tabs=(await chrome.tabs.query({})).filter(safeTab).sort((a,b)=>a.windowId-b.windowId||a.index-b.index);
   tabTokens.clear();const expiresAt=Date.now()+120000;
   const safe=tabs.map((tab,index)=>{const token=crypto.randomUUID().replaceAll("-","");tabTokens.set(token,{tabId:tab.id,windowId:tab.windowId,url:tab.url,expiresAt,generation:tokenGeneration});return{token,title:String(tab.title||"网页").slice(0,180),windowId:tab.windowId,displayId:index+1};});
   respondControl(request,true,"ready",{tabs:safe,expiresAt,extensionId:chrome.runtime.id,extensionVersion:chrome.runtime.getManifest?.().version||null});return;
  }
  if(request.operation==="prepare_start"){
   const token=request.data?.tabToken,entry=tabTokens.get(token);
   const bindingId=request.data?.desktopBindingId;
   if(typeof bindingId!=="string"||!/^[0-9a-f]{32}$/.test(bindingId))throw new Error("desktop-binding-invalid");
   if(!entry||entry.expiresAt<=Date.now()||entry.generation!==tokenGeneration)throw new Error("tab-token-expired-refresh-list");
   const tab=await chrome.tabs.get(entry.tabId);if(!safeTab(tab)||tab.windowId!==entry.windowId||tab.url!==entry.url){tabTokens.delete(token);throw new Error("tab-navigated-refresh-list");}
   if(remoteState.state==="unknown"||remoteState.sessionId&&["running","paused","starting","stopping"].includes(remoteState.state))throw new Error("another-session-active-or-unknown");
   if(remoteState.state==="failed"&&remoteState.desktopRequestId){const old=pendingStarts.get(remoteState.desktopRequestId);if(old?.bindingId===remoteState.desktopBindingId){pendingStarts.delete(remoteState.desktopRequestId);if(pendingTargetContext===old.contextId)pendingTargetContext=null;}}
   let targetPort;
   if(owner)targetPort=owner;
   else {const opened=await openFloat(entry.tabId,"browser-tab");targetPort=opened.windowId?panelForWindow(opened.windowId):null;if(!targetPort&&opened.windowId)targetPort=await waitPanelWindow(opened.windowId);}
   if(!targetPort)throw new Error("target-panel-not-ready");
   const context=[...panelContexts.values()].find(item=>item.port===targetPort);if(!context)throw new Error("target-panel-context-expired");
    const target=owner?await ownerRequest("prepare-tab",{tabId:entry.tabId,windowId:entry.windowId,title:tab.title||"网页",bindingId,requestId}):await panelRequest(targetPort,"prepare-tab",{tabId:entry.tabId,windowId:entry.windowId,title:tab.title||"网页",bindingId,requestId});
   if(!target?.ok)throw new Error(target?.error||"panel-not-ready");
   remoteState.sessionId=null;remoteState.desktopBindingId=null;remoteState.desktopRequestId=null;remoteState.state="awaiting_browser_confirmation";
   pendingTargetContext=context.contextId;
   pendingStarts.set(requestId,{tabId:entry.tabId,windowId:entry.windowId,contextId:pendingTargetContext,bindingId,expiresAt:Date.now()+90000});
   remoteState.state="awaiting_browser_confirmation";
   respondControl(request,true,remoteState.state,{message:"请在目标网页工具栏授权，并在扩展面板点击开始。",targetContextId:pendingTargetContext});return;
  }
  if(request.operation==="focus_controls"){
   if(floatWindowId!==null)await chrome.windows.update(floatWindowId,{focused:true});
   respondControl(request,true,"focused");return;
  }
   if(request.operation==="get_state"){
    const pendingRequestId=request.data?.pendingRequestId;
    if(request.sessionId){
     if(remoteState.sessionId!==request.sessionId||request.data?.pendingRequestId!==remoteState.desktopRequestId)throw new Error("stale-session-id");
     const panel=await ownerRequest("get-state",{sessionId:request.sessionId});
     if(!panel?.ok||panel.sessionId!==request.sessionId||panel.desktopRequestId!==remoteState.desktopRequestId)throw new Error("session-owner-changed");
     remoteState.state=panel.state;remoteState.paused=!!panel.paused;remoteState.snapshot=panel.snapshot||null;
    }else{
     if(typeof pendingRequestId!=="string")throw new Error("pending-request-id-required");
     const pending=pendingStarts.get(pendingRequestId),terminal=terminalStarts.get(pendingRequestId);
     if(terminal){
      respondControl(request,true,terminal.state,{paused:false,snapshot:null,pendingRequestId},null,terminal.sessionId);return;
     }else if(pending){
      const belongsToCurrent=!remoteState.desktopRequestId||remoteState.desktopRequestId===pendingRequestId;
      if(owner){
       const panel=await ownerRequest("get-state",{pendingRequestId,bindingId:pending.bindingId});
       if(!panel?.ok||panel.desktopRequestId!==pendingRequestId||panel.desktopBindingId!==pending.bindingId)throw new Error("pending-panel-owner-changed");
       if(activePendingStates.has(panel.state)){
        if(belongsToCurrent){remoteState.desktopBindingId=pending.bindingId;remoteState.desktopRequestId=pendingRequestId;remoteState.state=panel.state;}
        respondControl(request,true,panel.state,{paused:!!panel.paused,snapshot:panel.snapshot||null,pendingRequestId},null,panel.sessionId||null);return;
       }else if(panel.state==="saved"||panel.state==="failed_before_start"){
        rememberPendingTerminal(pendingRequestId,pending,panel.state,panel.sessionId);
        respondControl(request,true,panel.state,{paused:!!panel.paused,snapshot:panel.snapshot||null,pendingRequestId},null,panel.sessionId||null);return;
       }else if(pending.expiresAt<=Date.now()){
        const outcome=await cancelExpiredPending(pending.bindingId);
        const expired=terminalStarts.get(pendingRequestId);
        respondControl(request,true,expired?.state||outcome?.state||"unknown",{paused:false,snapshot:null,pendingRequestId},null,expired?.sessionId||outcome?.sessionId||null);return;
       }else {
        const state=panel.state==="idle"?"awaiting_browser_confirmation":panel.state;
        if(belongsToCurrent)remoteState.state=state;
        respondControl(request,true,state,{paused:!!panel.paused,snapshot:panel.snapshot||null,pendingRequestId},null,panel.sessionId||null);return;
       }
      }else if(remoteState.desktopRequestId===pendingRequestId&&activePendingStates.has(remoteState.state)){
       // A claimed/unknown request remains scoped and queryable after its panel disconnects.
       respondControl(request,true,remoteState.state,{paused:remoteState.paused,snapshot:remoteState.snapshot,pendingRequestId},null,remoteState.sessionId);return;
      }else if(pending.expiresAt>Date.now()&&remoteState.state==="awaiting_browser_confirmation"){
       // The pending browser authorization remains queryable until its TTL.
       respondControl(request,true,"awaiting_browser_confirmation",{paused:false,snapshot:null,pendingRequestId},null,null);return;
      }else if(pending.expiresAt<=Date.now()){
       rememberPendingTerminal(pendingRequestId,pending,"expired_unclaimed");
       respondControl(request,true,"expired_unclaimed",{paused:false,snapshot:null,pendingRequestId},null,null);return;
      }else throw new Error("pending-panel-disconnected");
     }else throw new Error("pending-request-unknown");
    }
    const state=remoteState.state;
    respondControl(request,true,state,{paused:remoteState.paused,snapshot:remoteState.snapshot,pendingRequestId:request.sessionId?remoteState.desktopRequestId:pendingRequestId});return;
  }
  if(request.operation==="cancel_pending"){
   const pendingId=request.data?.requestId,pending=pendingStarts.get(pendingId);
   const terminal=terminalStarts.get(pendingId);
   if(remoteState.desktopRequestId===pendingId&&remoteState.desktopBindingId&&activePendingStates.has(remoteState.state)){
    respondControl(request,true,remoteState.state,{pendingRequestId:pendingId});return;
   }
   if(terminal){respondControl(request,true,terminal.state,{pendingRequestId:pendingId});return;}
   if(!pending)throw new Error("pending-request-unknown");
   const expired=pending.expiresAt<=Date.now();
   const context=panelContexts.get(pending.contextId);if(!context)throw new Error("pending-panel-disconnected");
   const result=owner&&ownerContextId===pending.contextId
    ?await ownerRequest("cancel-prepare",{bindingId:pending.bindingId})
    :await panelRequest(context.port,"cancel-prepare",{bindingId:pending.bindingId});
   if(!result?.ok&&remoteState.desktopRequestId===pendingId&&activePendingStates.has(remoteState.state)){
    respondControl(request,true,remoteState.state,{pendingRequestId:pendingId});return;
   }
   if(!result?.ok)throw new Error(result?.error||"pending-cancel-rejected");
   const state=expired?"expired_unclaimed":"cancelled";rememberPendingTerminal(pendingId,pending,state);
   respondControl(request,true,state,{pendingRequestId:pendingId});return;
  }
  if(request.operation==="set_paused"||request.operation==="stop_save"){
   if(!request.sessionId||request.sessionId!==remoteState.sessionId)throw new Error("stale-session-id");
   const result=await ownerRequest(request.operation,{sessionId:request.sessionId,paused:request.data?.paused,reasonCode:request.data?.reasonCode});
   if(!result?.ok)throw new Error(result?.error||"panel-disconnected");
   remoteState.state=result.state|| (request.operation==="stop_save"?"saved":result.paused?"paused":"running");
   remoteState.paused=!!result.paused;remoteState.sessionId=result.sessionId||remoteState.sessionId;
    if(request.operation==="stop_save"&&remoteState.state==="saved"){
     const requestId=remoteState.desktopRequestId,item=pendingStarts.get(requestId)||{bindingId:remoteState.desktopBindingId};
     rememberPendingTerminal(requestId,item,"saved",request.sessionId);
     remoteState.sessionId=request.sessionId;remoteState.snapshot=result.snapshot||remoteState.snapshot;
    }
   respondControl(request,true,remoteState.state,{paused:remoteState.paused,snapshot:result.snapshot||remoteState.snapshot});return;
  }
  throw new Error("unsupported-operation");
 }catch(error){respondControl(request,false,"failed",null,String(error?.message||"control-failed").slice(0,240));}
}
controlConnect();
chrome.runtime.onStartup.addListener(controlConnect);chrome.runtime.onInstalled.addListener(controlConnect);
async function openFloat(tabId,sourceKind="browser-tab"){
 const allowed=new Set(["browser-tab","system","application","microphone"]);
 if(!allowed.has(sourceKind))throw new Error("不支持所选声音来源，请重新选择。");
 // Discover our own documents after a service-worker restart, without scanning
 // browsing history or requesting access to unrelated page URLs.
 const contexts=await chrome.runtime.getContexts({contextTypes:["TAB"]});
 const prefix=chrome.runtime.getURL("panel.html");
 const existing=contexts.find(c=>c.documentUrl?.startsWith(prefix+"?")&&new URL(c.documentUrl).searchParams.get("mode")==="float");
 if(existing){floatWindowId=existing.windowId;await chrome.windows.update(existing.windowId,{focused:true});let panel=panelForWindow(existing.windowId)||await waitPanelWindow(existing.windowId);if(sourceKind==="browser-tab"&&Number.isInteger(tabId)){const tab=await chrome.tabs.get(tabId);if(panel)await panelRequest(panel,"prepare-tab",{tabId:tab.id,windowId:tab.windowId,title:tab.title||"网页"});}else if(panel)await panelRequest(panel,"select-source",{sourceKind});return{ok:true,reused:true,windowId:existing.windowId};}
 // Browser-tab capture is owned by Offscreen, so a new control view can attach
 // without moving or restarting the captured stream. Other owners still need
 // their original panel to remain in control.
 const offscreenOwner=owner?.sender?.url===chrome.runtime.getURL("offscreen.html");
 if(owner&&(!offscreenOwner||sourceKind!=="browser-tab"||remoteState.tabId!==tabId||!["running","paused"].includes(remoteState.state)))throw new Error("已有翻译正在进行，请先在原面板停止并保存，再打开独立控制窗。");
 let targetTab=null;
 if(sourceKind==="browser-tab"){
  if(!Number.isInteger(tabId)||tabId<0)throw new Error("标签页音源需要绑定普通网页；请在网页上打开浮窗。");
  targetTab=await chrome.tabs.get(tabId);
  if(!/^https?:\/\//i.test(targetTab.url||""))throw new Error("请在普通网页上打开标签页音源浮窗。");
 }
 const query=new URLSearchParams({mode:"float",source:sourceKind});
 if(targetTab)query.set("tabId",String(tabId));
 const created=await chrome.windows.create({url:chrome.runtime.getURL(`panel.html?${query}`),type:"popup",width:460,height:620,focused:true});
 floatWindowId=created.id;
 return{ok:true,windowId:created.id};
}
chrome.runtime.onMessage.addListener((message,sender,reply)=>{
 if(message?.type==="capture-tab-stream-id"&&sender.id===chrome.runtime.id){
  void (async()=>{
   try{
    const tabId=message.tabId;
    if(!Number.isInteger(tabId))throw new Error("请选择要翻译的网页。");
    const tab=await chrome.tabs.get(tabId);
    if(!safeTab(tab))throw new Error("此页面不能用于标签页翻译，请选择普通网页。");
    const streamId=await chrome.tabCapture.getMediaStreamId({targetTabId:tabId});
    reply({ok:true,streamId});
   }catch(error){
    const message=/has not been invoked for the current page|activeTab permission|Chrome pages cannot be captured/i.test(error?.message||"")
     ?"浏览器尚未授权此标签页。请在目标网页点击工具栏上的 StudySub 图标，然后回到浮窗点击开始。"
     :error?.message||"浏览器未能授权捕获此标签页。";
    reply({ok:false,error:message});
   }
  })();return true;
 }
 if(message?.type==="offscreen-command"&&!message.toOffscreen&&sender.id===chrome.runtime.id&&sender.url!==chrome.runtime.getURL("offscreen.html")){
  offscreenCommand(message.operation,Object.fromEntries(Object.entries(message).filter(([key])=>key!=="type"&&key!=="operation"))).then(reply,error=>reply({ok:false,error:error.message||"后台音频会话未响应"}));return true;
 }
 if(message?.type==="offscreen-session"&&sender.id===chrome.runtime.id){
  const event={type:"offscreen-session",...message};
  for(const context of panelContexts.values())try{context.port.postMessage(event);}catch{}
  if(message.event==="running"){remoteState.state="running";remoteState.sessionId=message.sessionId||null;remoteState.tabId=message.tabId;}
  if(message.event==="paused"){remoteState.state=message.paused?"paused":"running";remoteState.paused=!!message.paused;}
  if(message.event==="snapshot")remoteState.snapshot=message.snapshot||remoteState.snapshot;
  if(message.event==="saved"){remoteState.state="saved";remoteState.snapshot=message.snapshot||remoteState.snapshot;remoteState.tabId=null;}
  if(message.event==="disconnected"||message.event==="save-error")remoteState.state="unknown";
  return;
 }
 if(message?.type==="theme-set"&&sender.id===chrome.runtime.id){
  if(!["system","light-blue","light-gray","pure-dark","neon-lime","violet-signal","crimson-trial","electric-heart"].includes(message.theme))return;
  pendingThemeSet={requestId:crypto.randomUUID(),theme:message.theme,baseRevision:Number.isInteger(message.baseRevision)?message.baseRevision:themeRevision};
  broadcastTheme({type:"theme_sync_pending"});controlConnect();sendPendingTheme();return;
 }
 if(message?.type==="float-view-ready"&&sender.id===chrome.runtime.id){
  if(!Number.isInteger(message.windowId)||message.windowId!==floatWindowId){reply({ok:false});return;}
  void waitPanelWindow(message.windowId).then(panel=>reply({ok:!!panel}),()=>reply({ok:false}));return true;
 }
 if(message?.type!=="open-float"||sender.id!==chrome.runtime.id)return;
 // Concurrent clicks share one creation. Never move a live capture document.
 if(!openingFloat)openingFloat=openFloat(message.tabId,message.sourceKind||"browser-tab").finally(()=>{openingFloat=null;});
 openingFloat.then(reply,error=>reply({ok:false,error:error.message}));
 return true;
});
chrome.action.onClicked.addListener(tab=>{
 if(!Number.isInteger(tab.id))return;
 lastDashboardError=null;
 openDesktopDashboardFromToolbar();
 if(safeTab(tab))authorizedTabs.set(tab.id,tab.url);
 if(safeTab(tab))for(const context of panelContexts.values())try{context.port.postMessage({type:"toolbar-target",tabId:tab.id,windowId:tab.windowId,title:tab.title||"网页"});}catch{}
 if(floatWindowId!==null){
  const targetWindow=floatWindowId;
  void (async()=>{const panel=panelForWindow(targetWindow)||await waitPanelWindow(targetWindow);if(panel)await panelRequest(panel,"prepare-tab",{tabId:tab.id,windowId:tab.windowId,title:tab.title||"网页",userInvoked:true});})();
  chrome.windows.update(floatWindowId,{focused:true}).catch(()=>{floatWindowId=null;});return;
 }
 if(!openingFloat)openingFloat=openFloat(safeTab(tab)?tab.id:null,safeTab(tab)?"browser-tab":"system").finally(()=>{openingFloat=null;});
 void openingFloat.then(async result=>{
  if(!safeTab(tab))return;
  const panel=panelForWindow(result.windowId)||await waitPanelWindow(result.windowId);
  if(panel)await panelRequest(panel,"prepare-tab",{tabId:tab.id,windowId:tab.windowId,title:tab.title||"网页",userInvoked:true});
 }).catch(error=>console.error("StudySub control window:",error.message));
});
chrome.runtime.onConnect.addListener(port=>{
 if(port.name==="native-audio"){
  const offscreenUrl=chrome.runtime.getURL("offscreen.html");
  if(port.sender?.id!==chrome.runtime.id||port.sender?.url!==offscreenUrl){
   try{port.postMessage({type:"native-bridge-error",error:"本机音频桥接只允许 StudySub 后台音频文档连接。"});}catch{}
   port.disconnect();return;
  }
  if(nativeAudioBridge){
   try{port.postMessage({type:"native-bridge-error",error:"本机音频连接已存在，请先停止当前翻译。"});}catch{}
   port.disconnect();return;
  }
  const bridge={port,native:null,closed:false};nativeAudioBridge=bridge;
  const close=()=>{if(bridge.closed)return;bridge.closed=true;if(nativeAudioBridge===bridge)nativeAudioBridge=null;try{bridge.native?.disconnect();}catch{}};
  const allowedNativeTypes=new Set(["hello","ensure_runtime","sources","dependencies","claim_pending","start","audio","snapshot","stop_save","set_paused","export","reset"]);
  port.onMessage.addListener(message=>{
   if(bridge.closed)return;
   if(!message||typeof message.type!=="string"||!allowedNativeTypes.has(message.type)){
    try{port.postMessage({type:"native-bridge-error",error:"后台音频请求类型无效。"});}catch{}
    return;
   }
   if(!bridge.native){try{port.postMessage({type:"native-bridge-error",error:"本机消息通道尚未准备好。"});}catch{}return;}
   try{bridge.native.postMessage(message);}catch(error){try{port.postMessage({type:"native-bridge-error",error:error?.message||"本机消息发送失败。"});}catch{}}
  });
  port.onDisconnect.addListener(close);
  try{
   if(typeof chrome.runtime?.connectNative!=="function")throw new Error("当前浏览器扩展环境未提供本机消息接口，请在扩展管理页重新加载当前安装目录中的 StudySub 扩展。");
   bridge.native=chrome.runtime.connectNative("com.studysub.captions");
   bridge.native.onMessage.addListener(message=>{if(!bridge.closed)try{port.postMessage(message);}catch{}});
   bridge.native.onDisconnect.addListener(()=>{
    if(bridge.closed)return;
    const error=chrome.runtime.lastError?.message||"浏览器与 StudySub 本机组件的连接已断开。";
    try{port.postMessage({type:"native-bridge-error",error});}catch{}
    close();try{port.disconnect();}catch{}
   });
   port.postMessage({type:"native-bridge-ready"});
  }catch(error){
   try{port.postMessage({type:"native-bridge-error",error:error?.message||"无法打开 StudySub 本机消息通道。"});}catch{}
   close();try{port.disconnect();}catch{}
  }
  return;
 }
 if(port.name==="panel-context"){
  const contextId=crypto.randomUUID(),url=port.sender?.url||"";let floating=false,windowId=port.sender?.tab?.windowId??null;
  try{floating=new URL(url).searchParams.get("mode")==="float";}catch{}
  const entry={port,contextId,floating,documentId:port.sender?.documentId||null,windowId};panelContexts.set(contextId,entry);
  if(chrome.runtime.getContexts)void chrome.runtime.getContexts({contextTypes:["TAB"]}).then(contexts=>{const actual=contexts.find(item=>item.documentId===entry.documentId);if(actual){entry.windowId=actual.windowId;if(floating)floatWindowId=actual.windowId;}}).catch(()=>{});
  port.postMessage({type:"panel-context-ready",contextId});
  if(lastDashboardError)port.postMessage({type:"toolbar-dashboard-error",error:lastDashboardError});
  port.postMessage(sharedTheme);controlConnect();requestSharedTheme();
  port.onMessage.addListener(message=>{if(message?.type==="desktop-panel-result"){const resolve=panelWaiters.get(message.requestId);if(resolve){panelWaiters.delete(message.requestId);resolve(message.result);}}});
  port.onDisconnect.addListener(()=>{panelContexts.delete(contextId);if(pendingTargetContext===contextId){pendingTargetContext=null;if(remoteState.state!=="running"&&remoteState.state!=="paused")remoteState.state="disconnected";}});return;
 }
 if(port.name!=="capture-owner")return;
 const isOffscreen=port.sender?.url===chrome.runtime.getURL?.("offscreen.html");
 const ownerContext=[...panelContexts.values()].find(item=>item.documentId&&item.documentId===port.sender?.documentId);
 if(!isOffscreen&&pendingTargetContext&&ownerContext?.contextId!==pendingTargetContext){port.postMessage({granted:false});port.disconnect();return;}
 if(owner){port.postMessage({granted:false});port.disconnect();return;}
 owner=port;ownerContextId=ownerContext?.contextId||null;port.postMessage({granted:true});
 port.onMessage.addListener(message=>{
  if(message?.type==="desktop-control-result"){
   const resolve=controlWaiters.get(message.requestId);if(resolve){controlWaiters.delete(message.requestId);resolve(message.result);port.postMessage({type:"desktop-control-ack",requestId:message.requestId});}
   } else if(message?.type==="capture-state"){
    remoteState.state=message.state;remoteState.sessionId=message.sessionId||null;remoteState.paused=!!message.paused;remoteState.snapshot=message.snapshot||remoteState.snapshot;
   if(Number.isInteger(message.tabId))remoteState.tabId=message.tabId;
   if(message.state==="saved")remoteState.tabId=null;
   const match=message.desktopBindingId?[...pendingStarts.entries()].find(([,item])=>item.bindingId===message.desktopBindingId):null;
   if(match){remoteState.desktopBindingId=message.desktopBindingId;remoteState.desktopRequestId=match[0];}
   else if(message.state==="running"||message.state==="paused"){remoteState.desktopBindingId=null;remoteState.desktopRequestId=null;}
   if(match&&terminalPendingStates.has(message.state))rememberPendingTerminal(match[0],match[1],message.state,message.sessionId);
   if(message.state==="saved"||message.state==="failed_before_start"){
     if(message.desktopBindingId){
      const pending=match?.[1];
      if(pending&&pendingTargetContext===pending.contextId)pendingTargetContext=null;
     }
    }
  }
 });
  port.onDisconnect.addListener(()=>{if(owner===port){owner=null;ownerContextId=null;if(activePendingStates.has(remoteState.state)){remoteState.state="unknown";}else if(!terminalPendingStates.has(remoteState.state)){remoteState.state="disconnected";}for(const [id,resolve] of controlWaiters){controlWaiters.delete(id);resolve(null);}}});
});
