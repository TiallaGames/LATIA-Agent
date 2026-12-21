/** Match the relay's 2000-character speech budget. Other work modes stay silent. */
export const CHAT_TTS_MAX_CHARS = 2000;

export function chatReplySupportsVoice(mode: string | undefined, text: string | undefined): boolean {
  if (mode !== "chat") return false;
  const spoken = (text ?? "").trim();
  if (!spoken) return false;
  return Array.from(spoken).length <= CHAT_TTS_MAX_CHARS;
}
