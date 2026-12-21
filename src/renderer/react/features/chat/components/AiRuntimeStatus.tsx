import { useEffect, useState } from "react";
import { Button, Modal } from "antd";
import type { AiRuntimeStatus as AiRuntimeStatusValue } from "../../../../../shared/ai-runtime-status";
import type { LlatiaDiscoveredModel, LlatiaLocalModelStatus } from "../../../../../shared/llatia";
import { useTranslation } from "../../../i18n";

const POLL_MS = 3000;

function statusKey(status: AiRuntimeStatusValue): string {
  return `chatPage.aiRuntime.${status.kind}.${status.state}`;
}

function llatiaApi() {
  return (window as typeof window & {
    llatia?: {
      connect?: () => Promise<unknown>;
      invoke<T = unknown>(method: string, params?: Record<string, unknown>): Promise<T>;
    };
  }).llatia;
}

export function AiRuntimeStatus() {
  const { t } = useTranslation();
  const [status, setStatus] = useState<AiRuntimeStatusValue>({ kind: "cloud", state: "connecting" });
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [local, setLocal] = useState<LlatiaLocalModelStatus | null>(null);
  const [models, setModels] = useState<LlatiaDiscoveredModel[]>([]);

  const refreshStatus = () => {
    const modelConfig = (window as typeof window & {
      modelConfig?: {
        getRuntimeStatus?: () => Promise<AiRuntimeStatusValue>;
      };
    }).modelConfig;
    if (!modelConfig?.getRuntimeStatus) {
      setStatus({ kind: "cloud", state: "failed", detail: "status unavailable" });
      return Promise.resolve();
    }
    return modelConfig.getRuntimeStatus().then(setStatus).catch((caught) => {
      setStatus({ kind: "cloud", state: "failed", detail: caught instanceof Error ? caught.message : String(caught) });
    });
  };

  const refreshDialog = async () => {
    const api = llatiaApi();
    if (!api?.invoke) {
      setModels([]);
      setLocal(null);
      return;
    }
    await api.connect?.();
    const [nextLocal, discovered] = await Promise.all([
      api.invoke<LlatiaLocalModelStatus>("model.local.status"),
      api.invoke<{ models: LlatiaDiscoveredModel[] }>("model.local.discover").catch(() => ({ models: [] })),
    ]);
    setLocal(nextLocal);
    setModels(Array.isArray(discovered.models) ? discovered.models : []);
  };

  useEffect(() => {
    const modelConfig = (window as typeof window & {
      modelConfig?: {
        getRuntimeStatus?: () => Promise<AiRuntimeStatusValue>;
        onChanged?: (callback: () => void) => () => void;
      };
    }).modelConfig;
    if (!modelConfig?.getRuntimeStatus) {
      setStatus({ kind: "cloud", state: "failed", detail: "status unavailable" });
      return;
    }
    let active = true;
    const refresh = () => {
      void modelConfig.getRuntimeStatus?.().then((next) => {
        if (active) setStatus(next);
      }).catch((caught) => {
        if (active) setStatus({ kind: "cloud", state: "failed", detail: caught instanceof Error ? caught.message : String(caught) });
      });
    };
    refresh();
    const timer = window.setInterval(refresh, POLL_MS);
    const off = modelConfig.onChanged?.(refresh);
    return () => {
      active = false;
      window.clearInterval(timer);
      off?.();
    };
  }, []);

  const label = t(statusKey(status));

  async function runAction(action: () => Promise<void>) {
    if (busy) return;
    setBusy(true);
    setError("");
    try {
      await action();
      await Promise.all([refreshDialog(), refreshStatus()]);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : t("chatPage.aiRuntime.actionFailed"));
    } finally {
      setBusy(false);
    }
  }

  async function loadModel(path: string) {
    const api = llatiaApi();
    if (!api?.invoke) throw new Error(t("chatPage.aiRuntime.actionFailed"));
    await api.connect?.();
    await api.invoke("model.local.load", {
      path,
      context: local?.contextLength ?? 32768,
      gpuLayers: local?.gpuLayers ?? 999,
      moeCpuLayers: local?.moeCpuLayers ?? 0,
      flashAttention: local?.flashAttention ?? true,
      kCacheQuant: local?.kCacheQuant ?? "q8_0",
      vCacheQuant: local?.vCacheQuant ?? "q8_0",
    });
    await api.invoke("model.select", { providerId: "custom:local-llama", model: "local" });
  }

  return (
    <>
      <button
        type="button"
        className={`cy-ai-runtime-status is-${status.state}`}
        title={status.detail || label}
        aria-haspopup="dialog"
        onClick={() => {
          setOpen(true);
          setError("");
          void refreshDialog().catch((caught) => {
            setError(caught instanceof Error ? caught.message : t("chatPage.aiRuntime.actionFailed"));
          });
        }}
      >
        <i className="cy-ai-runtime-status__dot" aria-hidden="true" />
        <span>{label}</span>
      </button>
      <Modal
        open={open}
        title={t("chatPage.aiRuntime.dialogTitle")}
        footer={null}
        onCancel={() => setOpen(false)}
        destroyOnHidden
      >
        <p className="cy-ai-runtime-dialog__hint">{t("chatPage.aiRuntime.dialogHint")}</p>
        <div className="cy-ai-runtime-dialog__status">
          <span>{label}</span>
          {local?.modelName && <small>{local.modelName}</small>}
        </div>
        {error && <p className="cy-ai-runtime-dialog__error">{error}</p>}
        <div className="cy-ai-runtime-dialog__toolbar">
          <Button size="small" onClick={() => void refreshDialog().catch((caught) => setError(String(caught)))}>
            {t("chatPage.aiRuntime.refresh")}
          </Button>
          <Button
            size="small"
            danger
            disabled={busy || status.state === "unloaded"}
            loading={busy}
            onClick={() => void runAction(async () => {
              const api = llatiaApi();
              if (!api?.invoke) throw new Error(t("chatPage.aiRuntime.actionFailed"));
              await api.invoke("model.local.unload");
            })}
          >
            {t("chatPage.aiRuntime.unload")}
          </Button>
        </div>
        <div className="cy-ai-runtime-dialog__list">
          {models.length === 0 ? (
            <p className="cy-ai-runtime-dialog__empty">{t("chatPage.aiRuntime.empty")}</p>
          ) : models.map((item) => (
            <div key={item.path} className={`cy-ai-runtime-dialog__item${item.isLoaded ? " is-loaded" : ""}`}>
              <div>
                <strong>{item.name}</strong>
                <small title={item.path}>{item.directory}</small>
              </div>
              <Button
                size="small"
                type="primary"
                disabled={busy}
                loading={busy}
                onClick={() => void runAction(() => loadModel(item.path))}
              >
                {item.isLoaded ? t("chatPage.aiRuntime.reload") : t("chatPage.aiRuntime.load")}
              </Button>
            </div>
          ))}
        </div>
      </Modal>
    </>
  );
}
