/** Detect a playable MIME type from the first bytes of a TTS payload. */
export function ttsAudioMime(bytes: Uint8Array, fallback: "wav" | "mp3" = "wav"): string {
  if (bytes.length >= 12 &&
      bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x46 &&
      bytes[8] === 0x57 && bytes[9] === 0x41 && bytes[10] === 0x56 && bytes[11] === 0x45) {
    return "audio/wav";
  }
  if (bytes.length >= 3 && bytes[0] === 0x49 && bytes[1] === 0x44 && bytes[2] === 0x33) {
    return "audio/mpeg";
  }
  if (bytes.length >= 2 && bytes[0] === 0xff && (bytes[1] & 0xe0) === 0xe0) {
    return "audio/mpeg";
  }
  return fallback === "mp3" ? "audio/mpeg" : "audio/wav";
}

export function ttsAudioMimeFromBase64(base64: string, fallback: "wav" | "mp3" = "wav"): string {
  const binary = atob(base64.slice(0, 24));
  const bytes = Uint8Array.from(binary, (character) => character.charCodeAt(0));
  return ttsAudioMime(bytes, fallback);
}
