const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

function event() {
  const listeners = [];
  return { addListener: fn => listeners.push(fn), removeListener: fn => { const index = listeners.indexOf(fn); if (index >= 0) listeners.splice(index, 1); }, fire: (...args) => [...listeners].forEach(fn => fn(...args)), listeners };
}

function harness({ holdAck = false, activeSession = null, stopFailure = false, denyCapture = false, coldRuntime = false } = {}) {
  const messages = event(), nativeWrites = [], leaseWrites = [], publications = [], timeline = [];
  let stoppedTracks = 0, nativePort, ownerPort, fakePaused = false, worklet, runtimeReady = !coldRuntime;
  const track = { stop() { stoppedTracks += 1; }, onended: null };
  const stream = { getAudioTracks: () => [track], getTracks: () => [track] };
  class AudioContext {
    constructor() { this.sampleRate = 48000; this.destination = {}; this.audioWorklet = { addModule: async () => {} }; }
    async resume() {}
    async close() {}
    createMediaStreamSource() { return { connect() {}, disconnect() {} }; }
    createGain() { return { gain: { value: 0 }, connect() {}, disconnect() {} }; }
  }
  class AudioWorkletNode { constructor() { worklet = this; this.port = { onmessage: null }; } connect() {} disconnect() {} }
  const chrome = {
    runtime: {
      id: "test-extension", onMessage: messages,
      sendMessage: async message => { publications.push(message); if (message.type === "capture-tab-stream-id") { timeline.push("capture"); return denyCapture ? {ok:false,error:"browser denied"} : {ok:true,streamId:"synthetic-stream"}; } },
      connect: ({ name }) => {
        if (name === "capture-owner") {
          ownerPort = { name, onMessage: event(), onDisconnect: event(), postMessage: message => leaseWrites.push(message), disconnected: false, disconnect() { this.disconnected = true; this.onDisconnect.fire(); } };
          queueMicrotask(() => ownerPort.onMessage.fire({ granted: true }));
          return ownerPort;
        }
        assert.equal(name, "native-audio");
        const bridge = { name, onMessage: event(), onDisconnect: event(), disconnected: false,
          postMessage: message => nativePort.postMessage(message),
          disconnect() { this.disconnected = true; nativePort.disconnect(); this.onDisconnect.fire(); } };
        nativePort = {
          onMessage: event(), onDisconnect: event(),
          disconnect() { this.onDisconnect.fire(); },
          postMessage: message => {
            nativeWrites.push(message);
            timeline.push(message.type);
            if (message.type === "audio") { if (!holdAck) queueMicrotask(() => nativePort.onMessage.fire({ type: "ack", request_id: message.request_id })); return; }
            if (message.type === "ensure_runtime" && coldRuntime) runtimeReady = true;
            const response = message.type === "hello" ? { type: "hello", active_session: runtimeReady ? activeSession : { state:"unknown", unknown:true, busy:true } }
              : message.type === "sources" ? { type: "sources", data: { sources: [{ kind: "browser-tab", token: "tab-token" }] } }
              : message.type === "dependencies" ? { type: "dependencies", data: { readiness: "ready" } }
              : message.type === "start" ? { type: "started", data: { session_id: "session-1" } }
              : message.type === "set_paused" ? (fakePaused = !!message.paused, { type: "set_paused", data: { paused: fakePaused } })
              : message.type === "stop_save" ? { type: "stop_save", data: stopFailure ? { ok: false, error: "Synthetic save failure" } : { snapshot: { running: false, total: 2 } } }
              : message.type === "export" ? { type: "export", data: { content: "eA==", format: "txt" } }
              : { type: message.type, data: { ok: true } };
            queueMicrotask(() => nativePort.onMessage.fire(response));
          }
        };
        nativePort.onMessage.addListener(message => bridge.onMessage.fire(message));
        nativePort.onDisconnect.addListener(() => { bridge.onMessage.fire({ type: "native-bridge-error", error: "Synthetic native disconnect" }); bridge.onDisconnect.fire(); });
        queueMicrotask(() => bridge.onMessage.fire({ type: "native-bridge-ready" }));
        return bridge;
      }
    }
  };
  const context = vm.createContext({ chrome, navigator: { mediaDevices: { getUserMedia: async () => { timeline.push("media"); return stream; } } }, AudioContext, AudioWorkletNode, Uint8Array, Int16Array, Date, Promise, Map, Set, Error, Number, String, Math, Array, Object, btoa, setTimeout, clearTimeout, setInterval, clearInterval, console });
  assert.equal(typeof chrome.runtime.connectNative, "undefined", "Offscreen documents must not depend on connectNative");
  vm.runInContext(fs.readFileSync("extension-captions/offscreen.js", "utf8"), context);
  function command(operation, fields = {}) {
    return new Promise((resolve, reject) => {
      const listener = messages.listeners[0];
      const accepted = listener({ type: "offscreen-command", toOffscreen: true, operation, ...fields }, { id: "test-extension", url: "chrome-extension://test/service-worker.js" }, resolve);
      if (accepted !== true) reject(new Error("message listener did not keep the channel open"));
    });
  }
  return { command, rawMessage: messages.listeners[0], nativeWrites, leaseWrites, publications, timeline, tracks: () => stoppedTracks, getNative: () => nativePort, getWorklet: () => worklet, getOwner: () => ownerPort, getTrack: () => track };
}

test("Offscreen prepares host before requesting and immediately consuming tab permission", async () => {
  const h = harness();
  const result = await h.command("start-tab", {tabId:7,title:"Synthetic"});
  assert.equal(result.ok,true);
  assert.ok(h.timeline.indexOf("dependencies") < h.timeline.indexOf("capture"));
  assert.equal(h.timeline[h.timeline.indexOf("capture") + 1],"media");
  await h.command("stop-save");
});

test("acceptance regression: three sessions including a new tab receive fresh audio after stop", async () => {
  const h = harness({coldRuntime:true});
  for (const tabId of [7,7,8]) {
    assert.equal((await h.command('start-tab',{tabId,title:'Synthetic regression'})).ok,true);
    const initial = await h.command('get-state');
    assert.equal(initial.tabId,tabId);
    assert.equal(initial.audio.blocks,0,'new session must not inherit old audio');
    const samples = new Int16Array(16384); samples[0]=2000;
    h.getWorklet().port.onmessage({data:{type:'audio',buffer:samples.buffer}});
    await new Promise(resolve=>setImmediate(resolve));
    const heard = await h.command('get-state');
    assert.equal(heard.audio.acknowledged,1);
    assert.equal(heard.audio.audible,true);
    assert.equal((await h.command('stop-save')).ok,true);
    assert.equal((await h.command('get-state')).running,false);
  }
  assert.equal(h.tracks(),3,'every completed session releases its audio track');
});

test("a user start launches a missing runtime, then checks its actual state before capture", async () => {
  const h = harness({coldRuntime:true});
  assert.equal((await h.command("start-tab",{tabId:7})).ok,true);
  assert.deepEqual(h.timeline.slice(0,4),["hello","ensure_runtime","hello","sources"]);
  await h.command("stop-save");
  const busy = harness({coldRuntime:true,activeSession:{state:"busy",busy:true}});
  assert.equal((await busy.command("start-tab",{tabId:7})).ok,false);
  assert.equal(busy.timeline.includes("capture"),false);
});

test("a saved owner is released before a quick second start, and stale stop is rejected", async () => {
  const h = harness();
  assert.equal((await h.command("start-tab", {tabId:7,title:"First"})).ok, true);
  const oldOwner = h.getOwner();
  assert.equal((await h.command("stop-save", {sessionId:"session-1"})).ok, true);
  assert.equal((await h.command("start-tab", {tabId:7,title:"Second"})).ok, true);
  assert.equal(oldOwner.disconnected, true);
  const stale = await h.command("stop-save", {sessionId:"previous-session"});
  assert.equal(stale.ok, false);
  assert.equal((await h.command("get-state")).running, true);
  await h.command("stop-save", {sessionId:"session-1"});
});

test("audio status is based on actual sample blocks and acknowledgements", async () => {
  const h = harness();
  await h.command("start-tab", {tabId:7,title:"Synthetic"});
  let state = await h.command("get-state");
  assert.equal(state.audio.blocks, 0);
  assert.equal(state.audio.audible, false);
  const samples = new Int16Array(16384); samples[0] = 2000;
  h.getWorklet().port.onmessage({data:{type:"audio",buffer:samples.buffer}});
  await new Promise(resolve => setImmediate(resolve));
  state = await h.command("get-state");
  assert.equal(state.audio.blocks, 1);
  assert.equal(state.audio.acknowledged, 1);
  assert.equal(state.audio.audible, true);
  await h.command("stop-save");
});

test("an old snapshot cannot replace the current session or stop its capture", async () => {
  const h = harness();
  await h.command("start-tab", {tabId:7,title:"Synthetic"});
  h.getNative().onMessage.fire({type:"snapshot",data:{session_id:"old-session",running:false}});
  const state = await h.command("get-state");
  assert.equal(state.sessionId,"session-1");
  assert.equal(state.running,true);
  assert.equal(h.tracks(),0);
  await h.command("stop-save", {sessionId:"session-1"});
});

test("browser denial releases ownership without opening media or claiming desktop request", async () => {
  const h = harness({denyCapture:true});
  const result = await h.command("start-tab", {tabId:7,desktopBindingId:"a".repeat(32)});
  assert.equal(result.ok,false); assert.equal(result.code,"capture_permission");
  assert.equal(h.timeline.includes("media"),false); assert.equal(h.timeline.includes("claim_pending"),false);
  assert.equal(h.getOwner().disconnected,true);
});

test("Offscreen ignores the original panel broadcast and handles only the worker-routed command", async () => {
  const h = harness();
  let replied = false;
  const accepted = h.rawMessage({ type: "offscreen-command", operation: "get-state" }, { id: "test-extension", url: "chrome-extension://test/panel.html" }, () => { replied = true; });
  assert.notEqual(accepted, true);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(replied, false, "only the service worker may reply to a panel command");
});

test("runtime broadcast reaches worker and Offscreen, but only the single worker-routed copy is accepted", async () => {
  const workerMessages = event(), offscreenMessages = event();
  let routedCopies = 0, createdDocuments = 0;
  const contexts = [{ contextType: "OFFSCREEN_DOCUMENT", documentUrl: "chrome-extension://test-extension/offscreen.html" }];
  const extensionUrl = path => "chrome-extension://test-extension/" + path;
  const dispatch = async (message, url) => {
    const replies = [];
    for (const [source, bus] of [["service-worker.js", workerMessages], ["offscreen.html", offscreenMessages]]) {
      for (const listener of bus.listeners) {
        let resolveReply;
        const pending = new Promise(resolve => { resolveReply = resolve; });
        const accepted = listener(message, { id: "test-extension", url }, value => resolveReply(value));
        if (accepted === true) replies.push(pending);
      }
    }
    if (!replies.length) return undefined;
    const responses = await Promise.all(replies);
    return responses.find(value => value !== undefined);
  };
  const makeRuntime = url => ({
    id: "test-extension", onMessage: url === "service-worker.js" ? workerMessages : offscreenMessages,
    getURL: extensionUrl,
    getContexts: async () => contexts,
    sendMessage: message => dispatch(message, url),
    connect: () => ({ onMessage: event(), onDisconnect: event(), postMessage() {}, disconnect() {} }),
    connectNative: () => { throw new Error("get-state must not open Native Messaging"); },
    onConnect: event(), onStartup: event(), onInstalled: event()
  });
  const workerChrome = {
    runtime: makeRuntime("service-worker.js"),
    action: { onClicked: event() }, tabs: { onRemoved: event(), onUpdated: event(), get: async () => ({}), query: async () => [] },
    windows: { onRemoved: event(), create: async () => ({ id: 1 }), update: async () => ({}) },
    sidePanel: { onClosed: event(), setPanelBehavior: async () => {}, setOptions: async () => {}, open: async () => {} },
    offscreen: { createDocument: async () => { createdDocuments++; contexts.push({ contextType: "OFFSCREEN_DOCUMENT", documentUrl: extensionUrl("offscreen.html") }); } },
    tabCapture: { getMediaStreamId: async () => "synthetic" }
  };
  const offscreenChrome = { runtime: makeRuntime("offscreen.html") };
  const originalAdd = offscreenMessages.addListener;
  offscreenMessages.addListener = listener => originalAdd.call(offscreenMessages, (message, sender, reply) => {
    if (message?.toOffscreen === true) routedCopies++;
    return listener(message, sender, reply);
  });
  const workerContext = vm.createContext({ chrome: workerChrome, console, Promise, URL, URLSearchParams, crypto: { randomUUID: () => "12345678-1234-1234-1234-123456789abc" }, setTimeout, clearTimeout, setInterval, clearInterval });
  vm.runInContext(fs.readFileSync("extension-captions/service-worker.js", "utf8"), workerContext);
  const track = { stop() {}, onended: null };
  class AudioContext { constructor() { this.sampleRate = 48000; this.destination = {}; this.audioWorklet = { addModule: async () => {} }; } async resume() {} async close() {} }
  class AudioWorkletNode { constructor() { this.port = { onmessage: null }; } connect() {} disconnect() {} }
  const offscreenContext = vm.createContext({ chrome: offscreenChrome, console, navigator: { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [track], getTracks: () => [track] }) } }, AudioContext, AudioWorkletNode, Uint8Array, Int16Array, Date, Promise, Map, Set, Error, Number, String, Math, Array, Object, btoa, setTimeout, clearTimeout, setInterval, clearInterval });
  vm.runInContext(fs.readFileSync("extension-captions/offscreen.js", "utf8"), offscreenContext);
  const panelCommand = url => dispatch({ type: "offscreen-command", operation: "get-state" }, url);
  const [first, second] = await Promise.all([panelCommand(extensionUrl("panel.html")), panelCommand(extensionUrl("panel.html?mode=float"))]);
  assert.equal(first.running, false);
  assert.equal(second.running, false);
  assert.equal(routedCopies, 2, "each panel broadcast is forwarded once, and its unrouted copy is ignored");
  assert.equal(createdDocuments, 0, "a panel state check does not create an idle Offscreen document");
});

test("concurrent starts create one native/audio owner and reject the second request", async () => {
  const h = harness();
  let first;
  try {
    first = h.command("start-tab", { streamId: "stream-one", tabId: 4 });
    const second = await h.command("start-tab", { streamId: "stream-two", tabId: 5 });
    assert.equal(second.ok, false);
    assert.equal((await first).ok, true);
    assert.equal(h.nativeWrites.filter(item => item.type === "start").length, 1);
  } finally {
    if (first) await first.then(result => result.ok && h.command("stop-save")).catch(() => {});
  }
});

test("Offscreen owns a tab session across panel detach and supports reattach, pause, and confirmed save", async () => {
  const h = harness();
  const started = await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab", recordTitle: "Week 1" });
  assert.equal(started.ok, true);
  assert.equal(started.sessionId, "session-1");
  assert.deepEqual(h.nativeWrites.filter(item => item.type === "start").map(item => item.title), ["Week 1"]);
  assert.ok(h.leaseWrites.some(item => item.type === "capture-state" && item.state === "running" && item.tabId === 4));

  // Closing the panel sends no teardown to the Offscreen owner; a reopened panel reads the same state.
  const attached = await h.command("get-state");
  assert.equal(attached.running, true);
  assert.equal(attached.sessionId, "session-1");
  assert.equal(h.tracks(), 0);

  assert.equal((await h.command("pause", { paused: true })).paused, true);
  assert.equal((await h.command("pause", { paused: false })).paused, false);
  const saved = await h.command("stop-save");
  assert.equal(saved.ok, true);
  assert.equal(saved.snapshot.total, 2);
  assert.equal(h.tracks(), 1);
  assert.ok(h.leaseWrites.some(item => item.type === "capture-state" && item.state === "saved"));
});

test("Offscreen refuses a duplicate native session before opening tab audio", async () => {
  const h = harness({ activeSession: { source_kind: "application", snapshot: { running: true } } });
  const result = await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  assert.equal(result.ok, false);
  assert.match(result.error, /已有声音来源正在翻译/);
  assert.equal(h.nativeWrites.some(item => item.type === "start"), false);
  assert.equal(h.tracks(), 0);
});

test("Offscreen preserves unknown and nested browser-session states as busy", async () => {
  for (const activeSession of [
    { state: "unknown", unknown: true, busy: true },
    { state: "busy", busy: true, source_kind: "browser-tab", snapshot: { running: true } }
  ]) {
    const h = harness({ activeSession });
    const result = await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4 });
    assert.equal(result.ok, false);
    assert.equal(h.nativeWrites.some(item => item.type === "start"), false);
    assert.equal(h.tracks(), 0);
  }
});

test("Offscreen bounds unacknowledged audio and saves once when the queue reaches its limit", async () => {
  const h = harness({ holdAck: true });
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  const processor = h.getWorklet();
  const buffer = new Int16Array(128); buffer[0] = 4096;
  for (let index = 0; index < 25; index += 1) processor.port.onmessage({ data: { type: "audio", buffer: buffer.buffer } });
  await new Promise(resolve => setTimeout(resolve, 10));
  assert.equal(h.nativeWrites.filter(item => item.type === "audio").length, 24);
  assert.equal(h.nativeWrites.filter(item => item.type === "stop_save").length, 1);
  assert.equal(h.nativeWrites.find(item => item.type === "stop_save").reason_code, "audio-backlog");
  assert.equal(h.tracks(), 1);
});

test("late worklet blocks cannot submit audio after a confirmed stop", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  const processor = h.getWorklet();
  await h.command("stop-save");
  const submitted = h.nativeWrites.filter(item => item.type === "audio").length;
  processor.port.onmessage({ data: { type: "audio", buffer: new Int16Array(128).buffer } });
  assert.equal(h.nativeWrites.filter(item => item.type === "audio").length, submitted);
});

test("save failure stays visible and does not publish a confirmed saved state", async () => {
  const h = harness({ stopFailure: true });
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  const result = await h.command("stop-save");
  assert.equal(result.ok, false);
  assert.match(result.error, /Synthetic save failure/);
  assert.equal(h.tracks(), 1);
  assert.equal((await h.command("get-state")).state, "save_failed");
  assert.equal((await h.command("get-state")).running, false, "released audio is not reported as running after save failure");
  assert.equal(h.publications.some(item => item.event === "saved"), false);
  assert.equal(h.leaseWrites.some(item => item.type === "capture-state" && item.state === "saved"), false);
});

test("Native Messaging loss releases tab audio and the capture lease", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  h.getNative().onDisconnect.fire();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(h.tracks(), 1);
  assert.equal(h.getOwner().disconnected, true);
  assert.ok(h.publications.some(item => item.event === "disconnected"));
  assert.equal((await h.command("get-state")).running, false);
});

test("Offscreen exposes the same live session to desktop pause and stop/save controls", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab", desktopBindingId: "a".repeat(32), desktopRequestId: "b".repeat(32) });
  const types = h.nativeWrites.map(item => item.type);
  assert.ok(types.indexOf("claim_pending") > types.indexOf("dependencies"));
  assert.ok(types.indexOf("start") > types.indexOf("claim_pending"));
  const owner = h.getOwner();
  owner.onMessage.fire({ type: "desktop-control", operation: "set_paused", paused: true, requestId: "pause-1", sessionId: "session-1" });
  await new Promise(resolve => setImmediate(resolve));
  const pausedReply = h.leaseWrites.find(item => item.type === "desktop-control-result" && item.requestId === "pause-1");
  assert.equal(pausedReply.result.paused, true);
  owner.onMessage.fire({ type: "desktop-control", operation: "stop_save", requestId: "stop-1", sessionId: "session-1" });
  await new Promise(resolve => setTimeout(resolve, 10));
  const stopReply = h.leaseWrites.find(item => item.type === "desktop-control-result" && item.requestId === "stop-1");
  assert.equal(stopReply.result.ok, true);
  assert.equal(stopReply.result.state, "saved");
  assert.equal(h.tracks(), 1);
});

test("ending the captured tab track requests one final save", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  h.getTrack().onended();
  await new Promise(resolve => setTimeout(resolve, 10));
  assert.equal(h.nativeWrites.filter(item => item.type === "stop_save").length, 1);
  assert.equal(h.nativeWrites.find(item => item.type === "stop_save").reason_code, "track-ended");
  assert.equal(h.tracks(), 1);
});

test("desktop idle stop retains its reason and saves the matching browser session", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  h.getOwner().onMessage.fire({ type: "desktop-control", operation: "stop_save", reasonCode: "idle-timeout", requestId: "idle-1", sessionId: "session-1" });
  await new Promise(resolve => setTimeout(resolve, 10));
  const sent = h.nativeWrites.find(item => item.type === "stop_save");
  assert.equal(sent.reason_code, "idle-timeout");
  assert.equal(sent.session_id, "session-1");
  assert.equal(h.leaseWrites.find(item => item.requestId === "idle-1")?.result?.state, "saved");
});

test("a locally saved automatic stop remains visible in the browser control", async () => {
  const h = harness();
  await h.command("start-tab", { streamId: "synthetic-stream", tabId: 4, title: "Synthetic tab" });
  h.getNative().onMessage.fire({ type: "snapshot", data: { session_id: "session-1", running: false,
    terminalReason: { source: "automatic-stop", safeDescription: "长时间没有新字幕，翻译已自动停止。" } } });
  await new Promise(resolve => setTimeout(resolve, 10));
  const saved = h.publications.find(item => item.event === "saved");
  assert.equal(saved?.reason, "长时间没有新字幕，翻译已自动停止。");
  assert.equal(h.tracks(), 1);
});

test("the packaged extension declares Offscreen support and includes its owner files", () => {
  const manifest = JSON.parse(fs.readFileSync("extension-captions/manifest.json", "utf8"));
  assert.ok(manifest.permissions.includes("offscreen"));
  assert.ok(Number(manifest.minimum_chrome_version) >= 116);
  const build = fs.readFileSync("packaging/build-caption-portable.ps1", "utf8");
  assert.match(build, /Get-ChildItem -LiteralPath \(Join-Path \$root 'extension-captions'\)/);
  assert.match(build, /Copy-Item -LiteralPath \$_\.FullName -Destination \$extensionOutput -Recurse/);
  assert.ok(fs.existsSync("extension-captions/offscreen.html"));
  assert.ok(fs.existsSync("extension-captions/offscreen.js"));
});
