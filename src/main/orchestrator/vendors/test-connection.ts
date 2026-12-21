import { applyKimiRoute } from "../../../shared/kimi-routing";
import { getAdapterForConfig } from "./index";
import type { ChatVendorAdapter, TestConnectionResult, VendorConfig } from "./types";

type AdapterResolver = (config: VendorConfig) => ChatVendorAdapter;

/** Use the same config-aware adapter path as the Agent runtime. */
export async function testVendorConnection(
  config: VendorConfig,
  resolveAdapter: AdapterResolver = getAdapterForConfig,
): Promise<TestConnectionResult> {
  const resolved = applyKimiRoute(config);
  const adapter = resolveAdapter(resolved);
  console.log(
    `[Latia] test connection: provider=${resolved.provider} transport=${adapter.transport} model=${resolved.model}`,
  );
  const result = await adapter.testConnection(resolved);
  console.log("[Latia] test connection result:", JSON.stringify(result));
  return result;
}
