import { expect, it, vi } from "vitest";
const state = vi.hoisted(() => ({ send: vi.fn(), isDestroyed: () => false }));
vi.mock("../windows/window-state", () => ({ reactChatWindow: { webContents: state } }));
import { executeDeviceCommand, completeDeviceCommand } from "./device-command";

it("rejects arbitrary operations and binds replies to the trusted workspace", async () => {
  expect(() => executeDeviceCommand("shell")).toThrow();
  const result = executeDeviceCommand("status");
  const message = state.send.mock.calls.at(-1)![1];
  completeDeviceCommand({} as Electron.WebContents, message.id, { forged: true });
  completeDeviceCommand(state as unknown as Electron.WebContents, message.id, { peers: [] });
  await expect(result).resolves.toEqual({ peers: [] });
});
it("does not retry timed out input, avoiding duplicate keystrokes", async () => {
  vi.useFakeTimers();
  try {
    const result = executeDeviceCommand("type", { peer: "test", text: "once" });
    const rejected = expect(result).rejects.toThrow(/not retried/);
    await vi.advanceTimersByTimeAsync(22000); await rejected;
  } finally { vi.useRealTimers(); }
});
