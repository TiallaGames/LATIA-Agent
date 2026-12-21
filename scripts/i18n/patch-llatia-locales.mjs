import { readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const i18nDir = path.join(root, "src/renderer/react/i18n");
const scriptDir = path.dirname(fileURLToPath(import.meta.url));

function merge(target, patch) {
  for (const [key, value] of Object.entries(patch)) {
    if (value && typeof value === "object" && !Array.isArray(value)) {
      target[key] = merge(target[key] && typeof target[key] === "object" ? target[key] : {}, value);
    } else {
      target[key] = value;
    }
  }
  return target;
}

for (const locale of ["zh-CN", "en", "ja-JP"]) {
  const file = path.join(i18nDir, `${locale}.json`);
  const data = JSON.parse(readFileSync(file, "utf8"));
  merge(data, JSON.parse(readFileSync(path.join(scriptDir, `llatia-${locale}.json`), "utf8")));
  merge(data, JSON.parse(readFileSync(path.join(scriptDir, `llatia-extra-${locale}.json`), "utf8")));
  writeFileSync(file, `${JSON.stringify(data, null, 2)}\n`);
}
