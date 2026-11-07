"use strict";

const DEFAULT_LAYOUT = "sidepanel";
const WINDOW_LAYOUT = "window";
const LAYOUT_KEY = "preferredLayout";
const WINDOW_MAP_KEY = "floatingWindowsByTab";
let preferredLayout = DEFAULT_LAYOUT;

function useExplicitToolbarHandler() {
  // Earlier builds enabled automatic action-click panel opening. That setting
  // can persist across a code reload, which prevents action.onClicked from
  // receiving the gesture needed to attach the target tab ID.
  return chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: false });
}

function panelUrl(tabId, layout = DEFAULT_LAYOUT) {
  const query = new URLSearchParams({ tabId: String(tabId), view: layout });
  return `sidepanel.html?${query}`;
}

async function getFloatingWindows() {
  const result = await chrome.storage.session.get(WINDOW_MAP_KEY);
  return result[WINDOW_MAP_KEY] || {};
}

async function openFloatingWindow(tabId) {
  const key = String(tabId);
  const floatingWindows = await getFloatingWindows();
  const existingId = floatingWindows[key];
  if (Number.isInteger(existingId)) {
    try {
      await chrome.windows.update(existingId, { focused: true });
      return existingId;
    } catch {
      delete floatingWindows[key];
    }
  }

  const created = await chrome.windows.create({
    url: chrome.runtime.getURL(panelUrl(tabId, WINDOW_LAYOUT)),
    type: "popup",
    width: 400,
    height: 680,
    focused: true,
  });
  if (!Number.isInteger(created?.id)) {
    throw new Error("Edge 没有返回独立窗口编号。");
  }
  floatingWindows[key] = created.id;
  await Promise.all([
    chrome.storage.session.set({ [WINDOW_MAP_KEY]: floatingWindows }),
    chrome.storage.local.set({ [LAYOUT_KEY]: WINDOW_LAYOUT }),
  ]);
  return created.id;
}

function openSidePanel(tabId) {
  const optionsUpdated = chrome.sidePanel.setOptions({
    tabId,
    path: panelUrl(tabId),
  });
  // Keep open() in the toolbar gesture call stack. Awaiting setOptions first
  // can lose the user gesture required by the Side Panel API.
  const panelOpened = chrome.sidePanel.open({ tabId });
  return Promise.all([optionsUpdated, panelOpened]);
}

chrome.runtime.onInstalled.addListener(() => {
  useExplicitToolbarHandler().catch((error) => {
    console.error("Unable to update StudySub toolbar behavior:", error);
  });
});

useExplicitToolbarHandler().catch((error) => {
  console.error("Unable to update StudySub toolbar behavior:", error);
});

chrome.storage.local.get({ [LAYOUT_KEY]: DEFAULT_LAYOUT }).then((settings) => {
  preferredLayout = settings[LAYOUT_KEY] === WINDOW_LAYOUT ? WINDOW_LAYOUT : DEFAULT_LAYOUT;
});

chrome.storage.onChanged.addListener((changes, areaName) => {
  if (areaName !== "local" || !changes[LAYOUT_KEY]) return;
  preferredLayout = changes[LAYOUT_KEY].newValue === WINDOW_LAYOUT ? WINDOW_LAYOUT : DEFAULT_LAYOUT;
});

chrome.windows.onRemoved.addListener((closedWindowId) => {
  void getFloatingWindows().then(async (floatingWindows) => {
    const remaining = Object.fromEntries(
      Object.entries(floatingWindows).filter(([, windowId]) => windowId !== closedWindowId),
    );
    await chrome.storage.session.set({ [WINDOW_MAP_KEY]: remaining });
  }).catch((error) => {
    console.error("Unable to update StudySub window state:", error);
  });
});

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (message?.type !== "studysub:open-floating-window" || !Number.isInteger(message.tabId)) {
    return false;
  }
  void openFloatingWindow(message.tabId).then(
    (windowId) => sendResponse({ ok: true, windowId }),
    (error) => sendResponse({ ok: false, error: error.message || String(error) }),
  );
  return true;
});

chrome.action.onClicked.addListener((tab) => {
  if (tab.id == null) return;
  if (preferredLayout === WINDOW_LAYOUT) {
    void openFloatingWindow(tab.id).catch((error) => {
      console.error("Unable to open StudySub's floating window:", error);
    });
    return;
  }
  try {
    void openSidePanel(tab.id).catch((error) => {
      console.error("Unable to open StudySub for the selected tab:", error);
    });
  } catch (error) {
    console.error("Unable to open StudySub for the selected tab:", error);
  }
});
