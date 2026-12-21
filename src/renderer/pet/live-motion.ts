/**
 * Continuous 60fps+ Live2D-style mesh deformation and spring-damper physics
 * for the LATIA desktop pet.
 *
 * Design constraints:
 * - Preserves the character's stable facial expression: the face core region
 *   moves strictly as a rigid body around the neck pivot (zero local distortion
 *   on eyes, brows, nose, or mouth).
 * - Uses only the existing eye-blink frames (0 -> 1 -> 2 -> 3 -> 0) with smooth
 *   crossfading so blinking is fluid without altering expression identity.
 * - All motion amplitudes are gentle and restrained to suit a quiet, calm persona.
 */

export interface PetMotionState {
  /** Normalized cursor gaze target (-1..1), smoothly spring-filtered. */
  headX: number;
  headY: number;
  /** Gentle head roll in radians around the neck pivot. */
  headRoll: number;
  /** Gentle upper-body sway (-1..1) and breathing lift (-1..1). */
  bodySway: number;
  breath: number;
  /** Secondary coupled pendulum states for hair & skirt inertia. */
  hairSway1: number;
  hairSway2: number;
  skirtSway: number;
  /** Continuous elapsed time in seconds for gentle ambient breeze wave. */
  timeSec: number;
  /** Speaking cadence envelope (0..1) for subtle head-nod rhythm. */
  speakEnv: number;
  /** Primary & secondary sprite frame indices + blend factor (0..1) for smooth blinking. */
  frameA: number;
  frameB: number;
  frameBlend: number;
}

export interface PetVertexOffset {
  x: number;
  y: number;
}

/**
 * Measured normalized anatomy anchors for the 400x500 `pet/latia-*.png` frames.
 * Derived from opaque alpha-band inspection of `latia-0.png`.
 */
export const PET_ANATOMY = {
  centerX: 0.5,
  neckY: 0.205,
  faceTopY: 0.06,
  faceBottomY: 0.20,
  faceHalfWidth: 0.095,
  waistY: 0.34,
  skirtTopY: 0.33,
  skirtBottomY: 0.55,
  feetAnchorY: 0.96,
} as const;

const BLINK_MIN_INTERVAL_MS = 3200;
const BLINK_MAX_INTERVAL_MS = 6400;
const BLINK_CLOSE_MS = 95;
const BLINK_HOLD_MS = 40;
const BLINK_OPEN_MS = 145;
const BLINK_TOTAL_MS = BLINK_CLOSE_MS + BLINK_HOLD_MS + BLINK_OPEN_MS;

function clamp(v: number, lo: number, hi: number): number {
  return v < lo ? lo : v > hi ? hi : v;
}

function smoothstep(edge0: number, edge1: number, x: number): number {
  const t = clamp((x - edge0) / (edge1 - edge0), 0, 1);
  return t * t * (3 - 2 * t);
}

interface Spring1D {
  value: number;
  velocity: number;
}

function stepSpring(s: Spring1D, target: number, stiffness: number, damping: number, dt: number): void {
  const accel = (target - s.value) * stiffness - s.velocity * damping;
  s.velocity += accel * dt;
  s.value += s.velocity * dt;
}

export class PetMotionController {
  private headX: Spring1D = { value: 0, velocity: 0 };
  private headY: Spring1D = { value: 0, velocity: 0 };
  private bodySway: Spring1D = { value: 0, velocity: 0 };
  private hair1: Spring1D = { value: 0, velocity: 0 };
  private hair2: Spring1D = { value: 0, velocity: 0 };
  private skirt: Spring1D = { value: 0, velocity: 0 };
  private dragImpulse: Spring1D = { value: 0, velocity: 0 };

  private targetX = 0;
  private targetY = 0;
  private speakingUntil = 0;
  private speakEnv = 0;
  private elapsedSec = 0;

  // Smooth blink state machine (frames 0 -> 1 -> 2 -> 3 -> 0)
  private nextBlinkAt: number;
  private blinkStartAt = 0;
  private pendingDoubleBlink = false;

  private readonly state: PetMotionState = {
    headX: 0,
    headY: 0,
    headRoll: 0,
    bodySway: 0,
    breath: 0,
    hairSway1: 0,
    hairSway2: 0,
    skirtSway: 0,
    timeSec: 0,
    speakEnv: 0,
    frameA: 0,
    frameB: 0,
    frameBlend: 0,
  };

  constructor(nowMs = performance.now()) {
    this.nextBlinkAt = nowMs + this.pickBlinkInterval();
  }

  /** Set normalized cursor target relative to pet center (unbounded; softly saturated via tanh). */
  setLookTarget(normX: number, normY: number): void {
    this.targetX = Math.tanh(normX * 0.65);
    this.targetY = Math.tanh(normY * 0.55);
  }

  /** Inject subtle physical inertia when the user drags the desktop pet window. */
  addDragVelocity(dxPx: number): void {
    const impulse = clamp(-dxPx * 0.045, -1.2, 1.2);
    this.dragImpulse.velocity += impulse * 18;
  }

  setSpeaking(durationMs: number, nowMs = performance.now()): void {
    const safe = Number.isFinite(durationMs) ? Math.max(0, durationMs) : 0;
    this.speakingUntil = safe > 0 ? nowMs + safe : 0;
  }

  stopSpeaking(): void {
    this.speakingUntil = 0;
  }

  isSpeaking(nowMs = performance.now()): boolean {
    return this.speakingUntil > nowMs;
  }

  step(dtSecRaw: number, nowMs: number): PetMotionState {
    // Clamp dt so tab switching or window minimization never explodes springs
    const dt = clamp(Number.isFinite(dtSecRaw) ? dtSecRaw : 1 / 60, 0.001, 0.05);
    this.elapsedSec += dt;
    const t = this.elapsedSec;

    // Gentle idle ambient sway so the character always feels softly alive
    const idleHeadX = Math.sin(t * 0.62) * 0.14 + Math.sin(t * 1.13 + 0.8) * 0.06;
    const idleHeadY = Math.sin(t * 0.88 + 0.4) * 0.10;
    const idleBody = Math.sin(t * 0.52 - 0.5) * 0.22;

    // Smooth speaking envelope
    const speakTarget = this.speakingUntil > nowMs ? 1 : 0;
    this.speakEnv += (speakTarget - this.speakEnv) * (1 - Math.exp(-dt * 8));
    const speakNod = this.speakEnv * (Math.sin(t * 6.8) * 0.16 + Math.sin(t * 11.2) * 0.06);

    // Step primary springs (gentle, critically-damped feel)
    stepSpring(this.headX, clamp(this.targetX * 0.72 + idleHeadX, -1, 1), 36, 11.5, dt);
    stepSpring(this.headY, clamp(this.targetY * 0.58 + idleHeadY + speakNod, -1, 1), 38, 12.0, dt);
    stepSpring(this.bodySway, clamp(this.headX.value * 0.42 + idleBody, -1, 1), 20, 8.8, dt);
    stepSpring(this.dragImpulse, 0, 28, 7.2, dt);

    // Coupled secondary pendulums (hair & skirt lag gracefully behind head/body motion)
    const wind = Math.sin(t * 1.35) * 0.24 + Math.sin(t * 2.15 + 1.4) * 0.12;
    const headAccelDrive = -this.headX.velocity * 0.18 + this.dragImpulse.value * 0.65;
    stepSpring(this.hair1, clamp(this.bodySway.value * 0.55 + wind * 0.6 + headAccelDrive, -1.5, 1.5), 24, 6.2, dt);
    stepSpring(this.hair2, clamp(this.hair1.value * 1.12 + wind * 0.5, -1.8, 1.8), 16, 4.8, dt);
    stepSpring(this.skirt, clamp(this.bodySway.value * 0.65 + this.dragImpulse.value * 0.55 + wind * 0.35, -1.4, 1.4), 19, 5.8, dt);

    // Natural calm breathing curve (period ~3.9s, subtle boost when speaking)
    const breathBase = Math.sin(t * 1.62) * 0.75 + Math.sin(t * 0.81 - 0.6) * 0.25;
    const breath = breathBase * (1 + this.speakEnv * 0.35);

    // Smooth blink state machine using existing frames 0, 1, 2, 3
    this.updateBlink(nowMs);

    this.state.headX = this.headX.value;
    this.state.headY = this.headY.value;
    // Restrained head tilt: max ~3.0 degrees for a calm, quiet girl
    this.state.headRoll = this.headX.value * 0.052 + this.bodySway.value * 0.014;
    this.state.bodySway = this.bodySway.value;
    this.state.breath = breath;
    this.state.hairSway1 = this.hair1.value;
    this.state.hairSway2 = this.hair2.value;
    this.state.skirtSway = this.skirt.value;
    this.state.timeSec = t;
    this.state.speakEnv = this.speakEnv;
    return this.state;
  }

  private updateBlink(nowMs: number): void {
    if (nowMs < this.nextBlinkAt) {
      this.state.frameA = 0;
      this.state.frameB = 0;
      this.state.frameBlend = 0;
      return;
    }

    if (this.blinkStartAt === 0) {
      this.blinkStartAt = nowMs;
    }

    const elapsed = nowMs - this.blinkStartAt;
    if (elapsed >= BLINK_TOTAL_MS) {
      this.blinkStartAt = 0;
      if (this.pendingDoubleBlink) {
        this.pendingDoubleBlink = false;
        this.nextBlinkAt = nowMs + 140;
      } else {
        // 18% chance of a gentle double blink
        this.pendingDoubleBlink = Math.random() < 0.18;
        this.nextBlinkAt = nowMs + (this.pendingDoubleBlink ? 130 : this.pickBlinkInterval());
      }
      this.state.frameA = 0;
      this.state.frameB = 0;
      this.state.frameBlend = 0;
      return;
    }

    // Continuous 0 -> 1 -> 2 -> 3 -> 0 crossfade
    if (elapsed < BLINK_CLOSE_MS) {
      const p = elapsed / BLINK_CLOSE_MS; // 0..1 -> frames 0 -> 1 -> 2
      const s = p * p * (3 - 2 * p) * 2;
      if (s < 1) {
        this.state.frameA = 0;
        this.state.frameB = 1;
        this.state.frameBlend = s;
      } else {
        this.state.frameA = 1;
        this.state.frameB = 2;
        this.state.frameBlend = s - 1;
      }
    } else if (elapsed < BLINK_CLOSE_MS + BLINK_HOLD_MS) {
      this.state.frameA = 2;
      this.state.frameB = 2;
      this.state.frameBlend = 0;
    } else {
      const p = (elapsed - BLINK_CLOSE_MS - BLINK_HOLD_MS) / BLINK_OPEN_MS; // 0..1 -> frames 2 -> 3 -> 0
      const s = p * p * (3 - 2 * p) * 2;
      if (s < 1) {
        this.state.frameA = 2;
        this.state.frameB = 3;
        this.state.frameBlend = s;
      } else {
        this.state.frameA = 3;
        this.state.frameB = 0;
        this.state.frameBlend = s - 1;
      }
    }
  }

  private pickBlinkInterval(): number {
    return BLINK_MIN_INTERVAL_MS + Math.random() * (BLINK_MAX_INTERVAL_MS - BLINK_MIN_INTERVAL_MS);
  }
}

/**
 * Evaluate deformed normalized vertex coordinates (u, v in [0, 1]) for a single
 * mesh vertex. Face core vertices undergo pure rigid rotation+translation around
 * the neck pivot so facial features never stretch or distort.
 */
export function evalPetVertex(u: number, v: number, s: PetMotionState, out: PetVertexOffset): PetVertexOffset {
  const cx = PET_ANATOMY.centerX;
  const neckY = PET_ANATOMY.neckY;

  // 1. Anchor weight: 0 at feet (v >= 0.96), rising smoothly upward to 1 at torso/head
  const upFromFeet = smoothstep(PET_ANATOMY.feetAnchorY, 0.24, v);
  const torsoWeight = smoothstep(0.62, 0.20, v);

  // Subtle body sway & breathing vertical lift (keeps feet planted on desktop)
  let x = u + s.bodySway * 0.0085 * upFromFeet;
  let y = v - s.breath * 0.0042 * torsoWeight;

  // Gentle chest breathing horizontal expansion (strictly below neck, never on face)
  const chestBand = smoothstep(0.21, 0.27, v) * (1 - smoothstep(0.36, 0.45, v));
  x += (u - cx) * s.breath * 0.008 * chestBand;

  // 2. Rigid head rotation & subtle look shift around neck pivot (preserves face expression 100%)
  // Head influence is 1.0 across the entire head & face (v <= 0.195), fading smoothly through neck (0.195..0.255)
  const headWeight = 1 - smoothstep(0.195, 0.255, v);
  if (headWeight > 0.0001) {
    const angle = s.headRoll * headWeight;
    const cosA = Math.cos(angle);
    const sinA = Math.sin(angle);
    // Aspect-corrected rotation (canvas aspect 400/500 = 0.8)
    const aspect = 0.8;
    const rx = (x - cx) * aspect;
    const ry = y - neckY;
    const rotX = rx * cosA - ry * sinA;
    const rotY = rx * sinA + ry * cosA;
    x = cx + rotX / aspect + s.headX * 0.0065 * headWeight;
    y = neckY + rotY + s.headY * 0.0045 * headWeight;
  }

  // 3. Secondary hair S-wave physics (strictly outside the central face & torso core)
  const distFromCenter = Math.abs(u - cx);
  // Protect the entire central face (dist <= 0.115) from any hair wave distortion
  const outerHairMask = smoothstep(0.115, 0.21, distFromCenter) *
    smoothstep(0.08, 0.19, v) *
    (1 - smoothstep(0.47, 0.56, v));
  if (outerHairMask > 0.0001) {
    const hairProgress = clamp((v - 0.12) / 0.36, 0, 1);
    const p2 = hairProgress * hairProgress;
    const wave = Math.sin(s.timeSec * 2.1 - hairProgress * 3.4 + (u > cx ? 0.5 : 0)) * 0.0038 * p2;
    const hairDx = (s.hairSway1 * 0.0085 * hairProgress + s.hairSway2 * 0.011 * p2 + wave) * outerHairMask;
    const hairDy = Math.abs(s.hairSway2) * -0.0022 * p2 * outerHairMask;
    x += hairDx;
    y += hairDy;
  }

  // 4. Gentle skirt & sleeve-cuff pendulum sway (v in 0.33..0.55)
  const skirtMask = smoothstep(PET_ANATOMY.skirtTopY, 0.42, v) * (1 - smoothstep(0.51, 0.58, v));
  if (skirtMask > 0.0001) {
    const skirtProgress = clamp((v - PET_ANATOMY.skirtTopY) / 0.21, 0, 1);
    const flare = (u - cx) * Math.abs(s.skirtSway) * 0.018 * skirtProgress;
    x += (s.skirtSway * 0.011 * skirtProgress + flare) * skirtMask;
    y += -Math.abs(s.skirtSway) * 0.0018 * skirtProgress * skirtMask;
  }

  out.x = x;
  out.y = y;
  return out;
}
