const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const vm = require("node:vm");

function makeEvent() {
  let listener = null;
  return {
    addListener(callback) { listener = callback; },
    emit(...args) { return listener?.(...args); },
  };
}

function makeChrome() {
  const calls = { action: [], panel: [], windows: [] };
  const state = { local: {}, session: {} };
  let nextWindowId = 200;
  const chrome = {
    action: { onClicked: makeEvent() },
    runtime: {
      onInstalled: makeEvent(),
      onMessage: makeEvent(),
      getURL: (url) => `chrome-extension://test-id/${url}`,
    },
    sidePanel: {
      setPanelBehavior: async (options) => { calls.panel.push(["behavior", options]); },
      setOptions: async (options) => { calls.panel.push(["options", options]); },
      open: async (options) => { calls.panel.push(["open", options]); },
    },
    storage: {
      local: {
        async get(defaults) { return { ...defaults, ...state.local }; },
        async set(values) {
          const changes = {};
          for (const [key, newValue] of Object.entries(values)) {
            changes[key] = { oldValue: state.local[key], newValue };
            state.local[key] = newValue;
          }
          chrome.storage.onChanged.emit(changes, "local");
        },
      },
      session: {
        async get(key) { return { [key]: state.session[key] }; },
        async set(values) { Object.assign(state.session, values); },
      },
      onChanged: makeEvent(),
    },
    windows: {
      onRemoved: makeEvent(),
      async create(options) {
        calls.windows.push(["create", options]);
        return { id: nextWindowId++ };
      },
      async update(id, options) {
        calls.windows.push(["update", id, options]);
        return { id };
      },
    },
  };
  return { chrome, calls, state };
}

async function loadWorker(initialLocal = {}) {
  const { chrome, calls, state } = makeChrome();
  Object.assign(state.local, initialLocal);
  const source = fs.readFileSync(path.join(__dirname, "../extension/service-worker.js"), "utf8");
  vm.runInNewContext(source, { chrome, URLSearchParams, console }, { filename: "service-worker.js" });
  await new Promise((resolve) => setImmediate(resolve));
  return { chrome, calls, state };
}

test("toolbar action binds the side panel to its invoked tab by default", async () => {
  const { chrome, calls } = await loadWorker();
  chrome.action.onClicked.emit({ id: 41 });
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual(JSON.parse(JSON.stringify(calls.panel.find(([kind]) => kind === "options")[1])), {
    tabId: 41,
    path: "sidepanel.html?tabId=41&view=sidepanel",
  });
  assert.deepEqual(JSON.parse(JSON.stringify(calls.panel.find(([kind]) => kind === "open")[1])), { tabId: 41 });
  assert.equal(calls.windows.length, 0);
});

test("toolbar action restores the saved compact-window preference", async () => {
  const { chrome, calls } = await loadWorker({ preferredLayout: "window" });
  chrome.action.onClicked.emit({ id: 43 });
  await new Promise((resolve) => setImmediate(resolve));

  assert.equal(calls.windows.filter(([kind]) => kind === "create").length, 1);
  assert.match(calls.windows.find(([kind]) => kind === "create")[1].url, /tabId=43&view=window$/);
  assert.equal(calls.panel.some(([kind]) => kind === "open"), false);
});

test("floating window opens once per tab and is focused on repeated toolbar clicks", async () => {
  const { chrome, calls, state } = await loadWorker();
  let response;
  const staysOpen = chrome.runtime.onMessage.emit(
    { type: "studysub:open-floating-window", tabId: 41 },
    {},
    (value) => { response = value; },
  );
  assert.equal(staysOpen, true);
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(JSON.parse(JSON.stringify(response)), { ok: true, windowId: 200 });
  assert.equal(state.local.preferredLayout, "window");

  chrome.action.onClicked.emit({ id: 41 });
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(calls.windows.filter(([kind]) => kind === "create").length, 1);
  assert.deepEqual(JSON.parse(JSON.stringify(calls.windows.find(([kind]) => kind === "update").slice(1))), [200, { focused: true }]);
  assert.match(calls.windows.find(([kind]) => kind === "create")[1].url, /sidepanel\.html\?tabId=41&view=window$/);
});

test("closing a floating window clears its session mapping", async () => {
  const { chrome, state } = await loadWorker();
  let response;
  chrome.runtime.onMessage.emit(
    { type: "studysub:open-floating-window", tabId: 52 },
    {},
    (value) => { response = value; },
  );
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(response.windowId, 200);

  chrome.windows.onRemoved.emit(200);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(JSON.stringify(state.session.floatingWindowsByTab), "{}");
});
