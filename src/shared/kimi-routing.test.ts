import { describe, expect, it } from "vitest";
import { applyKimiRoute, resolveKimiRoute } from "./kimi-routing";

describe("Kimi Coding / CN routing", () => {
  it("routes sk-kimi keys to the Coding anthropic endpoint", () => {
    expect(resolveKimiRoute({ provider: "Kimi（月之暗面）", apiKey: "sk-kimi-test", baseUrl: "https://api.moonshot.cn/v1" })).toMatchObject({
      kind: "coding",
      providerId: "kimi-coding",
      baseUrl: "https://api.kimi.com/coding/v1",
      transport: "openai",
      defaultModel: "k3.1-pro",
    });
  });

  it("routes Moonshot CN keys to kimi-coding-cn", () => {
    expect(resolveKimiRoute({ provider: "Kimi（月之暗面）", apiKey: "sk-ms-test", baseUrl: "https://api.moonshot.cn/v1" })).toMatchObject({
      kind: "cn",
      providerId: "kimi-coding-cn",
      baseUrl: "https://api.moonshot.cn/v1",
      transport: "openai",
    });
  });

  it("rewrites a Coding profile model name to the Coding catalog", () => {
    expect(applyKimiRoute({
      provider: "Kimi Coding",
      apiKey: "sk-kimi-test",
      baseUrl: "https://api.moonshot.cn/v1",
      model: "kimi-k3.1-pro",
    })).toMatchObject({
      baseUrl: "https://api.kimi.com/coding/v1",
      model: "k3.1-pro",
      explicitTransport: "openai",
    });
  });
});
