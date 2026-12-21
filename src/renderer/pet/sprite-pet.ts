import { resolveAsset } from "../../shared/renderer-base";
import { evalPetVertex, PET_ANATOMY, PetMotionController, type PetMotionState, type PetVertexOffset } from "./live-motion";

interface PetBridge {
  setInteractive(interactive: boolean): Promise<unknown>;
  setDragging(dragging: boolean): void;
  moveTo(x: number, y: number): void;
  getCursorPosition(): Promise<{ x: number; y: number } | null>;
  onPetZoom(callback: (zoom: number) => void): () => void;
  onPetVisibilityChanged(callback: (visible: boolean) => void): () => void;
}

const MESH_COLS = 28;
const MESH_ROWS = 36;
const FRAME_COUNT = 8;

const VERTEX_SHADER_SRC = `
attribute vec2 a_pos;
attribute vec2 a_uv;
varying vec2 v_uv;
void main() {
  v_uv = a_uv;
  gl_Position = vec4(a_pos.x * 2.0 - 1.0, 1.0 - a_pos.y * 2.0, 0.0, 1.0);
}
`;

const FRAGMENT_SHADER_SRC = `
precision mediump float;
uniform sampler2D u_texA;
uniform sampler2D u_texB;
uniform float u_blend;
varying vec2 v_uv;
void main() {
  vec4 cA = texture2D(u_texA, v_uv);
  vec4 cB = texture2D(u_texB, v_uv);
  gl_FragColor = mix(cA, cB, u_blend);
}
`;

interface WebGLPetRenderer {
  readonly kind: "webgl";
  resize(pixelWidth: number, pixelHeight: number): void;
  render(state: PetMotionState): void;
  dispose(): void;
}

interface Canvas2DPetRenderer {
  readonly kind: "2d";
  resize(pixelWidth: number, pixelHeight: number): void;
  render(state: PetMotionState): void;
  dispose(): void;
}

type PetRenderer = WebGLPetRenderer | Canvas2DPetRenderer;

function compileShader(gl: WebGLRenderingContext, type: number, source: string): WebGLShader | null {
  const shader = gl.createShader(type);
  if (!shader) return null;
  gl.shaderSource(shader, source);
  gl.compileShader(shader);
  if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) {
    gl.deleteShader(shader);
    return null;
  }
  return shader;
}

function createWebGLRenderer(canvas: HTMLCanvasElement, frames: HTMLImageElement[]): WebGLPetRenderer | null {
  const gl = canvas.getContext("webgl", {
    alpha: true,
    antialias: true,
    premultipliedAlpha: true,
    preserveDrawingBuffer: false,
    powerPreference: "low-power",
  });
  if (!gl) return null;

  const vs = compileShader(gl, gl.VERTEX_SHADER, VERTEX_SHADER_SRC);
  const fs = compileShader(gl, gl.FRAGMENT_SHADER, FRAGMENT_SHADER_SRC);
  if (!vs || !fs) {
    if (vs) gl.deleteShader(vs);
    if (fs) gl.deleteShader(fs);
    return null;
  }

  const program = gl.createProgram();
  if (!program) {
    gl.deleteShader(vs);
    gl.deleteShader(fs);
    return null;
  }
  gl.attachShader(program, vs);
  gl.attachShader(program, fs);
  gl.linkProgram(program);
  gl.deleteShader(vs);
  gl.deleteShader(fs);

  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
    gl.deleteProgram(program);
    return null;
  }

  const aPos = gl.getAttribLocation(program, "a_pos");
  const aUv = gl.getAttribLocation(program, "a_uv");
  const uTexA = gl.getUniformLocation(program, "u_texA");
  const uTexB = gl.getUniformLocation(program, "u_texB");
  const uBlend = gl.getUniformLocation(program, "u_blend");

  // Upload all sprite frames as premultiplied RGBA textures (bilinear filtering)
  const textures: WebGLTexture[] = [];
  gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, 1);
  for (const img of frames) {
    const tex = gl.createTexture();
    if (!tex) continue;
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
    textures.push(tex);
  }
  gl.bindTexture(gl.TEXTURE_2D, null);

  // Build static UV grid and triangle index buffer for (MESH_COLS+1) x (MESH_ROWS+1)
  const vCount = (MESH_COLS + 1) * (MESH_ROWS + 1);
  const restUvs = new Float32Array(vCount * 2);
  const dynamicPos = new Float32Array(vCount * 2);
  let ptr = 0;
  for (let r = 0; r <= MESH_ROWS; r++) {
    const v = r / MESH_ROWS;
    for (let c = 0; c <= MESH_COLS; c++) {
      const u = c / MESH_COLS;
      restUvs[ptr] = u;
      restUvs[ptr + 1] = v;
      dynamicPos[ptr] = u;
      dynamicPos[ptr + 1] = v;
      ptr += 2;
    }
  }

  const indices = new Uint16Array(MESH_COLS * MESH_ROWS * 6);
  let idx = 0;
  const stride = MESH_COLS + 1;
  for (let r = 0; r < MESH_ROWS; r++) {
    for (let c = 0; c < MESH_COLS; c++) {
      const i0 = r * stride + c;
      const i1 = i0 + 1;
      const i2 = i0 + stride;
      const i3 = i2 + 1;
      indices[idx++] = i0;
      indices[idx++] = i2;
      indices[idx++] = i1;
      indices[idx++] = i1;
      indices[idx++] = i2;
      indices[idx++] = i3;
    }
  }

  const posBuffer = gl.createBuffer();
  const uvBuffer = gl.createBuffer();
  const indexBuffer = gl.createBuffer();
  if (!posBuffer || !uvBuffer || !indexBuffer) {
    for (const tex of textures) gl.deleteTexture(tex);
    gl.deleteProgram(program);
    return null;
  }

  gl.bindBuffer(gl.ARRAY_BUFFER, uvBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, restUvs, gl.STATIC_DRAW);
  gl.bindBuffer(gl.ARRAY_BUFFER, posBuffer);
  gl.bufferData(gl.ARRAY_BUFFER, dynamicPos, gl.DYNAMIC_DRAW);
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, indexBuffer);
  gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, indices, gl.STATIC_DRAW);

  gl.enable(gl.BLEND);
  gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  gl.clearColor(0, 0, 0, 0);

  const tmpVert: PetVertexOffset = { x: 0, y: 0 };

  return {
    kind: "webgl",
    resize(pixelWidth: number, pixelHeight: number) {
      gl.viewport(0, 0, pixelWidth, pixelHeight);
    },
    render(state: PetMotionState) {
      // Evaluate continuous deformed mesh vertices
      let p = 0;
      for (let r = 0; r <= MESH_ROWS; r++) {
        const v = r / MESH_ROWS;
        for (let c = 0; c <= MESH_COLS; c++) {
          const u = c / MESH_COLS;
          evalPetVertex(u, v, state, tmpVert);
          dynamicPos[p] = tmpVert.x;
          dynamicPos[p + 1] = tmpVert.y;
          p += 2;
        }
      }

      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.useProgram(program);

      gl.bindBuffer(gl.ARRAY_BUFFER, posBuffer);
      gl.bufferSubData(gl.ARRAY_BUFFER, 0, dynamicPos);
      gl.enableVertexAttribArray(aPos);
      gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 0, 0);

      gl.bindBuffer(gl.ARRAY_BUFFER, uvBuffer);
      gl.enableVertexAttribArray(aUv);
      gl.vertexAttribPointer(aUv, 2, gl.FLOAT, false, 0, 0);

      const texA = textures[state.frameA] ?? textures[0];
      const texB = textures[state.frameB] ?? textures[0];
      gl.activeTexture(gl.TEXTURE0);
      gl.bindTexture(gl.TEXTURE_2D, texA);
      gl.uniform1i(uTexA, 0);

      gl.activeTexture(gl.TEXTURE1);
      gl.bindTexture(gl.TEXTURE_2D, texB);
      gl.uniform1i(uTexB, 1);

      gl.uniform1f(uBlend, state.frameBlend);

      gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, indexBuffer);
      gl.drawElements(gl.TRIANGLES, indices.length, gl.UNSIGNED_SHORT, 0);
    },
    dispose() {
      for (const tex of textures) gl.deleteTexture(tex);
      gl.deleteBuffer(posBuffer);
      gl.deleteBuffer(uvBuffer);
      gl.deleteBuffer(indexBuffer);
      gl.deleteProgram(program);
    },
  };
}

function createCanvas2DRenderer(canvas: HTMLCanvasElement, frames: HTMLImageElement[]): Canvas2DPetRenderer {
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error("2D pet renderer is unavailable.");

  return {
    kind: "2d",
    resize() {
      /* canvas dimensions already updated by caller */
    },
    render(state: PetMotionState) {
      const w = canvas.width;
      const h = canvas.height;
      ctx.clearRect(0, 0, w, h);
      ctx.save();
      ctx.translate(w * 0.5 + state.bodySway * w * 0.006, h * PET_ANATOMY.feetAnchorY);
      ctx.rotate(state.headRoll * 0.45);
      const scaleY = 1 + state.breath * 0.005;
      const scaleX = 1 - state.breath * 0.002;
      ctx.scale(scaleX, scaleY);
      const drawY = -h * PET_ANATOMY.feetAnchorY;

      const imgA = frames[state.frameA] ?? frames[0];
      ctx.globalAlpha = 1;
      ctx.drawImage(imgA, -w * 0.5, drawY, w, h);

      if (state.frameBlend > 0.01 && state.frameB !== state.frameA) {
        const imgB = frames[state.frameB] ?? frames[0];
        ctx.globalAlpha = state.frameBlend;
        ctx.drawImage(imgB, -w * 0.5, drawY, w, h);
      }
      ctx.restore();
    },
    dispose() {
      ctx.clearRect(0, 0, canvas.width, canvas.height);
    },
  };
}

/** Pre-bake an offscreen alpha mask from frame 0 for fast O(1) click-through hit testing. */
function buildAlphaMask(baseImage: HTMLImageElement): { width: number; height: number; alpha: Uint8Array } | null {
  const w = baseImage.naturalWidth || 400;
  const h = baseImage.naturalHeight || 500;
  const off = document.createElement("canvas");
  off.width = w;
  off.height = h;
  const ctx = off.getContext("2d", { willReadFrequently: true });
  if (!ctx) return null;
  ctx.drawImage(baseImage, 0, 0, w, h);
  const data = ctx.getImageData(0, 0, w, h).data;
  const alpha = new Uint8Array(w * h);
  for (let i = 0; i < alpha.length; i++) {
    alpha[i] = data[i * 4 + 3];
  }
  return { width: w, height: h, alpha };
}

export async function startSpritePet(canvas: HTMLCanvasElement): Promise<() => void> {
  const bridge = (window as unknown as { latia: PetBridge }).latia;
  const frames = await Promise.all(
    Array.from({ length: FRAME_COUNT }, async (_, index) => {
      const image = new Image();
      image.src = resolveAsset(`pet/latia-${index}.png`);
      await image.decode();
      return image;
    }),
  );

  const renderer: PetRenderer = createWebGLRenderer(canvas, frames) ?? createCanvas2DRenderer(canvas, frames);
  const alphaMask = buildAlphaMask(frames[0]);
  const motion = new PetMotionController(performance.now());

  let disposed = false;
  let visible = true;
  let dragging = false;
  let interactive = false;
  let offset = { x: 0, y: 0 };
  let lastDragScreenX = 0;
  let animation = 0;
  let currentFrame = 0;
  let cursorBusy = false;
  let lastFrameAt = performance.now();
  let drawCount = 0;
  const subscriptions: Array<() => void> = [];

  const setInteractive = (next: boolean) => {
    if (next === interactive || disposed) return;
    interactive = next;
    void bridge.setInteractive(next).catch(() => {});
  };

  const resize = () => {
    const ratio = Math.min(window.devicePixelRatio || 1, 2);
    const pw = Math.max(1, Math.round(window.innerWidth * ratio));
    const ph = Math.max(1, Math.round(window.innerHeight * ratio));
    canvas.width = pw;
    canvas.height = ph;
    renderer.resize(pw, ph);
  };

  const hit = (x: number, y: number): boolean => {
    if (!visible || x < 0 || y < 0 || x >= window.innerWidth || y >= window.innerHeight) return false;
    if (!alphaMask) return true;
    const mx = Math.floor((x / Math.max(1, window.innerWidth)) * alphaMask.width);
    const my = Math.floor((y / Math.max(1, window.innerHeight)) * alphaMask.height);
    if (mx < 0 || my < 0 || mx >= alphaMask.width || my >= alphaMask.height) return false;
    return alphaMask.alpha[my * alphaMask.width + mx] > 20;
  };

  const updateLookFromLocalPoint = (localX: number, localY: number) => {
    const cx = window.innerWidth * PET_ANATOMY.centerX;
    const cy = window.innerHeight * 0.22;
    const nx = (localX - cx) / Math.max(120, window.innerWidth * 0.85);
    const ny = (localY - cy) / Math.max(140, window.innerHeight * 0.85);
    motion.setLookTarget(nx, ny);
  };

  function draw(now: number) {
    if (disposed || !visible) return;
    const dtSec = (now - lastFrameAt) / 1000;
    lastFrameAt = now;

    const state = motion.step(dtSec, now);
    currentFrame = state.frameBlend >= 0.5 ? state.frameB : state.frameA;
    renderer.render(state);
    drawCount++;

    animation = requestAnimationFrame(draw);
  }

  const move = (event: PointerEvent) => {
    updateLookFromLocalPoint(event.clientX, event.clientY);
    if (dragging) {
      const dx = event.screenX - lastDragScreenX;
      lastDragScreenX = event.screenX;
      motion.addDragVelocity(dx);
      bridge.moveTo(event.screenX - offset.x, event.screenY - offset.y);
    } else {
      setInteractive(hit(event.clientX, event.clientY));
    }
  };

  const down = (event: PointerEvent) => {
    if (event.button !== 0 || !hit(event.clientX, event.clientY)) return;
    dragging = true;
    lastDragScreenX = event.screenX;
    offset = { x: event.screenX - window.screenX, y: event.screenY - window.screenY };
    canvas.setPointerCapture(event.pointerId);
    setInteractive(true);
    bridge.setDragging(true);
  };

  const up = (event: PointerEvent) => {
    if (!dragging) return;
    dragging = false;
    bridge.setDragging(false);
    if (canvas.hasPointerCapture(event.pointerId)) canvas.releasePointerCapture(event.pointerId);
    setInteractive(hit(event.clientX, event.clientY));
  };

  canvas.addEventListener("pointermove", move);
  canvas.addEventListener("pointerdown", down);
  canvas.addEventListener("pointerup", up);
  canvas.addEventListener("pointercancel", up);
  window.addEventListener("resize", resize);

  subscriptions.push(bridge.onPetZoom(resize));
  subscriptions.push(
    bridge.onPetVisibilityChanged((next) => {
      visible = next;
      cancelAnimationFrame(animation);
      if (next) {
        lastFrameAt = performance.now();
        resize();
        animation = requestAnimationFrame(draw);
      } else {
        setInteractive(false);
      }
    }),
  );

  const speech = (
    window as unknown as {
      live2dSpeech?: {
        onMouthStart(callback: (value: { durationMs: number }) => void): () => void;
        onMouthStop(callback: () => void): () => void;
      };
    }
  ).live2dSpeech;
  if (speech) {
    subscriptions.push(
      speech.onMouthStart((value) => {
        motion.setSpeaking(Number(value.durationMs) || 0);
      }),
    );
    subscriptions.push(
      speech.onMouthStop(() => {
        motion.stopSpeaking();
      }),
    );
  }

  // Lightweight 60ms cursor poll keeps gentle eye/head follow & click-through active outside window bounds
  const cursorPoll = window.setInterval(() => {
    if (disposed || !visible || dragging || cursorBusy) return;
    cursorBusy = true;
    void bridge
      .getCursorPosition()
      .then((point) => {
        if (!point || disposed) return;
        const localX = ((point.x - window.screenX) * window.innerWidth) / Math.max(1, window.outerWidth);
        const localY = ((point.y - window.screenY) * window.innerHeight) / Math.max(1, window.outerHeight);
        updateLookFromLocalPoint(localX, localY);
        setInteractive(hit(localX, localY));
      })
      .catch(() => {})
      .finally(() => {
        cursorBusy = false;
      });
  }, 60);

  resize();
  lastFrameAt = performance.now();
  animation = requestAnimationFrame(draw);
  document.body.dataset.petState = "ready";
  (window as unknown as { __latiaPet: unknown }).__latiaPet = {
    getDiagnostics: () => ({
      ready: true,
      renderer: renderer.kind,
      frames: frames.length,
      currentFrame,
      visible,
      dragging,
      speaking: motion.isSpeaking(),
      drawCount,
      disposed,
    }),
  };

  return () => {
    if (disposed) return;
    dragging = false;
    bridge.setDragging(false);
    void bridge.setInteractive(false).catch(() => {});
    disposed = true;
    cancelAnimationFrame(animation);
    clearInterval(cursorPoll);
    for (const off of subscriptions) off();
    canvas.removeEventListener("pointermove", move);
    canvas.removeEventListener("pointerdown", down);
    canvas.removeEventListener("pointerup", up);
    canvas.removeEventListener("pointercancel", up);
    window.removeEventListener("resize", resize);
    renderer.dispose();
  };
}
