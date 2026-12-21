import { describe, expect, it } from "vitest";
import { evalPetVertex, PET_ANATOMY, PetMotionController } from "./live-motion";

describe("PetMotionController & evalPetVertex", () => {
  it("keeps feet firmly anchored at the bottom while upper body and hair animate smoothly", () => {
    const ctrl = new PetMotionController(0);
    ctrl.setLookTarget(1.5, -0.8);
    let state = ctrl.step(1 / 60, 16);
    for (let i = 1; i <= 90; i++) {
      state = ctrl.step(1 / 60, i * 16);
    }

    const foot = evalPetVertex(0.5, PET_ANATOMY.feetAnchorY, state, { x: 0, y: 0 });
    expect(Math.abs(foot.x - 0.5)).toBeLessThan(1e-4);
    expect(Math.abs(foot.y - PET_ANATOMY.feetAnchorY)).toBeLessThan(1e-4);

    // Outer hair must visibly sway while staying finite and bounded
    const hair = evalPetVertex(0.24, 0.36, state, { x: 0, y: 0 });
    expect(Number.isFinite(hair.x)).toBe(true);
    expect(Number.isFinite(hair.y)).toBe(true);
    expect(Math.abs(hair.x - 0.24)).toBeGreaterThan(0.0005);
    expect(Math.abs(hair.x - 0.24)).toBeLessThan(0.04);
  });

  it("moves the central face region strictly as a rigid body (zero expression distortion)", () => {
    const ctrl = new PetMotionController(0);
    ctrl.setLookTarget(1.0, 0.6);
    let state = ctrl.step(1 / 60, 16);
    for (let i = 1; i <= 60; i++) {
      state = ctrl.step(1 / 60, i * 16);
    }

    // Two eye points inside the face core (v = 0.145, u = 0.45 and 0.55)
    const pL0 = { x: 0.45, y: 0.145 };
    const pR0 = { x: 0.55, y: 0.145 };
    const pM0 = { x: 0.50, y: 0.175 };

    const pL = evalPetVertex(pL0.x, pL0.y, state, { x: 0, y: 0 });
    const pR = evalPetVertex(pR0.x, pR0.y, state, { x: 0, y: 0 });
    const pM = evalPetVertex(pM0.x, pM0.y, state, { x: 0, y: 0 });

    const aspect = 0.8;
    const dist = (a: { x: number; y: number }, b: { x: number; y: number }) =>
      Math.hypot((a.x - b.x) * aspect, a.y - b.y);

    const eyeSpanBefore = dist(pL0, pR0);
    const eyeSpanAfter = dist(pL, pR);
    const eyeToMouthBefore = dist(pL0, pM0);
    const eyeToMouthAfter = dist(pL, pM);

    // Rigid preservation within <0.2%
    expect(Math.abs(eyeSpanAfter - eyeSpanBefore) / eyeSpanBefore).toBeLessThan(0.002);
    expect(Math.abs(eyeToMouthAfter - eyeToMouthBefore) / eyeToMouthBefore).toBeLessThan(0.002);
  });

  it("produces smooth blink transitions using only existing frames 0..3", () => {
    const ctrl = new PetMotionController(0);
    const seenFrames = new Set<number>();
    let sawSmoothBlend = false;

    for (let ms = 0; ms <= 8000; ms += 16) {
      const s = ctrl.step(0.016, ms);
      seenFrames.add(s.frameA);
      seenFrames.add(s.frameB);
      expect(s.frameA).toBeGreaterThanOrEqual(0);
      expect(s.frameA).toBeLessThanOrEqual(3);
      expect(s.frameB).toBeGreaterThanOrEqual(0);
      expect(s.frameB).toBeLessThanOrEqual(3);
      expect(s.frameBlend).toBeGreaterThanOrEqual(0);
      expect(s.frameBlend).toBeLessThanOrEqual(1);
      if (s.frameBlend > 0.05 && s.frameBlend < 0.95) sawSmoothBlend = true;
    }

    expect(seenFrames.has(0)).toBe(true);
    expect(seenFrames.has(2)).toBe(true);
    expect(sawSmoothBlend).toBe(true);
  });

  it("remains stable under large frame delta spikes and drag impulses", () => {
    const ctrl = new PetMotionController(0);
    ctrl.addDragVelocity(500);
    ctrl.setSpeaking(1200, 100);
    const s = ctrl.step(5.0, 5100); // huge tab-switch dt spike
    expect(Number.isFinite(s.headX)).toBe(true);
    expect(Number.isFinite(s.hairSway2)).toBe(true);
    expect(Math.abs(s.headRoll)).toBeLessThan(0.12);
  });
});
