"use strict";
(() => {
  // ../voxl/web/src/worklets/audio.ts
  var PcmPlayer = class extends AudioWorkletProcessor {
    cap = 48e3;
    // 1 s ring
    l = new Float32Array(this.cap);
    r = new Float32Array(this.cap);
    rd = 0;
    wr = 0;
    fill = 0;
    target = 2400;
    // 50 ms
    priming = true;
    constructor() {
      super();
      this.port.addEventListener(
        "message",
        (e) => {
          const port = e.data.port;
          if (!port) return;
          port.addEventListener(
            "message",
            (m) => this.push(m.data)
          );
          port.start();
        }
      );
      this.port.start();
    }
    push({ l, r }) {
      for (let i = 0; i < l.length; i++) {
        this.l[this.wr] = l[i];
        this.r[this.wr] = r ? r[i] : l[i];
        this.wr = (this.wr + 1) % this.cap;
      }
      this.fill += l.length;
      if (this.fill > this.target * 3) {
        const drop = this.fill - this.target;
        this.rd = (this.rd + drop) % this.cap;
        this.fill -= drop;
      }
    }
    process(_, outputs) {
      const out = outputs[0];
      const n = out[0].length;
      if (this.priming) {
        if (this.fill < this.target) return true;
        this.priming = false;
      }
      if (this.fill < n) {
        this.priming = true;
        return true;
      }
      for (let i = 0; i < n; i++) {
        out[0][i] = this.l[this.rd];
        if (out[1]) out[1][i] = this.r[this.rd];
        this.rd = (this.rd + 1) % this.cap;
      }
      this.fill -= n;
      return true;
    }
  };
  registerProcessor("pcm-player", PcmPlayer);
})();
