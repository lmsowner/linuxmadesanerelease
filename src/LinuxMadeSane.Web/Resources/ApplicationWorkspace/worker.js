(() => {
  // websrc/protocol.ts
  var Bin = {
    /** Server: H.264 stripe update (16-byte header, then Annex-B). */
    Video: 1,
    /** Server: Opus desktop audio. */
    Audio: 2,
    /** Server: cursor image (RGBA). */
    Cursor: 3,
    /** Server: clipboard image (PNG). */
    ClipImage: 4,
    /** Client: clipboard image (PNG). */
    ClipImageUp: 17,
    /** Client: microphone Opus packet. */
    MicOpus: 18,
    /** Client: microphone PCM (s16le mono 48 kHz). */
    MicPcm: 19
  };
  var cmd = {
    ack: (frame) => `a,${frame}`,
    move: (x, y) => `m,${x},${y}`,
    button: (button, down) => `b,${button},${down ? 1 : 0}`,
    /** Scroll in desktop pixels; the server turns it into smooth scrolling or wheel clicks. */
    scroll: (dx, dy) => `sp,${dx.toFixed(1)},${dy.toFixed(1)}`,
    key: (keysym, down) => `k,${keysym},${down ? 1 : 0}`,
    releaseAll: "r",
    clipboard: (text) => `c,${text}`,
    video: (on) => `v,${on ? 1 : 0}`,
    audio: (on) => `au,${on ? 1 : 0}`,
    mic: (on) => `mi,${on ? 1 : 0}`,
    /** Ask for a desktop of this size (dynamic resolution). */
    resize: (w, h) => `sz,${w},${h}`,
    display: (id) => `ds,${id}`,
    keyframe: "kf",
    pong: (sent) => `po,${sent}`
  };
  function parseVideoHeader(b) {
    const u32 = (i) => (b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]) >>> 0;
    return {
      key: (b[1] & 1) === 1,
      frame: u32(2),
      pipe: u32(6),
      stripe: b[10],
      parts: b[12]
    };
  }
  var VIDEO_HEADER_BYTES = 16;

  // websrc/worker.ts
  var labGeneration = 0;
  var noDraw = /nodraw/.test(self.location.search);
  var presentToMain = false;
  var ws = null;
  var url = "";
  var canvas = null;
  var ctx = null;
  var audioDecoder = null;
  var audioPort = null;
  var audioTs = 0;
  var wantVideo = true;
  var wantAudio = false;
  var layout = [];
  var stripes = [];
  var frames = /* @__PURE__ */ new Map();
  var order = [];
  var kfRequested = 0;
  var st = {
    frames: 0,
    bytes: 0,
    decodeMs: 0,
    pipeMs: 0,
    lastReport: performance.now(),
    dropped: 0
  };
  function get2dContext(c) {
    if (ctx) return ctx;
    try {
      return c.getContext("2d", { alpha: false, desynchronized: true });
    } catch {
      try {
        return c.getContext("2d");
      } catch {
        return null;
      }
    }
  }
  function send(s) {
    if (ws && ws.readyState === WebSocket.OPEN) ws.send(s);
  }
  function post(m, transfer = []) {
    self.postMessage(m, transfer);
  }
  function connect() {
    const [endpoint, ticket] = url.split("#");
    const sock = new WebSocket(endpoint, ["windowlab", ticket]);
    ws = sock;
    sock.binaryType = "arraybuffer";
    sock.addEventListener("open", () => {
      post({ t: "status", s: "open" });
      send(cmd.video(wantVideo));
      send(cmd.audio(wantAudio));
    });
    sock.addEventListener("close", () => {
      post({ t: "status", s: "closed" });
      resetDecoder();
      setTimeout(connect, 1e3);
    });
    sock.addEventListener("message", (e) => {
      if (typeof e.data === "string") return onText(e.data);
      const b = new Uint8Array(e.data);
      switch (b[0]) {
        case Bin.Video:
          onVideo(b);
          break;
        case Bin.Audio:
          onAudio(b);
          break;
        case Bin.Cursor:
          post({ t: "cursor", buf: e.data }, [e.data]);
          break;
        case Bin.ClipImage:
          post({ t: "clipImage", buf: e.data }, [e.data]);
          break;
      }
    });
  }
  function onText(s) {
    let m;
    try {
      m = JSON.parse(s);
    } catch {
      return;
    }
    if (m.t === "ping") {
      send(cmd.pong(m.s));
      return;
    }
    if (m.t === "close") {
      try {
        ws?.close();
      } catch {
      }
      return;
    }
    if (m.t === "hello" && canvas) {
      if (canvas.width !== m.w || canvas.height !== m.h) {
        canvas.width = m.w;
        canvas.height = m.h;
      }
      ctx = get2dContext(canvas);
      labGeneration = m.g;
      layout = m.stripes && m.stripes.length ? m.stripes : [[0, m.h]];
      resetDecoder();
    }
    post(m);
  }
  function resetDecoder() {
    for (const sd of stripes)
      if (sd.dec && sd.dec.state !== "closed") {
        try {
          sd.dec.close();
        } catch {
        }
      }
    stripes.length = 0;
    for (const f of frames.values()) for (const g of f.got) g.frame.close();
    frames.clear();
    order.length = 0;
  }
  function requestKeyframe() {
    const now = performance.now();
    if (now - kfRequested > 500) {
      kfRequested = now;
      send(cmd.keyframe);
    }
  }
  var hex2 = (x) => x.toString(16).padStart(2, "0");
  function codecFromSps(d) {
    for (let i = 0; i + 4 < d.length; i++) {
      if (d[i] === 0 && d[i + 1] === 0 && d[i + 2] === 1 && (d[i + 3] & 31) === 7) {
        return "avc1." + hex2(d[i + 4]) + hex2(d[i + 5]) + hex2(d[i + 6]);
      }
    }
    return null;
  }
  function stripeState(i) {
    return stripes[i] || (stripes[i] = {
      dec: null,
      codec: null,
      waitingKey: true,
      ts: 0,
      ids: /* @__PURE__ */ new Map()
    });
  }
  function makeDecoder(i, codec) {
    const sd = stripeState(i);
    const dec = new VideoDecoder({
      output: (frame) => {
        const id = sd.ids.get(frame.timestamp);
        sd.ids.delete(frame.timestamp);
        const f = id === void 0 ? void 0 : frames.get(id);
        if (!f) {
          frame.close();
          return;
        }
        f.got.push({ i, y: layout[i] ? layout[i][0] : 0, frame });
        flush();
      },
      error: (e) => {
        post({ t: "log", s: `stripe ${i} decoder error: ${e.message}` });
        resetDecoder();
        requestKeyframe();
      }
    });
    dec.configure({
      codec,
      optimizeForLatency: true,
      hardwareAcceleration: "no-preference"
    });
    return dec;
  }
  function flush() {
    while (order.length) {
      const id = order[0];
      const f = frames.get(id);
      if (f && f.got.length < f.need) return;
      order.shift();
      frames.delete(id);
      if (!f) continue;
      if (f.got.length) {
        if (presentToMain)
          post(
            { t: "frames", parts: f.got },
            f.got.map((g) => g.frame)
          );
        else
          for (const g of f.got) {
            if (ctx && !noDraw) ctx.drawImage(g.frame, 0, g.y);
            g.frame.close();
          }
      }
      send("a," + labGeneration + "," + id);
      self.postMessage({ t: "paint" });
      st.frames++;
      st.decodeMs += performance.now() - f.t0;
    }
  }
  function onVideo(b) {
    const h = parseVideoHeader(b);
    const data = b.subarray(VIDEO_HEADER_BYTES);
    st.bytes += b.length;
    let f = frames.get(h.frame);
    if (!f) {
      f = { need: h.parts, got: [], t0: performance.now() };
      frames.set(h.frame, f);
      order.push(h.frame);
      st.pipeMs += h.pipe / 10;
    }
    const sd = stripeState(h.stripe);
    if (sd.waitingKey && !h.key) {
      f.need--;
      st.dropped++;
      requestKeyframe();
      flush();
      return;
    }
    if (h.key) {
      const codec = codecFromSps(data) || "avc1.640034";
      if (!sd.dec || sd.dec.state === "closed" || codec !== sd.codec) {
        if (sd.dec && sd.dec.state !== "closed") {
          try {
            sd.dec.close();
          } catch {
          }
        }
        sd.codec = codec;
        sd.ids.clear();
        try {
          sd.dec = makeDecoder(h.stripe, codec);
        } catch (e) {
          post({ t: "log", s: "configure failed " + e });
          f.need--;
          flush();
          return;
        }
      }
      sd.waitingKey = false;
    }
    const ts = ++sd.ts;
    sd.ids.set(ts, h.frame);
    try {
      sd.dec.decode(
        new EncodedVideoChunk({
          type: h.key ? "key" : "delta",
          timestamp: ts,
          data
        })
      );
    } catch (e) {
      post({ t: "log", s: "decode threw " + e });
      resetDecoder();
      requestKeyframe();
    }
  }
  function onAudio(b) {
    const port = audioPort;
    if (!port || typeof AudioDecoder === "undefined") return;
    if (!audioDecoder) {
      audioDecoder = new AudioDecoder({
        output: (ad) => {
          const n = ad.numberOfFrames;
          const chunk = {
            l: new Float32Array(n),
            r: new Float32Array(n)
          };
          ad.copyTo(chunk.l, { planeIndex: 0, format: "f32-planar" });
          if (ad.numberOfChannels > 1)
            ad.copyTo(chunk.r, { planeIndex: 1, format: "f32-planar" });
          else chunk.r.set(chunk.l);
          ad.close();
          port.postMessage(chunk, [chunk.l.buffer, chunk.r.buffer]);
        },
        error: () => {
          audioDecoder = null;
        }
      });
      audioDecoder.configure({
        codec: "opus",
        sampleRate: 48e3,
        numberOfChannels: 2
      });
    }
    audioTs += 1e4;
    try {
      audioDecoder.decode(
        new EncodedAudioChunk({
          type: "key",
          timestamp: audioTs,
          data: b.subarray(1)
        })
      );
    } catch {
    }
  }
  setInterval(() => {
    const now = performance.now();
    const dt = (now - st.lastReport) / 1e3;
    const n = st.frames;
    const stats = {
      t: "stats",
      fps: n / dt,
      kbps: st.bytes * 8 / 1e3 / dt,
      decodeMs: n ? st.decodeMs / n : 0,
      pipeMs: n ? st.pipeMs / n : 0,
      codec: stripes[0]?.codec ?? null,
      stripes: layout.length,
      dropped: st.dropped,
      queue: order.length
    };
    post(stats);
    st.frames = 0;
    st.bytes = 0;
    st.decodeMs = 0;
    st.pipeMs = 0;
    st.lastReport = now;
  }, 1e3);
  self.addEventListener("message", (e) => {
    const m = e.data;
    switch (m.t) {
      case "init":
        canvas = m.canvas;
        url = m.url;
        presentToMain = m.presentToMain;
        ctx = get2dContext(canvas);
        connect();
        break;
      case "send":
        send(m.d);
        break;
      case "sendBin":
        if (ws && ws.readyState === WebSocket.OPEN) ws.send(m.d);
        break;
      case "video":
        if (wantVideo !== m.on) {
          wantVideo = m.on;
          if (m.on) resetDecoder();
          send(cmd.video(m.on));
        }
        break;
      case "audioPacket":
        onAudio(new Uint8Array(m.data));
        break;
      case "audioPort":
        audioPort?.close();
        if (audioDecoder && audioDecoder.state !== "closed") audioDecoder.close();
        audioDecoder = null;
        audioTs = 0;
        audioPort = m.port;
        wantAudio = !!audioPort;
        send(cmd.audio(wantAudio));
        break;
    }
  });
})();
