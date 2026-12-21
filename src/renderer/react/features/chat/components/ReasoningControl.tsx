import { useTranslation } from "../../../i18n";
import { isLlatiaLocalProfile,isLlatiaCloudProfile } from "../../../../../shared/llatia";
import { Popover, Segmented } from "antd";
import { useLayoutEffect, useRef, useState } from "react";
import {
  computeReasoningDropdown,
  type ReasoningDropdownItem,
  type ReasoningDropdownView,
} from "../../../../lib/reasoning-dropdown";
import { GEMINI_LEGACY_FLASH_CUTOVER_UTC, type ReasoningEffort, type ReasoningPreference } from "../../../../../shared/reasoning";
import { resolveConfiguredReasoningCapability, type ManualReasoningConfig } from "../../../../../shared/manual-reasoning";
import { ReasoningEffortSlider } from "./ReasoningEffortSlider";
import thinkingIconUrl from "../../../assets/status-moods/思考强度.png?url";

interface ReasoningState {
  providerKey: string;
  providerId: string;
  model: string;
  reasoningModel?: string;
  preference?: ReasoningPreference;
  thinkingOverride?: -1 | 0 | 1;
  /** 当前档案解析出的协议（PRO 档仅 Responses 协议显示） */
  transport?: "openai" | "anthropic" | "responses";
  manualReasoning?: ManualReasoningConfig;
  /** 主进程实际解析到的档案 id（会话绑定 / 欢迎页待定 / 默认档案），SET 时原样回传保证读写对称 */
  modelProfileId?: string | null;
}

interface ChatReasoningApi {
  getReasoningState: (payload?: { sessionId?: string; modelProfileId?: string }) => Promise<ReasoningState>;
  setReasoning: (payload: { sessionId?: string; modelProfileId?: string | null; providerKey: string; preference: ReasoningPreference }) => Promise<void>;
}

function reasoningApi(): ChatReasoningApi | undefined {
  return (window as typeof window & { chat?: ChatReasoningApi }).chat;
}

function preferenceKey(preference: ReasoningPreference): string {
  if (preference.proMode) return `${preference.mode}::pro`;
  return `${preference.mode}:${preference.effort ?? ""}:${preference.proMode ? "pro" : ""}`;
}

function preferenceLabel(preference: ReasoningPreference): string {
  if (preference.mode === "auto") return "不可调";
  if (preference.mode === "off") return "off";
  if (preference.proMode) return "PRO";
  return preference.effort ?? "on";
}

function mergeIndependentReasoningSettings(
  selected: ReasoningPreference,
  active: ReasoningPreference | undefined,
  defaultEffort: ReasoningEffort | undefined,
): ReasoningPreference {
  if (selected.proMode) {
    const effort = active?.effort ?? defaultEffort;
    return {
      mode: "on",
      ...(effort ? { effort } : {}),
      ...(!active?.proMode ? { proMode: true } : {}),
    };
  }

  if (selected.mode === "on" && active?.proMode) {
    return { ...selected, proMode: true };
  }

  return selected;
}

function ChevronIcon() {
  return <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m7 10 5 5 5-5" /></svg>;
}

function ProviderReasoningControl({ sessionId, modelProfileId, model }: { sessionId?: string; modelProfileId?: string; model?: string }) {
  const { t } = useTranslation();
  const [providerKey, setProviderKey] = useState("");
  const [runtimeProfile,setRuntimeProfile]=useState(false);
  const [resolvedProfileId, setResolvedProfileId] = useState<string | null>(null);
  const [defaultEffort, setDefaultEffort] = useState<ReasoningEffort>();
  const [view, setView] = useState<ReasoningDropdownView>();
  const [open, setOpen] = useState(false);
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);

  const refreshScope = useRef<{ refresh: () => Promise<void> } | null>(null);

  useLayoutEffect(() => {
    let active = true;
    let latestRequest = 0;
    let loadedModel: string | undefined;
    let refreshFailed = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let observedAfterCutover = Date.now() >= GEMINI_LEGACY_FLASH_CUTOVER_UTC;

    async function refresh() {
      const api = reasoningApi();
      if (!active || !api) return;
      const request = ++latestRequest;
      try {
        const state = await api.getReasoningState({ sessionId, modelProfileId });
        // 不让上一个会话或迟到的切换前响应覆盖新视图。
        if (!active || request !== latestRequest) return;
        refreshFailed = false;
        loadedModel = state.model;
        setProviderKey(state.providerKey);
        setResolvedProfileId(state.modelProfileId ?? null);
        setRuntimeProfile(isLlatiaLocalProfile(state.modelProfileId??undefined)||isLlatiaCloudProfile(state.modelProfileId??undefined)||state.model==="local"||state.model==="llatia");
        const reasoningModel = state.reasoningModel ?? state.model;
        setDefaultEffort(resolveConfiguredReasoningCapability(state.providerId, reasoningModel, state.manualReasoning).defaultEffort);
        setView(computeReasoningDropdown(state.providerId, reasoningModel, state.preference, state.thinkingOverride, state.transport, state.manualReasoning));
      } catch {
        if (active && request === latestRequest) {
          refreshFailed = true;
          setView(undefined);
        }
      }
    }

    function checkCutover() {
      clearTimeout(timer);
      const now = Date.now();
      const afterCutover = now >= GEMINI_LEGACY_FLASH_CUTOVER_UTC;
      if (afterCutover !== observedAfterCutover) {
        observedAfterCutover = afterCutover;
        if (loadedModel === "gemini-2.5-flash" || model === "gemini-2.5-flash") setView(undefined);
        // 主进程决定是否属于官方端点；只刷新有效视图，不保存偏好。
        void refresh();
      } else if (refreshFailed) {
        // 切换时 IPC 暂时失败，下次获得焦点时重试。
        void refresh();
      }
      if (!afterCutover) {
        // 限制重新检查的间隔；系统休眠或时钟跳变即使没有焦点事件也能恢复。
        timer = setTimeout(checkCutover, Math.min(GEMINI_LEGACY_FLASH_CUTOVER_UTC - now, 60_000));
      }
    }

    const scope = { refresh };
    refreshScope.current = scope;
    setView(undefined);
    setProviderKey("");
    setSaving(false);
    setSaveError(null);
    void refresh();
    checkCutover();
    window.addEventListener("focus", checkCutover);
    document.addEventListener("visibilitychange", checkCutover);
    return () => {
      active = false;
      clearTimeout(timer);
      window.removeEventListener("focus", checkCutover);
      document.removeEventListener("visibilitychange", checkCutover);
      refreshScope.current = null;
    };
  }, [sessionId, modelProfileId, model]);

  const label = `thinking · ${view ? (view.disabled ? view.statusText : preferenceLabel(view.activePreference)) : t("common.loading")}`;
  const sliderItems = view?.items.filter((item) => item.preference.mode === "off"
    || (item.preference.mode === "on" && !item.preference.proMode)) ?? [];
  const auxiliaryItems = view?.items.filter((item) => item.preference.proMode) ?? [];

  async function select(item: ReasoningDropdownItem): Promise<boolean> {
    const api = reasoningApi();
    const scope = refreshScope.current;
    if (item.disabled || !api || !scope || !providerKey || saving) return false;
    setSaving(true);
    setSaveError(null);
    try {
      const preference = mergeIndependentReasoningSettings(item.preference, view?.activePreference, defaultEffort);
      await api.setReasoning({ sessionId, modelProfileId: resolvedProfileId, providerKey, preference });
      await scope.refresh();
      return true;
    } catch (error) {
      if (refreshScope.current === scope) setSaveError(error instanceof Error ? error.message : String(error));
      return false;
    } finally {
      if (refreshScope.current === scope) setSaving(false);
    }
  }

  if(runtimeProfile)return <RuntimeReasoningControl sessionId={sessionId} modelProfileId={resolvedProfileId??undefined} model={model}/>;

  const panel = (
    <div className="cy-reasoning-panel">
      <strong>thinking intensity</strong>
      <span>available levels for the current model</span>
      {sliderItems.length >= 2 && view ? (
        <>
          <ReasoningEffortSlider
            options={sliderItems}
            activePreference={view.activePreference}
            defaultEffort={defaultEffort}
            active={open}
            busy={saving || view.disabled}
            onSelect={select}
          />
          {auxiliaryItems.length > 0 && (
            <div className="cy-reasoning-panel__auxiliary">
              {auxiliaryItems.map((item) => (
                <button
                  key={preferenceKey(item.preference)}
                  type="button"
                  className={preferenceKey(view.activePreference) === preferenceKey(item.preference) ? "is-active" : undefined}
                  disabled={saving || item.disabled}
                  onClick={() => void select(item)}
                >
                  {item.label}
                </button>
              ))}
            </div>
          )}
        </>
      ) : (
        <Segmented
          block
          size="small"
          disabled={!view || view.disabled || saving}
          value={view ? preferenceKey(view.activePreference) : "loading"}
          options={view ? view.items.map((item) => ({
            label: item.label,
            value: preferenceKey(item.preference),
            disabled: item.disabled,
          })) : [{ label: t("common.loading"), value: "loading", disabled: true }]}
          onChange={(value) => {
            const item = view?.items.find((candidate) => preferenceKey(candidate.preference) === value);
            if (item) void select(item);
          }}
        />
      )}
      {saveError && <div className="cy-reasoning-panel__error" role="alert">{saveError}</div>}
    </div>
  );

  return (
    <Popover
      content={panel}
      trigger="click"
      placement="topRight"
      open={open}
      onOpenChange={(nextOpen) => {
        setOpen(nextOpen);
        if (nextOpen) void refreshScope.current?.refresh();
      }}
      rootClassName="cy-composer-menu-popover cy-reasoning-popover"
    >
      <button type="button" className="cy-composer__agent-button cy-reasoning-control" disabled={!view || view.disabled}>
        <img className="cy-reasoning-icon" src={thinkingIconUrl} alt="" />
        <span>{label}</span>
        <ChevronIcon />
      </button>
    </Popover>
  );
}

export function ReasoningControl(props: {
  sessionId?: string;
  modelProfileId?: string;
  model?: string;
}) {
  return isLlatiaLocalProfile(props.modelProfileId) ||
    isLlatiaCloudProfile(props.modelProfileId) ||
    props.model === "local" ? (
    <RuntimeReasoningControl {...props} />
  ) : (
    <ProviderReasoningControl {...props} />
  );
}
function RuntimeReasoningControl({
  sessionId,
  modelProfileId,
  model,
}: {
  sessionId?: string;
  modelProfileId?: string;
  model?: string;
}) {
  const { t } = useTranslation();
  const [state, set] = useState<{
    effort: string;
    efforts: string[];
    model: string;
    provider?: string;
  }>();
  const [open, setOpen] = useState(false),
    [busy, wait] = useState(false),
    [error, fail] = useState("");
  const scope = useRef(0);
  async function refresh() {
    const v = ++scope.current;
    try {
      if (sessionId) {
        const r = await window.llatia?.devices?.("conversationControls", {
          session: sessionId,
        });
        if (v === scope.current && r?.controls) set(r.controls);
      } else {
        const r = await window.llatia?.invoke<any>("model.catalog", {});
        const m = r?.providers
          ?.flatMap((p: any) => p.models)
          .find((m: any) => m.isCurrent);
        if (v === scope.current && m)
          set({
            effort: m.reasoningEffort,
            efforts: m.supportedReasoningEfforts || [],
            model: m.model,
            provider: m.providerId,
          });
      }
      if (v === scope.current) fail("");
    } catch {
      if (v === scope.current) fail("推理设置暂不可用");
    }
  }
  useLayoutEffect(() => {
    void refresh();
    const timer = setInterval(() => {
      if (!document.hidden) void refresh();
    }, 10000);
    return () => {
      scope.current++;
      clearInterval(timer);
    };
  }, [sessionId, modelProfileId, model]);
  async function save(effort: string) {
    if (busy) return;
    wait(true);
    scope.current++;
    try {
      if (sessionId)
        await window.llatia?.devices?.("conversationControls", {
          session: sessionId,
          effort,
        });
      else
        await window.llatia?.invoke("model.select", {
          providerId: state?.provider,
          model: state?.model,
          effort,
        });
      await refresh();
    } catch (e) {
      fail(e instanceof Error ? e.message : "设置失败");
    } finally {
      wait(false);
    }
  }
  const label = !state ? t("common.loading") : state.efforts.length
    ? state.effort === "none"
      ? "off"
      : state.effort
    : "不可调";
  return (
    <Popover
      trigger="click"
      placement="topRight"
      open={open}
      onOpenChange={(v) => {
        setOpen(v);
        if (v) void refresh();
      }}
      rootClassName="cy-composer-menu-popover cy-reasoning-popover"
      content={
        <div className="cy-reasoning-panel">
          <strong>thinking intensity</strong>
          <span>available levels for the current model</span>
          <Segmented
            block
            disabled={busy}
            value={state?.effort}
            options={(state?.efforts || []).map((value) => ({
              value,
              label: value === "none" ? "off" : value,
            }))}
            onChange={(v) => void save(String(v))}
          />
          {error && (
            <div role="alert" className="cy-reasoning-panel__error">
              {error}
            </div>
          )}
        </div>
      }
    >
      <button
        type="button"
        className="cy-composer__agent-button cy-reasoning-control"
        disabled={!state?.efforts.length}
      >
        <img className="cy-reasoning-icon" src={thinkingIconUrl} alt="" />
        <span>thinking · {label}</span>
        <ChevronIcon />
      </button>
    </Popover>
  );
}
