const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const test = require("node:test");
const path = require("node:path");

function fixture() {
  class Element {
    constructor() { this.children = []; this.dataset = {}; this.textContent = ""; }
    append(...children) {
      for (const child of children) { child.parent = this; this.children.push(child); }
    }
    remove() { this.parent.children = this.parent.children.filter(item => item !== this); }
    querySelector(selector) { return this.children.find(item => item.className === selector.slice(1)); }
  }
  const source = fs.readFileSync(path.join(__dirname, "../extension/sidepanel.js"), "utf8");
  const renderSource = source.slice(source.indexOf("function renderEvents("), source.indexOf("function encodeBase64("));
  const context = vm.createContext({
    document: { createElement: () => new Element() },
    finalLines: [], finalElement: new Element(), partialElement: new Element(),
    pendingTranslations: new Map(), translationStatus: new Element(),
  });
  vm.runInContext(renderSource, context);
  return context;
}

test("late and out-of-order Chinese attaches to the matching English segment", () => {
  const ctx = fixture();
  ctx.renderTranslation({ segment_id: 2, text: "第二句中文" });
  ctx.renderEvents([
    { kind: "final", text: "First sentence", segment_id: 1 },
    { kind: "final", text: "Second sentence", segment_id: 2 },
  ]);
  ctx.renderTranslation({ segment_id: 1, text: "第一句中文" });
  assert.equal(ctx.finalLines[0].querySelector(".translated").textContent, "第一句中文");
  assert.equal(ctx.finalLines[1].querySelector(".translated").textContent, "第二句中文");
  assert.equal(ctx.pendingTranslations.size, 0);
});

test("translation errors preserve English and rendered text is not interpreted as HTML", () => {
  const ctx = fixture();
  ctx.renderEvents([{ kind: "final", text: "<img src=x>", segment_id: 1 }]);
  ctx.renderTranslation({ segment_id: 1, text: "", error: "model missing" });
  assert.equal(ctx.finalLines[0].querySelector(".original").textContent, "<img src=x>");
  assert.equal(ctx.finalLines[0].querySelector(".translated").textContent, "");
  assert.match(ctx.translationStatus.textContent, /model missing/);
});

test("Stop releases capture before waiting for translation finalization", async () => {
  const source = fs.readFileSync(path.join(__dirname, "../extension/sidepanel.js"), "utf8");
  const lifecycleSource = source.slice(source.indexOf("function releaseAudio("), source.indexOf("async function startCapture("));
  let released = false;
  const context = vm.createContext({
    tabStream: { getTracks: () => [{ stop() { released = true; } }] },
    audioContext: { state: "running", async close() {} }, sessionToken: "native",
    sourceNode: null, workletNode: null, muteNode: null, durationTimer: null,
    acceptingChunks: true, stopping: null, pendingChunks: 0,
    nativePort: { postMessage() {}, disconnect() {} },
    startButton: {}, stopButton: {},
    async waitForPendingChunks() { assert.equal(released, true); },
    async waitForNativeMessage() { return { translation_pending: false }; },
    setStatus() {}, updateLayoutControls() {},
  });
  vm.runInContext(lifecycleSource, context);
  await context.stopCapture();
  assert.equal(released, true);
  assert.equal(context.audioContext, null);
  assert.equal(context.acceptingChunks, false);
});
