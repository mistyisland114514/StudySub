"use strict";

const playButton = document.querySelector("#play");
const stopButton = document.querySelector("#pause");
const status = document.querySelector("#status");
let context = null;
let oscillator = null;

playButton.addEventListener("click", async () => {
  context = new AudioContext();
  await context.resume();
  oscillator = context.createOscillator();
  const gain = context.createGain();
  oscillator.frequency.value = 440;
  gain.gain.value = 0.08;
  oscillator.connect(gain);
  gain.connect(context.destination);
  oscillator.start();
  playButton.disabled = true;
  stopButton.disabled = false;
  status.textContent = "Playing a local 440 Hz test tone.";
});

stopButton.addEventListener("click", async () => {
  if (oscillator) {
    oscillator.stop();
    oscillator.disconnect();
    oscillator = null;
  }
  if (context) {
    await context.close();
    context = null;
  }
  playButton.disabled = false;
  stopButton.disabled = true;
  status.textContent = "Stopped";
});
