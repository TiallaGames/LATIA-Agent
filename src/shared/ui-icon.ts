export const UI_ICON_PRESETS = [
  { id: "latia-pink", label: "绮梦", fileName: "latia-pink.png", previewPath: "../icons/latia-pink.png" },
  { id: "latia-sun", label: "晴光", fileName: "latia-sun.png", previewPath: "../icons/latia-sun.png" },
] as const;

export type UiIcon = typeof UI_ICON_PRESETS[number]["id"];

export function normalizeUiIcon(value: unknown): UiIcon {
  return value === "latia-pink" ? "latia-pink" : "latia-sun";
}
