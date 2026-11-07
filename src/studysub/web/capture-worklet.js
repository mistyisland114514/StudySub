"use strict";

class PCM16Chunker extends AudioWorkletProcessor {
  constructor() {
    super();
    this.blockFrames = 16_384;
    this.buffer = new Int16Array(this.blockFrames);
    this.offset = 0;
    this.port.onmessage = (event) => {
      if (event.data?.type === "flush") {
        this.flush();
        this.port.postMessage({ type: "flushed" });
      }
    };
  }

  flush() {
    if (this.offset === 0) {
      return;
    }
    const output = this.buffer.slice(0, this.offset);
    this.port.postMessage({ type: "audio", buffer: output.buffer }, [output.buffer]);
    this.buffer = new Int16Array(this.blockFrames);
    this.offset = 0;
  }

  process(inputs, outputs) {
    const channels = inputs[0];
    const output = outputs[0]?.[0];
    if (output) {
      output.fill(0);
    }
    if (!channels || channels.length === 0 || channels[0].length === 0) {
      return true;
    }

    const frameCount = channels[0].length;
    for (let frame = 0; frame < frameCount; frame += 1) {
      let mono = 0;
      for (const channel of channels) {
        mono += channel[frame] || 0;
      }
      mono /= channels.length;
      mono = Math.max(-1, Math.min(1, mono));
      this.buffer[this.offset] = mono < 0 ? Math.round(mono * 32768) : Math.round(mono * 32767);
      this.offset += 1;
      if (this.offset === this.blockFrames) {
        this.flush();
      }
    }
    return true;
  }
}

registerProcessor("pcm16-chunker", PCM16Chunker);
