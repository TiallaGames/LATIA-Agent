import { describe, expect, it } from "vitest";
import { normalizeUiIcon } from "../shared/ui-icon";

describe("ui icon settings", () => {
  it.each([
    ["latia-pink", "latia-pink"],
    ["latia-sun", "latia-sun"],
    ["classic", "latia-sun"],
    ["unknown", "latia-sun"],
    [undefined, "latia-sun"],
  ])("normalizes %s to %s", (input, expected) => {
    expect(normalizeUiIcon(input)).toBe(expected);
  });
});
