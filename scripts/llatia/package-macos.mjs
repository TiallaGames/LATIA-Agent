import { existsSync } from "node:fs";
import os from "node:os";
import { spawnSync } from "node:child_process";
import { createRequire } from "node:module";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const identity = process.env.CSC_NAME?.trim();
const importedCertificate = Boolean(process.env.CSC_LINK?.trim());
const localIdentity = !identity && !importedCertificate && existsSync(path.join(os.homedir(), ".local/share/TIALLA/CodeSigning/local-identity.json"));
const certificateSigning = Boolean(identity && identity !== "-") || importedCertificate || localIdentity;
// Respect a stable identity when supplied. Only local builds without a certificate
// fall back to ad-hoc signing; never silently create an unsigned Apple Silicon app.
const signing = identity ? [`--config.mac.identity=${identity}`]
  : importedCertificate ? [] : localIdentity
    ? ["--config.mac.identity=-", "--config.mac.sign=scripts/llatia/sign-macos-local.cjs"]
    : ["--config.mac.identity=-"];
if (process.argv.includes("--print-signing-mode")) {
  console.log(localIdentity ? "local-certificate" : certificateSigning ? "certificate" : "ad-hoc");
} else {
  if (process.platform !== "darwin") throw new Error("Build macOS packages on macOS.");
  console.log(certificateSigning
    ? "Using the configured signing certificate. Reuse this identity for future updates."
    : "No certificate configured: using local ad-hoc signing. Updates may require Keychain confirmation.");
  const builder = createRequire(import.meta.url).resolve("electron-builder/cli.js");
  const result = spawnSync(process.execPath, [builder, "--config", "electron-builder.mac.yml", "--mac", "--arm64", "--dir", ...signing], {
    cwd: root, stdio: "inherit",
  });
  if (result.error) throw result.error;
  process.exitCode = result.status ?? 1;
}
