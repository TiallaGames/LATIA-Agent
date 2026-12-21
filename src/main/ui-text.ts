import { getLocaleContext } from "./locale-context";
import { uiText as translate } from "../shared/ui-text";

export function uiText(key: string, vars?: Record<string, string | number>): string {
  return translate(key, getLocaleContext().uiLocale, vars);
}
