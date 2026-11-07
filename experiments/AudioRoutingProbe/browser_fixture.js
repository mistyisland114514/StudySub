"use strict";
const audio = document.querySelector("#audio");
const status = document.querySelector("#status");
document.querySelector("#address").textContent = `当前测试地址：${location.href}`;
let limit;
function stop() {
  audio.pause();
  audio.currentTime = 0;
  clearTimeout(limit);
  status.textContent = "已停止";
}
document.querySelector("#play").addEventListener("click", async () => {
  if (!audio.paused) return;
  clearTimeout(limit);
  status.textContent = "正在加载合成音频";
  try {
    await audio.play();
    status.textContent = "正在播放固定合成英语";
    limit = setTimeout(stop, 20000);
  } catch (error) {
    status.textContent = `无法播放：${error.message}`;
  }
});
document.querySelector("#stop").addEventListener("click", stop);
audio.addEventListener("ended", () => {
  clearTimeout(limit);
  status.textContent = "播放完成";
});
window.addEventListener("pagehide", stop);
