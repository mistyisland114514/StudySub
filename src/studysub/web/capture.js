"use strict";

const startButton = document.querySelector("#start");
const stopButton = document.querySelector("#stop");
const statusElement = document.querySelector("#status");
const durationElement = document.querySelector("#duration");
const framesElement = document.querySelector("#frames");
const rmsElement = document.querySelector("#rms");
const peakElement = document.querySelector("#peak");
const pendingElement = document.querySelector("#pending");
const partialElement = document.querySelector("#partial");
const finalElement = document.querySelector("#final");

const MAX_CAPTURE_SECONDS = 3 * 60 * 60;
const MAX_PENDING_CHUNKS = 4;

let limitTimer = null;
let stream = null;
let audioContext = null;
let sourceNode = null;
let workletNode = null;
let muteNode = null;
let sessionToken = null;
let sendQueue = Promise.resolve();
let pendingChunks = 0;
let acceptingChunks = false;
let stopping = null;
let flushResolver = null;
let stopReason = "Stopped";
let finalLines = [];

function setStatus(message, isError = false) {
  statusElement.textContent = message;
  statusElement.classList.toggle("error", isError);
}

async function readJson(response) {
  const payload = await response.json();
  if (!response.ok) {
    throw new Error(payload.error || `Local receiver returned HTTP ${response.status}.`);
  }
  return payload;
}

async function createSession(sampleRate) {
  const response = await fetch("/api/session", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ sample_rate: sampleRate }),
    cache: "no-store",
  });
  return readJson(response);
}

function updateStats(stats) {
  durationElement.textContent = `${Number(stats.duration_seconds).toFixed(2)} s`;
  framesElement.textContent = String(stats.frame_count);
  rmsElement.textContent = Number(stats.rms).toFixed(6);
  peakElement.textContent = Number(stats.peak).toFixed(6);
  for (const event of stats.events || []) {
    if (event.kind === "partial") {
      partialElement.textContent = event.text;
    } else if (event.kind === "final") {
      finalLines.push(event.text);
      finalLines = finalLines.slice(-8);
      finalElement.textContent = finalLines.join("\n");
      partialElement.textContent = "";
    }
  }
}

function enqueueChunk(buffer) {
  if (!acceptingChunks || !sessionToken) {
    return;
  }
  if (pendingChunks >= MAX_PENDING_CHUNKS) {
    acceptingChunks = false;
    stopReason = "Stopped: local receiver could not keep up.";
    setStatus(stopReason, true);
    window.setTimeout(() => void stopCapture(stopReason), 0);
    return;
  }

  pendingChunks += 1;
  pendingElement.textContent = String(pendingChunks);
  const token = sessionToken;
  sendQueue = sendQueue
    .then(async () => {
      const response = await fetch(`/api/audio/${encodeURIComponent(token)}`, {
        method: "POST",
        headers: { "Content-Type": "application/octet-stream" },
        body: buffer,
        cache: "no-store",
      });
      updateStats(await readJson(response));
    })
    .catch((error) => {
      acceptingChunks = false;
      stopReason = `Stopped: ${error.message}`;
      setStatus(stopReason, true);
      window.setTimeout(() => void stopCapture(stopReason), 0);
    })
    .finally(() => {
      pendingChunks -= 1;
      pendingElement.textContent = String(pendingChunks);
    });
}

function releaseCapture() {
  acceptingChunks = false;
  if (stream) {
    for (const track of stream.getTracks()) {
      track.onended = null;
      track.stop();
    }
    stream = null;
  }
  if (sourceNode) {
    sourceNode.disconnect();
    sourceNode = null;
  }
  if (workletNode) {
    workletNode.disconnect();
    workletNode.port.onmessage = null;
    workletNode = null;
  }
  if (muteNode) {
    muteNode.disconnect();
    muteNode = null;
  }
  if (limitTimer !== null) {
    window.clearTimeout(limitTimer);
    limitTimer = null;
  }
}

async function stopCapture(reason = "Stopped") {
  if (stopping) {
    return stopping;
  }
  if (!stream && !audioContext && !sessionToken) {
    setStatus(reason);
    return;
  }

  stopReason = reason;
  stopping = (async () => {
    try {
      if (workletNode && audioContext?.state === "running") {
        await new Promise((resolve) => {
          const timeout = window.setTimeout(() => {
            flushResolver = null;
            resolve();
          }, 1500);
          flushResolver = () => {
            window.clearTimeout(timeout);
            flushResolver = null;
            resolve();
          };
          workletNode.port.postMessage({ type: "flush" });
        });
      }
      acceptingChunks = false;
      await sendQueue;
      if (sessionToken) {
        const response = await fetch(`/api/finish/${encodeURIComponent(sessionToken)}`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: "{}",
          cache: "no-store",
        });
        updateStats(await readJson(response));
      }
      setStatus(stopReason);
    } catch (error) {
      setStatus(`Capture stopped, but local cleanup reported an error: ${error.message}`, true);
    } finally {
      releaseCapture();
      const context = audioContext;
      audioContext = null;
      if (context) {
        try {
          await context.close();
        } catch (error) {
          setStatus(`Capture stopped, but the audio context did not close cleanly: ${error.message}`, true);
        }
      }
      sessionToken = null;
      stopping = null;
      startButton.disabled = false;
      stopButton.disabled = true;
    }
  })();
  return stopping;
}

async function startCapture() {
  startButton.disabled = true;
  setStatus("Waiting for your tab selection and audio-share permission…");
  finalLines = [];
  finalElement.textContent = "";
  partialElement.textContent = "";
  try {
    if (!navigator.mediaDevices?.getDisplayMedia) {
      throw new Error("This browser does not provide display/tab capture.");
    }
    stream = await navigator.mediaDevices.getDisplayMedia({ audio: true, video: true });
    const videoTrack = stream.getVideoTracks()[0];
    if (!videoTrack || videoTrack.getSettings().displaySurface !== "browser") {
      throw new Error("Choose a browser tab in the share picker; window and screen capture are not accepted.");
    }
    if (stream.getAudioTracks().length === 0) {
      throw new Error("No tab-audio track was shared. Choose a browser tab and enable its audio option.");
    }

    audioContext = new AudioContext({ latencyHint: "interactive" });
    await audioContext.audioWorklet.addModule("/capture-worklet.js");
    await audioContext.resume();
    const session = await createSession(audioContext.sampleRate);
    sessionToken = session.token;

    sourceNode = audioContext.createMediaStreamSource(stream);
    workletNode = new AudioWorkletNode(audioContext, "pcm16-chunker", {
      numberOfInputs: 1,
      numberOfOutputs: 1,
      outputChannelCount: [1],
    });
    muteNode = audioContext.createGain();
    muteNode.gain.value = 0;
    workletNode.port.onmessage = (event) => {
      if (event.data?.type === "audio") {
        enqueueChunk(event.data.buffer);
      } else if (event.data?.type === "flushed") {
        flushResolver?.();
        flushResolver = null;
      }
    };
    sourceNode.connect(workletNode);
    workletNode.connect(muteNode);
    muteNode.connect(audioContext.destination);

    for (const track of stream.getAudioTracks()) {
      track.onended = () => void stopCapture("Shared tab capture ended.");
    }
    acceptingChunks = true;
    stopReason = "Stopped";
    limitTimer = window.setTimeout(
      () => void stopCapture("Stopped at the 3-hour capture limit."),
      MAX_CAPTURE_SECONDS * 1_000,
    );
    startButton.disabled = true;
    stopButton.disabled = false;
    setStatus(
      `Capturing tab audio locally at ${audioContext.sampleRate} Hz. Audio is not saved or uploaded.`,
    );
  } catch (error) {
    releaseCapture();
    if (audioContext) {
      await audioContext.close();
      audioContext = null;
    }
    if (sessionToken) {
      try {
        const response = await fetch(`/api/finish/${encodeURIComponent(sessionToken)}`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: "{}",
          cache: "no-store",
        });
        await readJson(response);
      } catch (cleanupError) {
        setStatus(
          `${error.message || error}; local session cleanup failed: ${cleanupError.message}`,
          true,
        );
        sessionToken = null;
        startButton.disabled = false;
        stopButton.disabled = true;
        return;
      }
    }
    sessionToken = null;
    startButton.disabled = false;
    stopButton.disabled = true;
    setStatus(error.message || String(error), true);
  }
}

startButton.addEventListener("click", () => void startCapture());
stopButton.addEventListener("click", () => void stopCapture());
