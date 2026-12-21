export type VoiceMode = "realtime" | "delayed" | "off";

/** Legacy auto-read keeps its previous synchronized behavior. */
export function resolveVoiceMode(settings?: { ttsVoiceMode?: unknown; ttsAutoRead?: boolean; ttsEngine?: string } | null): VoiceMode {
  if (!settings || (settings.ttsVoiceMode === undefined && settings.ttsAutoRead !== true)) return "off";
  if (settings?.ttsEngine === "off" || settings?.ttsAutoRead === false) return "off";
  return settings?.ttsVoiceMode === "delayed" || settings?.ttsVoiceMode === "off" ? settings.ttsVoiceMode : "realtime";
}
