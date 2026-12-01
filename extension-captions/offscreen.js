"use strict";

// Persistent owner for browser-tab audio. The side panel will become a client
// of this document; keep capture state here so closing the panel cannot tear
// down the stream or the Native Messaging connection.
let session = null;
let stopInFlight = null;
const waiters = new Map();
// Each 16,384-frame block is about 341 ms at 48 kHz. Allow brief native
// messaging/pipe stalls to recover before treating the channel as unhealthy.
const MAX_PENDING_AUDIO_BLOCKS = 24;

function send(port, message) {
  if (!port) throw new Error("本机连接尚未建立");
  port.postMessage(message);
}

function nativeCommand(type, fields = {}) {
  if (!session?.nativePort) return Promise.reject(new Error("本机连接已断开"));
  if (session.waiter) return Promise.reject(new Error("正在处理上一项操作，请稍候"));
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      if (session?.waiter?.type === type) session.waiter = null;
      reject(new Error("本机组件响应超时"));
    }, type === "start" ? 95000 : type === "stop_save" ? 75000 : type === "set_paused" ? 60000 : 35000);
    session.waiter = {
      type,
      resolve: value => { clearTimeout(timer); session.waiter = null; resolve(value); },
      reject: error => { clearTimeout(timer); session.waiter = null; reject(error); }
    };
    try { send(session.nativePort, { type, ...fields }); }
    catch (error) { session.waiter.reject(error); }
  });
}

function connectNativeBridge() {
  return new Promise((resolve, reject) => {
    let port;
    try { port = chrome.runtime.connect({ name: "native-audio" }); }
    catch (error) { reject(new Error(error?.message || "无法连接扩展后台服务")); return; }
    const timer = setTimeout(() => { cleanup(); port.disconnect(); reject(new Error("等待浏览器本机消息通道超时，请重新加载 StudySub 扩展后重试。")); }, 5000);
    const cleanup = () => { clearTimeout(timer); port.onMessage.removeListener(onMessage); port.onDisconnect.removeListener(onDisconnect); };
    const onMessage = message => {
      if (message?.type === "native-bridge-ready") { cleanup(); resolve(port); }
      else if (message?.type === "native-bridge-error") { cleanup(); port.disconnect(); reject(new Error(message.error || "无法连接 StudySub 本机组件")); }
    };
    const onDisconnect = () => { cleanup(); reject(new Error(chrome.runtime.lastError?.message || "扩展后台的本机消息通道已断开。请重新加载 StudySub 扩展后重试。")); };
    port.onMessage.addListener(onMessage);
    port.onDisconnect.addListener(onDisconnect);
  });
}

function publish(type, fields = {}) {
  chrome.runtime.sendMessage({ type: "offscreen-session", event: type, ...fields }).catch(() => {});
}
function publishOwnerState(state) {
  if (!session?.lease) return;
  try { session.lease.postMessage({ type: "capture-state", state, sessionId: session.sessionId || null, tabId: session.tabId, title: session.title, desktopBindingId: session.desktopBindingId || null, desktopRequestId: session.desktopRequestId || null, paused: !!session.paused, snapshot: session.snapshot || null }); } catch {}
}
function scheduleSavedCleanup(active) {
  if (!active.cleanupPromise) active.cleanupPromise = new Promise(resolve => { active.resolveCleanup = resolve; });
  clearTimeout(active.cleanupTimer);
  active.cleanupTimer = setTimeout(() => {
    active.lease?.disconnect();
    if (session === active) session = null;
    active.resolveCleanup?.(); active.resolveCleanup = null;
  }, 300);
}
function claimOwner(lease) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("无法取得后台标签页会话权限")), 4000);
    const onMessage = message => {
      if (message?.granted === true) { clearTimeout(timer); resolve(); }
      else if (message?.granted === false) { clearTimeout(timer); reject(new Error("已有另一项音源正在运行，请先停止并保存")); }
    };
    lease.onMessage.addListener(onMessage);
  });
}

function receiveNative(message, active = session) {
  if (!active || active !== session) return;
  if (message.type === "ack") { if (active.pending.delete(message.request_id)) active.acknowledged = (active.acknowledged || 0) + 1; return; }
  if (message.type === "snapshot") {
    if (active.sessionId && typeof message.data?.session_id === "string" && message.data.session_id !== active.sessionId) return;
    if (Number.isInteger(message.data?.revision) && Number.isInteger(active.snapshot?.revision) && message.data.revision < active.snapshot.revision) return;
    if (typeof message.data?.paused === "boolean") active.paused = message.data.paused;
    active.snapshot = message.data;
    if (typeof message.data?.session_id === "string") active.sessionId = message.data.session_id;
    publish("snapshot", { snapshot: message.data, sessionId: active.sessionId });
    if (message.data?.running === false && active.running) void stopTab(message.data?.terminalReason?.safeDescription || "本机组件已停止");
    return;
  }
  if (message.type === "error") {
    const error = new Error(message.error || "本机组件发生错误");
    active.waiter?.reject(error);
    publish("error", { error: error.message });
    return;
  }
  const waiter = active.waiter;
  if (waiter && (message.type === "started" ? "start" : message.type) === waiter.type) {
    if (message.data?.ok === false) waiter.reject(new Error(message.data.error || "操作失败"));
    else waiter.resolve(message.data || message);
  }
}

function handleNativeDisconnect(reason, active) {
  if (!active || session !== active || active.saved || active.connectionFailed) return;
  active.connectionFailed = true;
  active.waiter?.reject(new Error(reason));
  active.running = false;
  active.phase = "disconnected";
  publish("disconnected", { error: reason });
  void releaseAudio(active).finally(() => {
    active.lease?.disconnect();
    if (session === active) session = null;
  });
}

function encodeBase64(buffer) {
  let binary = "";
  for (const value of new Uint8Array(buffer)) binary += String.fromCharCode(value);
  return btoa(binary);
}

async function releaseAudio(active = session) {
  if (!active) return;
  if (active.releasePromise) return active.releasePromise;
  active.releasePromise = (async () => {
    clearInterval(active.timer); active.timer = null;
    active.pending.clear();
    for (const track of active.stream?.getTracks() || []) track.stop();
    active.source?.disconnect(); active.worklet?.disconnect(); active.mute?.disconnect();
    const context = active.context;
    active.stream = active.context = active.source = active.worklet = active.mute = null;
    await context?.close().catch(() => {});
  })();
  return active.releasePromise;
}

function registerOwnerLease(lease) {
  lease.onMessage.addListener(async message => {
    if (message?.granted === true) {
      if (session?.running) publishOwnerState(session.paused ? "paused" : "running");
      return;
    }
    if (message?.type === "desktop-control-ack" && session?.saved) {
      clearTimeout(session.cleanupTimer);
      lease.disconnect();
      if (session?.lease === lease) session.lease = null;
      const active = session;
      if (active) scheduleSavedCleanup(active);
      return;
    }
    if (message?.type !== "desktop-control") return;
    const activeSession = session;
    let result;
    try {
      if (message.operation === "get-state") result = { ok: true, state: activeSession?.running ? activeSession.paused ? "paused" : "running" : activeSession?.saved ? "saved" : "idle", sessionId: activeSession?.sessionId || null, desktopRequestId: activeSession?.desktopRequestId || null, desktopBindingId: activeSession?.desktopBindingId || null, paused: !!activeSession?.paused, snapshot: activeSession?.snapshot || null };
      else if (message.operation === "set_paused") { const value = await pauseTab(!!message.paused, message.sessionId || null); result = { ok: true, state: value.paused ? "paused" : "running", ...value }; }
      else if (message.operation === "stop_save") {
        if (activeSession?.sessionId !== message.sessionId) throw new Error("会话已变化，未执行桌面停止请求。");
        const reason = message.reasonCode === "idle-timeout" ? "长时间没有新字幕，翻译已自动停止。" : "桌面已请求停止并保存";
        const value = await stopTab(reason, activeSession);
        result = { ok: true, state: "saved", paused: false, sessionId: message.sessionId, snapshot: value.snapshot || null };
      }
      else result = { ok: false, error: "当前后台会话不支持此桌面操作" };
    } catch (error) { result = { ok: false, error: error.message }; }
    lease.postMessage({ type: "desktop-control-result", requestId: message.requestId, result });
    if (message.operation === "stop_save" && result?.ok) scheduleSavedCleanup(activeSession);
  });
  lease.onDisconnect.addListener(() => {
    if (session?.lease !== lease) return;
    session.lease = null;
    if (session.running) setTimeout(() => void reconnectOwnerLease(), 500);
  });
}

async function reconnectOwnerLease() {
  if (!session?.running || session.lease) return;
  try {
    const lease = chrome.runtime.connect({ name: "capture-owner" });
    session.lease = lease;
    registerOwnerLease(lease);
    await claimOwner(lease);
    publishOwnerState(session.paused ? "paused" : "running");
  } catch {
    if (session?.running && !session.lease) setTimeout(() => void reconnectOwnerLease(), 1000);
  }
}

async function startTab(message) {
  if (session?.saved && session.cleanupPromise) await session.cleanupPromise;
  if (session && !session.saved) throw new Error("已有标签页翻译会话正在运行或收尾");
  const reservation = { phase: "starting", saved: false };
  session = reservation;
  let nativePort;
  try { nativePort = await connectNativeBridge(); }
  catch (error) { if (session === reservation) session = null; throw error; }
  session = {
    nativePort, tabId: message.tabId, title: message.title || "网页翻译",
    phase: "starting", pending: new Set(), sequence: 0, running: false, paused: false,
    snapshot: null, waiter: null, stream: null, context: null, source: null,
    worklet: null, mute: null, timer: null, lastAudibleAt: 0
  };
  session.desktopBindingId = message.desktopBindingId || null;
  session.desktopRequestId = message.desktopRequestId || null;
  session.lease = chrome.runtime.connect({ name: "capture-owner" });
  registerOwnerLease(session.lease);
  const active = session;
  nativePort.onMessage.addListener(message => {
    if (message?.type === "native-bridge-error") {
      const error = new Error(message.error || "浏览器与本机组件的连接已断开");
      handleNativeDisconnect(error.message, active);
      return;
    }
    if (message?.type !== "native-bridge-ready") receiveNative(message, active);
  });
  nativePort.onDisconnect.addListener(() => {
    if (session !== active || active.nativePort !== nativePort || active.saved || active.connectionFailed) return;
    const reason = chrome.runtime.lastError?.message || "本机连接已断开";
    handleNativeDisconnect(reason, active);
  });
  try {
    await claimOwner(session.lease);
    let hello = await nativeCommand("hello");
    if (hello.active_session?.state === "unknown" || hello.active_session?.unknown === true) {
      await nativeCommand("ensure_runtime");
      hello = await nativeCommand("hello");
    }
    if (hello.active_session?.state === "unknown" || hello.active_session?.unknown === true) {
      throw new Error("无法确认本机当前会话状态，请先在桌面面板检查；为避免重复采集，暂不开始。");
    }
    if (hello.active_session?.busy === true || hello.active_session?.snapshot?.running === true || hello.active_session?.running === true) {
      throw new Error("本机已有声音来源正在翻译，请先停止并保存，再开始浏览器标签页。");
    }
    const sources = await nativeCommand("sources", { source_kind: "browser-tab" });
    const selected = sources.sources?.find(item => item.kind === "browser-tab");
    if (!selected) throw new Error("本机组件没有提供标签页音源");
    const dependencies = await nativeCommand("dependencies", { source_kind: "browser-tab" });
    if (dependencies.readiness !== "ready") throw new Error("标签页音源依赖尚未就绪");
    const capture = await chrome.runtime.sendMessage({ type: "capture-tab-stream-id", tabId: active.tabId });
    if (!capture?.ok) { const error = new Error(capture?.error || "请在目标网页点击 StudySub 图标，然后重新开始。"); error.code = "capture_permission"; throw error; }
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: capture.streamId } }, video: false
    });
    active.stream = stream;
    if (!stream.getAudioTracks().length) throw new Error("当前标签页没有音轨");
    const context = new AudioContext({ sampleRate: 48000, latencyHint: "interactive" });
    active.context = context;
    await context.audioWorklet.addModule("pcm-worklet.js"); await context.resume();
    const source = context.createMediaStreamSource(stream); active.source = source;
    source.connect(context.destination);
    if (active.desktopBindingId) await nativeCommand("claim_pending", { binding_id: active.desktopBindingId });
    const started = await nativeCommand("start", {
      source_kind: "browser-tab", source_token: selected.token,
      sample_rate: context.sampleRate, title: message.recordTitle || session.title,
      ...(active.desktopBindingId ? { desktop_binding_id: active.desktopBindingId } : {}),
      ...(active.desktopRequestId ? { desktop_request_id: active.desktopRequestId } : {})
    });
    active.sessionId = started.session_id || started.sessionId || null;
    publishOwnerState("running");
    const worklet = new AudioWorkletNode(context, "pcm16-chunker"); active.worklet = worklet;
    const mute = context.createGain(); mute.gain.value = 0; active.mute = mute;
    worklet.port.onmessage = event => {
      if (session !== active || active.phase !== "running" || active.paused || event.data?.type !== "audio") return;
      if (active.pending.size >= MAX_PENDING_AUDIO_BLOCKS) { void stopTab("本机音频通道持续积压，已安全停止并保存", active); return; }
      active.audioBlocks = (active.audioBlocks || 0) + 1;
      const samples = new Int16Array(event.data.buffer); let peak = 0;
      for (let i = 0; i < samples.length; i += 32) peak = Math.max(peak, Math.abs(samples[i]));
      if (peak > 64) active.lastAudibleAt = Date.now();
      const request_id = ++active.sequence; active.pending.add(request_id);
      try { send(active.nativePort, { type: "audio", request_id, pcm16_base64: encodeBase64(event.data.buffer) }); }
      catch (error) { void stopTab(error.message, active); }
    };
    source.connect(worklet); worklet.connect(mute); mute.connect(context.destination);
    for (const track of stream.getAudioTracks()) track.onended = () => void stopTab("目标标签页音轨已结束", active);
    active.phase = "running"; active.running = true;
    active.timer = setInterval(() => {
      if (session !== active || active.phase !== "running" || active.waiter) return;
      try { send(active.nativePort, { type: "snapshot" }); } catch (error) { publish("error", { error: error.message }); }
    }, 700);
    publish("running", { tabId: session.tabId, title: session.title, sessionId: session.sessionId });
    return { ok: true, sessionId: session.sessionId };
  } catch (error) {
    const failedSession = session;
    await releaseAudio(failedSession);
    failedSession?.lease?.disconnect();
    nativePort.disconnect(); if (session === failedSession) session = null;
    throw error;
  }
}

async function stopTab(reason = "本次翻译已结束", target = session, expectedSessionId = null) {
  if (expectedSessionId && expectedSessionId !== target?.sessionId) throw new Error("会话已变化，未执行停止请求。");
  if (stopInFlight) return stopInFlight;
  const active = target;
  if (!active || active.saved) return { ok: true, alreadyStopped: true };
  if (active.phase === "starting") throw new Error("标签页会话仍在启动；请等待启动结果后再停止。");
  if (active.phase !== "running" && active.phase !== "save_failed") throw new Error("标签页会话正在收尾，请等待确认结果。");
  active.phase = "stopping"; active.running = false;
  stopInFlight = (async () => {
    await releaseAudio(active);
    try {
      const reason_code = reason === "长时间没有新字幕，翻译已自动停止。" ? "idle-timeout" : reason === "目标标签页音轨已结束" ? "track-ended" : reason.startsWith("本机音频通道") ? "audio-backlog" :
        reason === "本次翻译已结束" || reason === "桌面已请求停止并保存" || reason === "本机组件已停止" ? "user-stop" : "audio-error";
      const result = await nativeCommand("stop_save", { session_id: active.sessionId, reason_code });
      active.phase = "saved"; active.saved = true;
      active.nativePort.disconnect();
      const snapshot = result.snapshot || active.snapshot;
      publish("saved", { reason: snapshot?.terminalReason?.safeDescription || reason, snapshot, sessionId: active.sessionId });
      publishOwnerState("saved");
      active.snapshot = snapshot;
      scheduleSavedCleanup(active);
      return { ok: true, snapshot };
    } catch (error) {
      active.phase = "save_failed"; active.running = false;
      publishOwnerState("save_failed");
      publish("save-error", { error: error.message, sessionId: active.sessionId });
      throw error;
    }
  })();
  try { return await stopInFlight; } finally { stopInFlight = null; }
}

async function pauseTab(paused, expectedSessionId = null) {
  const active = session;
  if (!active?.running || expectedSessionId && expectedSessionId !== active.sessionId) throw new Error("会话已变化或没有正在进行的标签页会话");
  const result = await nativeCommand("set_paused", { session_id: active.sessionId, paused });
  if (session !== active) throw new Error("标签页会话已变化，未应用迟到的暂停结果");
  active.paused = !!result.paused;
  publish("paused", { paused: active.paused, sessionId: active.sessionId });
  publishOwnerState(active.paused ? "paused" : "running");
  return { ok: true, paused: active.paused, sessionId: active.sessionId };
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (sender.id !== chrome.runtime.id || message?.type !== "offscreen-command" || message.toOffscreen !== true) return;
  const run = async () => {
    if (message.operation === "start-tab") return startTab(message);
    if (message.operation === "pause") {
      return pauseTab(!!message.paused, message.sessionId || null);
    }
    if (message.operation === "stop-save") {
      return stopTab("本次翻译已结束", session, message.sessionId || null);
    }
    if (message.operation === "export") {
      const result = await nativeCommand("export", { format: message.format });
      return { ok: true, ...result };
    }
    if (message.operation === "get-state") return { ok: true, running: !!session?.running, paused: !!session?.paused, state: session?.phase || "idle", sessionId: session?.sessionId || null, tabId: session?.tabId ?? null, title: session?.title || null, snapshot: session?.snapshot || null, audio: session?.running ? { blocks: session.audioBlocks || 0, acknowledged: session.acknowledged || 0, pending: session.pending.size, audible: !!session.audioBlocks && Date.now() - (session.lastAudibleAt || 0) < 3000, context: session.context?.state || "unknown" } : null };
    throw new Error("不支持的后台会话操作");
  };
  run().then(reply, error => reply({ ok: false, error: String(error?.message || "操作失败"), code: error?.code || undefined }));
  return true;
});
