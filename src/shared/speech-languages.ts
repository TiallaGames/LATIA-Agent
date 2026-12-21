export type SpeechLanguage = "all_zh" | "all_ja" | "all_ko" | "en";
export interface SpeechSegment {
  text: string;
  language: SpeechLanguage;
}
function language(text: string, fallback: SpeechLanguage): SpeechLanguage {
  if (/[\u3040-\u30ff\uff66-\uff9f]/u.test(text)) return "all_ja";
  if (/[\u3400-\u9fff]/u.test(text)) return "all_zh";
  if (/[\uac00-\ud7af]/u.test(text)) return "all_ko";
  if (/[A-Za-z]/.test(text)) return "en";
  return fallback;
}
/** Punctuation provides the context boundary; Japanese Kanji stay with their kana. */
export function splitSpeechLanguages(
  text: string,
  fallback: SpeechLanguage = "all_zh",
): SpeechSegment[] {
  const clauses: string[] = [];
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    const decimal =
      /\d/.test(text[i - 1] ?? "") && /\d/.test(text[i + 1] ?? "");
    const boundary =
      /[。！？!?，,、；;：:\n]/.test(ch) &&
      !decimal &&
      text.slice(i, i + 3) !== "://";
    const period =
      ch === "." &&
      !decimal &&
      (i + 1 === text.length || /\s/.test(text[i + 1]));
    if (boundary || period) {
      clauses.push(text.slice(start, i + 1));
      start = i + 1;
    }
  }
  if (start < text.length) clauses.push(text.slice(start));
  const result: SpeechSegment[] = [];
  let pending = "";
  for (const clause of clauses) {
    const base = language(clause, result.at(-1)?.language ?? fallback);
    let cursor = 0;
    const pieces: SpeechSegment[] = [];
    const latin =
      /https?:\/\/[^\s，。！？!?；;]+|[A-Za-z][A-Za-z0-9]*(?:(?:['’-][A-Za-z0-9]+)|(?:[ \t]+[A-Za-z][A-Za-z0-9]*))*/g;
    for (const match of clause.matchAll(latin)) {
      const at = match.index!;
      if (at > cursor)
        pieces.push({ text: clause.slice(cursor, at), language: base });
      pieces.push({ text: match[0], language: "en" });
      cursor = at + match[0].length;
    }
    if (cursor < clause.length)
      pieces.push({ text: clause.slice(cursor), language: base });
    for (const piece of pieces) {
      if (
        !/[A-Za-z\u3400-\u9fff\u3040-\u30ff\uff66-\uff9f\uac00-\ud7af]/u.test(
          piece.text,
        )
      ) {
        if (result.length) result[result.length - 1].text += piece.text;
        else pending += piece.text;
        continue;
      }
      const value = pending + piece.text;
      pending = "";
      if (result.at(-1)?.language === piece.language)
        result[result.length - 1].text += value;
      else result.push({ text: value, language: piece.language });
    }
  }
  if (pending) result.push({ text: pending, language: fallback });
  return result;
}
