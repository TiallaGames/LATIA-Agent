export type KimiRouteKind = "coding" | "cn" | "international";

export interface KimiRoute {
  kind: KimiRouteKind;
  providerId: "kimi-coding" | "kimi-coding-cn";
  envKey: "KIMI_CODING_API_KEY" | "KIMI_CN_API_KEY" | "KIMI_API_KEY";
  baseUrl: string;
  transport: "anthropic" | "openai";
  defaultModel: string;
  models: string[];
}

const CODING_MODELS = ["k3.1-pro", "k3.1-pro-highspeed", "k3", "k3-256k", "kimi-for-coding", "kimi-for-coding-highspeed"];
const PUBLIC_MODELS = ["kimi-k3.1-pro", "kimi-k3.1-pro-highspeed", "kimi-k3", "kimi-k2.7-code", "kimi-k2.6", "kimi-k2.5"];

export function isKimiCodingKey(apiKey: string | undefined): boolean {
  return Boolean(apiKey?.trim().startsWith("sk-kimi-"));
}

export function isKimiProviderName(provider: string | undefined): boolean {
  const value = provider?.trim().toLowerCase() ?? "";
  return value.includes("kimi") || value.includes("moonshot") || value.includes("月之暗面");
}

export function resolveKimiRoute(input: {
  apiKey?: string;
  baseUrl?: string;
  provider?: string;
}): KimiRoute | null {
  if (!isKimiProviderName(input.provider) && !isKimiCodingKey(input.apiKey) && !/moonshot|kimi\.com/i.test(input.baseUrl ?? "")) {
    return null;
  }

  if (isKimiCodingKey(input.apiKey) || /api\.kimi\.com\/coding/i.test(input.baseUrl ?? "") || /coding/i.test(input.provider ?? "")) {
    return {
      kind: "coding",
      providerId: "kimi-coding",
      envKey: "KIMI_CODING_API_KEY",
      baseUrl: "https://api.kimi.com/coding/v1",
      transport: "openai",
      defaultModel: "k3.1-pro",
      models: CODING_MODELS,
    };
  }

  if (/api\.moonshot\.ai/i.test(input.baseUrl ?? "") || /international|国际/i.test(input.provider ?? "")) {
    return {
      kind: "international",
      providerId: "kimi-coding",
      envKey: "KIMI_API_KEY",
      baseUrl: "https://api.moonshot.ai/v1",
      transport: "openai",
      defaultModel: "kimi-k3.1-pro",
      models: PUBLIC_MODELS,
    };
  }

  return {
    kind: "cn",
    providerId: "kimi-coding-cn",
    envKey: "KIMI_CN_API_KEY",
    baseUrl: "https://api.moonshot.cn/v1",
    transport: "openai",
    defaultModel: "kimi-k3.1-pro",
    models: PUBLIC_MODELS,
  };
}

export function applyKimiRoute<T extends { provider?: string; baseUrl?: string; model?: string; apiKey?: string; explicitTransport?: string; models?: string[] }>(profile: T): T {
  const route = resolveKimiRoute(profile);
  if (!route) return profile;
  const model = profile.model && route.models.includes(profile.model)
    ? profile.model
    : route.kind === "coding" && profile.model?.startsWith("kimi-")
      ? profile.model.replace(/^kimi-/, "")
      : route.defaultModel;
  return {
    ...profile,
    baseUrl: route.baseUrl,
    model,
    models: route.models,
    explicitTransport: route.transport,
  };
}
