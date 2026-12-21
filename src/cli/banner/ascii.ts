/**
 * ANSI Shadow rendering of "LATIA". Six lines, monospace-only.
 * Committed verbatim so the banner is byte-for-byte deterministic across releases.
 */
export const LATIA_LOGO = [
  "██╗      █████╗ ████████╗██╗ █████╗ ",
  "██║     ██╔══██╗╚══██╔══╝██║██╔══██╗",
  "██║     ███████║   ██║   ██║███████║",
  "██║     ██╔══██║   ██║   ██║██╔══██║",
  "███████╗██║  ██║   ██║   ██║██║  ██║",
  "╚══════╝╚═╝  ╚═╝   ╚═╝   ╚═╝╚═╝  ╚═╝",
] as const;

export const LATIA_LOGO_TEXT = LATIA_LOGO.join("\n");
