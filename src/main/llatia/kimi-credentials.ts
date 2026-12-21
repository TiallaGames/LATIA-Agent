import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { applyKimiRoute, resolveKimiRoute } from "../../shared/kimi-routing";
import { loadModelSettings, saveModelProfile } from "../settings/model-settings";

const KIMI_ENV_KEYS = ["KIMI_CODING_API_KEY", "KIMI_CN_API_KEY", "KIMI_API_KEY", "MOONSHOT_API_KEY"] as const;

function readEnv(filePath: string): Record<string, string> {
  if (!existsSync(filePath)) return {};
  const values: Record<string, string> = {};
  for (const line of readFileSync(filePath, "utf8").split(/\r?\n/)) {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("#")) continue;
    const index = trimmed.indexOf("=");
    if (index <= 0) continue;
    values[trimmed.slice(0, index)] = trimmed.slice(index + 1);
  }
  return values;
}

function writeEnvValue(filePath: string, key: string, value: string): void {
  mkdirSync(path.dirname(filePath), { recursive: true });
  const current = existsSync(filePath) ? readFileSync(filePath, "utf8") : "";
  // Model/account reads must not rewrite a file held by a running agent on Windows.
  if (current.split(/\r?\n/).some(line => line === `${key}=${value}`)) return;
  const lines = current ? current.split(/\r?\n/) : [];
  const next = lines.filter((line) => !line.startsWith(`${key}=`));
  if (next.length && next[next.length - 1] !== "") next.push("");
  next.push(`${key}=${value}`);
  writeFileSync(filePath, `${next.filter((line, index, all) => line || index < all.length - 1).join("\n")}\n`, "utf8");
}

function hasKimiCredential(env: Record<string, string>): boolean {
  return KIMI_ENV_KEYS.some((key) => Boolean(env[key]?.trim()));
}

export function kimiAgentHome(): string {
  return process.env.LLATIA_AGENT_HOME ?? path.join(process.env.APPDATA ?? "", "LATIA-Agent", "agent");
}

export function importLegacyKimiCredentials(agentHome = kimiAgentHome()): boolean {
  const targetEnvPath = path.join(agentHome, ".env");
  const current = readEnv(targetEnvPath);
  if (hasKimiCredential(current)) return false;

  const legacyHome = path.join(process.env.APPDATA ?? "", "LLATIA", "AgentHome");
  const legacy = readEnv(path.join(legacyHome, ".env"));
  let imported = false;
  for (const key of KIMI_ENV_KEYS) {
    const value = legacy[key]?.trim();
    if (!value) continue;
    writeEnvValue(targetEnvPath, key, value);
    imported = true;
  }
  return imported;
}

export function syncKimiProfileCredential(profile: { provider?: string; baseUrl?: string; apiKey?: string; model?: string }): void {
  const route = resolveKimiRoute(profile);
  const secret = profile.apiKey?.trim();
  if (!route || !secret) return;
  writeEnvValue(path.join(kimiAgentHome(), ".env"), route.envKey, secret);
}

export function syncSavedKimiProfiles(): void {
  const settings = loadModelSettings();
  for (const profile of settings.modelProfiles ?? []) {
    if (!profile.apiKey?.trim()) continue;
    const route = resolveKimiRoute(profile);
    if (!route) continue;
    const next = applyKimiRoute(profile);
    if (next.baseUrl !== profile.baseUrl || next.model !== profile.model || next.explicitTransport !== profile.explicitTransport) {
      saveModelProfile({ ...profile, ...next });
    }
    syncKimiProfileCredential(next);
  }
}

export function ensureKimiCredentials(): void {
  importLegacyKimiCredentials();
  syncSavedKimiProfiles();
}
