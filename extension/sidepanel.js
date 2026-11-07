"use strict";

const NATIVE_HOST = "com.studysub.asr";
const MAX_PENDING_CHUNKS = 4;
const startButton = document.querySelector("#start");
const stopButton = document.querySelector("#stop");
const statusElement = document.querySelector("#status");
const statusDot = document.querySelector("#status-dot");
const partialElement = document.querySelector("#partial");
const finalElement = document.querySelector("#final");
const durationElement = document.querySelector("#duration");
const sidePanelLayoutButton = document.querySelector("#layout-sidepanel");
const windowLayoutButton = document.querySelector("#layout-window");
const layoutHint = document.querySelector("#layout-hint");
const translationToggle = document.querySelector("#translate");
const translationStatus = document.querySelector("#translation-status");
const pendingTranslations = new Map();
const invokedTabIdValue = new URLSearchParams(window.location.search).get("tabId");
const invokedTabId = invokedTabIdValue === null ? null : Number(invokedTabIdValue);
const currentLayout = new URLSearchParams(window.location.search).get("view") === "window" ? "window" : "sidepanel";

let tabStream = null;
let audioContext = null;
let sourceNode = null;
let workletNode = null;
let muteNode = null;
let sessionToken = null;
let pendingChunks = 0;
let acceptingChunks = false;
let stopping = null;
let flushResolver = null;
let finalLines = [];
let startedAt = 0;
let durationTimer = null;
let nativePort = null;
let nativeMessageWaiters = [];
let nextRequestId = 1;
let layoutSwitchPending = false;
let layoutTransferred = false;

function isCaptureBusy() {
  return layoutSwitchPending || layoutTransferred || startButton.disabled || !stopButton.disabled ||
    Boolean(tabStream || audioContext || sessionToken || stopping);
}

function updateLayoutControls() {
  const busy = isCaptureBusy();
  translationToggle.disabled = busy;
  for (const button of [sidePanelLayoutButton, windowLayoutButton]) button.disabled = busy;
  if (layoutTransferred) {
    layoutHint.textContent = "小窗已打开；请关闭此侧栏，并在小窗中开始识别。";
  } else {
    layoutHint.textContent = busy
      ? "请先停止识别，再切换显示方式。"
      : "可在识别停止后切换；工具栏会记住你的选择。";
  }
}

function selectLayout(layout) {
  const sidePanelSelected = layout === "sidepanel";
  sidePanelLayoutButton.setAttribute("aria-pressed", String(sidePanelSelected));
  windowLayoutButton.setAttribute("aria-pressed", String(!sidePanelSelected));
  document.body.dataset.layout = layout;
}

async function switchLayout(layout) {
  if (layout === currentLayout || isCaptureBusy()) return;
  layoutSwitchPending = true;
  updateLayoutControls();
  try {
    if (layout === "window") {
      if (!Number.isInteger(invokedTabId) || invokedTabId < 0) {
        throw new Error("当前界面没有绑定目标网页，请回到目标网页点击 StudySub 图标后再切换。");
      }
      const response = await chrome.runtime.sendMessage({
        type: "studysub:open-floating-window",
        tabId: invokedTabId,
      });
      if (!response?.ok) throw new Error(response?.error || "无法打开 StudySub 独立小窗。");
      await chrome.storage.local.set({ preferredLayout: "window" });
      selectLayout("window");
      if (typeof chrome.sidePanel.close === "function") {
        try {
          await chrome.sidePanel.close({ tabId: invokedTabId });
        } catch {
          layoutHint.textContent = "小窗已打开；请关闭仍显示的侧栏，再在小窗中开始识别。";
          layoutTransferred = true;
          startButton.disabled = true;
        }
      } else {
        layoutHint.textContent = "小窗已打开；请关闭仍显示的侧栏，再在小窗中开始识别。";
        layoutTransferred = true;
        startButton.disabled = true;
      }
    } else {
      if (!Number.isInteger(invokedTabId) || invokedTabId < 0) {
        throw new Error("当前界面没有绑定目标网页，无法打开对应侧栏。");
      }
      const currentWindowPromise = chrome.windows.getCurrent();
      const preferenceSaved = chrome.storage.local.set({ preferredLayout: "sidepanel" });
      const optionsUpdated = chrome.sidePanel.setOptions({
        tabId: invokedTabId,
        path: `sidepanel.html?tabId=${invokedTabId}&view=sidepanel`,
      });
      // Call open synchronously from the extension-page button gesture.
      const panelOpened = chrome.sidePanel.open({ tabId: invokedTabId });
      await Promise.all([preferenceSaved, optionsUpdated, panelOpened]);
      const currentWindow = await currentWindowPromise;
      if (currentLayout === "window" && Number.isInteger(currentWindow?.id)) {
        await chrome.windows.remove(currentWindow.id);
      }
    }
  } catch (error) {
    setStatus(`切换显示方式失败：${error.message || error}`, "error");
  } finally {
    layoutSwitchPending = false;
    updateLayoutControls();
  }
}

selectLayout(currentLayout);
updateLayoutControls();
void chrome.storage.local.set({ preferredLayout: currentLayout }).catch((error) => {
  console.error("Unable to save StudySub's preferred layout:", error);
});
sidePanelLayoutButton.addEventListener("click", () => void switchLayout("sidepanel"));
windowLayoutButton.addEventListener("click", () => void switchLayout("window"));

function setStatus(message, state = "ready") {
  statusElement.textContent = message;
  document.body.dataset.captureState = state;
  statusDot.classList.toggle("active", state === "active");
  statusDot.classList.toggle("error", state === "error");
}

function captureErrorMessage(error) {
  const message = error instanceof Error ? error.message : String(error);
  if (/has not been invoked for the current page|Chrome pages cannot be captured/i.test(message)) {
    return "当前页还没有获得临时授权。请先切回目标网页，点击工具栏中的 StudySub 图标打开此面板，再点开始。浏览器内部页面无法捕获。";
  }
  return message;
}

async function captureCurrentTab() {
  if (!Number.isInteger(invokedTabId) || invokedTabId < 0) {
    throw new Error("StudySub 界面还没有绑定目标标签页。请回到目标网页点击工具栏图标打开 StudySub。");
  }
  const targetTab = await chrome.tabs.get(invokedTabId);
  const [activeTab] = await chrome.tabs.query({ active: true, windowId: targetTab.windowId });
  if (activeTab?.id !== invokedTabId) {
    throw new Error("识别目标已切换。请在要识别的网页点击工具栏中的 StudySub 图标，再开始。");
  }
  const streamId = await chrome.tabCapture.getMediaStreamId({ targetTabId: invokedTabId });
  const stream = await navigator.mediaDevices.getUserMedia({
    audio: {
      mandatory: {
        chromeMediaSource: "tab",
        chromeMediaSourceId: streamId,
      },
    },
    video: false,
  });
  if (!stream?.getAudioTracks().length) {
    for (const track of stream?.getTracks() || []) track.stop();
    throw new Error("当前标签页没有可用的音轨。");
  }
  return stream;
}

function renderEvents(events) {
  for (const event of events || []) {
    if (event.kind === "partial") {
      partialElement.textContent = event.text;
    } else if (event.kind === "final") {
      const line = document.createElement("p");
      line.className = "caption";
      line.dataset.segmentId = String(event.segment_id ?? "");
      const original = document.createElement("span");
      original.className = "original";
      original.textContent = event.text;
      const translated = document.createElement("span");
      translated.className = "translated";
      line.append(original, translated);
      finalElement.append(line);
      finalLines.push(line);
      partialElement.textContent = "";
      while (finalLines.length > 60) finalLines.shift().remove();
      if (pendingTranslations.has(event.segment_id)) {
        renderTranslation(pendingTranslations.get(event.segment_id));
      }
    }
  }
}

function renderTranslation(message) {
  const line = finalLines.find((item) => item.dataset.segmentId === String(message.segment_id));
  if (!line) {
    pendingTranslations.set(message.segment_id, message);
    while (pendingTranslations.size > 64) pendingTranslations.delete(pendingTranslations.keys().next().value);
    return;
  }
  pendingTranslations.delete(message.segment_id);
  if (message.error) {
    translationStatus.textContent = `中文翻译失败：${message.error}`;
    return;
  }
  line.querySelector(".translated").textContent = message.text;
  translationStatus.textContent = "中文已更新 · 英文识别错误仍可能影响译文";
}

function encodeBase64(buffer) {
  const bytes = new Uint8Array(buffer);
  let binary = "";
  for (let offset = 0; offset < bytes.length; offset += 0x4000) {
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x4000));
  }
  return btoa(binary);
}

function waitForNativeMessage(type, timeoutMs = 15000) {
  return new Promise((resolve, reject) => {
    const waiter = { type, resolve, reject };
    const timeout = window.setTimeout(() => {
      nativeMessageWaiters = nativeMessageWaiters.filter((item) => item !== waiter);
      reject(new Error("本地识别程序响应超时，请确认 StudySub 已正确安装。"));
    }, timeoutMs);
    waiter.resolve = (message) => {
      window.clearTimeout(timeout);
      resolve(message);
    };
    waiter.reject = (error) => {
      window.clearTimeout(timeout);
      reject(error);
    };
    nativeMessageWaiters.push(waiter);
  });
}

function rejectNativeWaiters(error) {
  for (const waiter of nativeMessageWaiters) waiter.reject(error);
  nativeMessageWaiters = [];
}

function connectNativeHost() {
  nativePort = chrome.runtime.connectNative(NATIVE_HOST);
  nativePort.onMessage.addListener((message) => {
    if (message.type === "translation") {
      renderTranslation(message);
      return;
    }
    if (message.type === "started" && translationToggle.checked && !message.translation_enabled) {
      translationStatus.textContent = "当前本地组件不支持中文翻译，请注册新版组件；英文识别仍可使用。";
    }
    if (message.type === "error") {
      const error = new Error(message.message || "本地识别程序发生错误。");
      pendingChunks = 0;
      rejectNativeWaiters(error);
      setStatus(error.message, "error");
      void stopCapture(error.message, true);
      return;
    }
    if (message.type === "events") {
      renderEvents(message.events);
      pendingChunks = Math.max(0, pendingChunks - 1);
    } else if (message.type === "stopped") {
      renderEvents(message.events);
    }
    const index = nativeMessageWaiters.findIndex((waiter) => waiter.type === message.type);
    if (index >= 0) nativeMessageWaiters.splice(index, 1)[0].resolve(message);
  });
  nativePort.onDisconnect.addListener(() => {
    const nativeError = chrome.runtime.lastError?.message || "";
    let message = "与 StudySub 本地识别程序的连接已断开。";
    if (/specified native messaging host not found|native messaging host (?:is )?not registered/i.test(nativeError)) {
      message = "Edge 没有找到 StudySub 本地组件的注册清单。请重新运行本地组件注册程序。";
    } else if (/access to the specified native messaging host is forbidden|not allowed|allowed_origins/i.test(nativeError)) {
      message = "Edge 找到了本地组件，但当前扩展 ID 未获授权。请核对扩展 ID 并重新注册本地组件。";
    } else if (/failed to start|could not start/i.test(nativeError)) {
      message = `StudySub 本地组件无法启动：${nativeError}`;
    } else if (/native host has exited/i.test(nativeError)) {
      message = "StudySub 本地组件启动后退出。请查看连接错误详情并确认宿主与扩展版本匹配。";
    } else if (nativeError) {
      message = `StudySub 本地组件连接失败：${nativeError}`;
    }
    nativePort = null;
    pendingChunks = 0;
    rejectNativeWaiters(new Error(message));
    if (tabStream || sessionToken) void stopCapture(message, true);
  });
}

async function startNativeSession(sampleRate) {
  connectNativeHost();
  const started = waitForNativeMessage("started");
  nativePort.postMessage({ type: "start", sample_rate: sampleRate, translate: translationToggle.checked });
  await started;
}

async function waitForPendingChunks() {
  const deadline = Date.now() + 15000;
  while (pendingChunks > 0 && Date.now() < deadline) {
    await new Promise((resolve) => window.setTimeout(resolve, 25));
  }
  if (pendingChunks > 0) throw new Error("本地识别处理超时，已停止发送音频。");
}

function enqueueChunk(buffer) {
  if (!acceptingChunks || !nativePort) return;
  if (pendingChunks >= MAX_PENDING_CHUNKS) {
    void stopCapture("音频处理跟不上输入，已停止以保持响应。", true);
    return;
  }
  const requestId = nextRequestId++;
  pendingChunks += 1;
  try {
    nativePort.postMessage({
      type: "audio",
      request_id: requestId,
      sample_rate: audioContext.sampleRate,
      pcm16_base64: encodeBase64(buffer),
    });
  } catch (error) {
    pendingChunks = Math.max(0, pendingChunks - 1);
    void stopCapture(error.message, true);
  }
}

function releaseAudio() {
  acceptingChunks = false;
  if (tabStream) {
    for (const track of tabStream.getTracks()) {
      track.onended = null;
      track.stop();
    }
    tabStream = null;
  }
  sourceNode?.disconnect();
  workletNode?.disconnect();
  muteNode?.disconnect();
  sourceNode = null;
  workletNode = null;
  muteNode = null;
  if (durationTimer !== null) {
    window.clearInterval(durationTimer);
    durationTimer = null;
  }
}

async function stopCapture(message = "识别已停止", isError = false) {
  if (stopping) return stopping;
  if (!tabStream && !audioContext && !sessionToken) {
    setStatus(message, isError ? "error" : "ready");
    startButton.disabled = false;
    startButton.textContent = isError ? "重试识别" : "开始识别";
    stopButton.disabled = true;
    return;
  }
  stopButton.disabled = true;
  stopButton.textContent = "正在停止…";
  updateLayoutControls();
  stopping = (async () => {
    try {
      if (workletNode && audioContext?.state === "running") {
        await new Promise((resolve) => {
          const timeout = window.setTimeout(() => {
            flushResolver = null;
            resolve();
          }, 1000);
          flushResolver = () => {
            window.clearTimeout(timeout);
            flushResolver = null;
            resolve();
          };
          workletNode.port.postMessage({ type: "flush" });
        });
      }
      acceptingChunks = false;
      releaseAudio();
      setStatus("已停止采音，正在完成识别与中文翻译…");
      await waitForPendingChunks();
      if (nativePort) {
        const stopped = waitForNativeMessage("stopped");
        nativePort.postMessage({ type: "stop" });
        const stoppedMessage = await stopped;
        if (stoppedMessage.translation_pending) translationStatus.textContent = "收尾翻译超时，部分句段仅保留英文。";
        nativePort.disconnect();
        nativePort = null;
      }
      setStatus(message, isError ? "error" : "ready");
    } catch (error) {
      setStatus(`${message} (${error.message})`, "error");
    } finally {
      releaseAudio();
      if (nativePort) nativePort.disconnect();
      nativePort = null;
      pendingChunks = 0;
      const context = audioContext;
      audioContext = null;
      if (context) await context.close().catch(() => {});
      sessionToken = null;
      stopping = null;
      startButton.disabled = false;
      startButton.textContent = "开始识别";
      stopButton.disabled = true;
      stopButton.textContent = "停止";
      updateLayoutControls();
    }
  })();
  return stopping;
}

async function startCapture() {
  startButton.disabled = true;
  startButton.textContent = "正在启动…";
  stopButton.disabled = true;
  updateLayoutControls();
  setStatus("正在连接本地识别服务…");
  finalLines = [];
  pendingTranslations.clear();
  translationStatus.textContent = translationToggle.checked
    ? "中文在英文句段结束后生成；专业词可能需要校订。"
    : "中文翻译已关闭，本次只显示英文。";
  finalElement.replaceChildren();
  partialElement.textContent = "等待英语语音…";
  try {
    tabStream = await captureCurrentTab();
    audioContext = new AudioContext({ latencyHint: "interactive" });
    await audioContext.audioWorklet.addModule("pcm-worklet.js");
    await audioContext.resume();

    await startNativeSession(audioContext.sampleRate);
    sessionToken = "native";

    sourceNode = audioContext.createMediaStreamSource(tabStream);
    workletNode = new AudioWorkletNode(audioContext, "pcm16-chunker", {
      numberOfInputs: 1,
      numberOfOutputs: 1,
      outputChannelCount: [1],
    });
    muteNode = audioContext.createGain();
    muteNode.gain.value = 0;
    workletNode.port.onmessage = (event) => {
      if (event.data?.type === "audio") enqueueChunk(event.data.buffer);
      else if (event.data?.type === "flushed") flushResolver?.();
    };
    sourceNode.connect(audioContext.destination);
    sourceNode.connect(workletNode);
    workletNode.connect(muteNode);
    muteNode.connect(audioContext.destination);

    for (const track of tabStream.getAudioTracks()) {
      track.onended = () => void stopCapture("标签页音轨已结束");
    }
    acceptingChunks = true;
    startedAt = Date.now();
    durationTimer = window.setInterval(() => {
      const seconds = Math.floor((Date.now() - startedAt) / 1000);
      durationElement.textContent = `${String(Math.floor(seconds / 60)).padStart(2, "0")}:${String(seconds % 60).padStart(2, "0")}`;
    }, 1000);
    setStatus("正在识别 · 音频仅在本机处理", "active");
    startButton.textContent = "正在识别";
    stopButton.disabled = false;
    updateLayoutControls();
  } catch (error) {
    await stopCapture(captureErrorMessage(error), true);
    if (!stopping) {
      startButton.disabled = false;
      startButton.textContent = "重试识别";
      updateLayoutControls();
    }
  }
}

startButton.addEventListener("click", () => void startCapture());
stopButton.addEventListener("click", () => void stopCapture());

window.addEventListener("pagehide", () => {
  acceptingChunks = false;
  for (const track of tabStream?.getTracks() || []) track.stop();
  if (nativePort) nativePort.disconnect();
});
