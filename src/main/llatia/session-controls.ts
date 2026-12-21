import type { BackendClient } from "./backend-client";
import { loadLlatiaBindings, saveLlatiaBindings } from "./bindings";
export async function sessionControls(
  backend: BackendClient,
  id: string,
  patch: Record<string, unknown> = {},
  authorized:()=>boolean=()=>true,
) {
  if(!authorized())throw Error("设备访问已结束");
  const store = await import("../chats/chats-store.js");
  const meta = (await store.listSessions()).find(
    (s) => s.id === id && !s.purpose,
  );
  if (!meta) throw Error("会话不存在");
  const { ensureLlatiaConversation } = await import("./workspace-session.js");
  const binding = await ensureLlatiaConversation(id, {
    title: meta.title,
    workspace: (await store.getWorkspaceBinding(id))?.workspaceRoot,
  });
  if (!binding) throw Error("会话尚未就绪");
  const catalog = (await backend.invoke("model.catalog", {
    sessionId: binding.sessionId,
  })) as {
    currentProvider: string;
    currentModel: string;
    reasoningEffort: string;
    providers: {
      id: string;
      models: {
        model: string;
        isCurrent: boolean;
        supportsReasoning: boolean;
        supportedReasoningEfforts?: string[];
        reasoningEffort: string;
      }[];
    }[];
  };
  const provider = catalog.providers.find(
    (p) => p.id === catalog.currentProvider,
  );
  const choice =
    provider?.models.find((m) => m.model === catalog.currentModel) ||
    catalog.providers.flatMap((p) => p.models).find((m) => m.isCurrent);
  const efforts = choice?.supportsReasoning
    ? choice.supportedReasoningEfforts?.length
      ? choice.supportedReasoningEfforts
      : ["none", "medium"]
    : [];
  if (
    patch.permission !== undefined &&
    !["inherit", "read-only", "manual", "auto", "full_access"].includes(
      String(patch.permission),
    )
  )
    throw Error("无效的会话权限");
  if (patch.effort !== undefined && !efforts.includes(String(patch.effort)))
    throw Error("模型不支持该推理强度");
  if(!authorized())throw Error("设备访问已结束");
  if (patch.effort !== undefined) {
    const selected=await backend.invoke("model.select", {
      providerId: catalog.currentProvider,
      model: catalog.currentModel,
      sessionId: binding.sessionId,
      effort: patch.effort,
    }) as {session?:{id?:string}};
    if(selected?.session?.id)binding.sessionId=selected.session.id;
    binding.effort = String(patch.effort);
  }
  if (patch.permission !== undefined) binding.permission=patch.permission as typeof binding.permission;
  if (patch.permission !== undefined || patch.effort !== undefined)
    await saveLlatiaBindings();
  return {
    controls: {
      permission: binding.permission || "inherit",
      effort:
        binding.effort || choice?.reasoningEffort || catalog.reasoningEffort,
      efforts,
      model: catalog.currentModel,
    },
  };
}
