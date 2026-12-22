import { DesktopAiUsage } from "../chat/components/DesktopAiUsage";
import { DevicePanel } from "./DevicePanel";
import { useEffect, useState, type ReactNode } from "react";
import { Alert, Button, Collapse, Input, InputNumber, Select, Space, Spin, Tag } from "antd";
import { Brain, Cloud, Cpu, Eye, Link, Plug, RefreshCw, Shield, Sparkles, Stethoscope, UserRound, Wrench } from "lucide-react";
import { Card } from "../../components/ui/Card";
import { OpenRouterConnection } from "./OpenRouterConnection";
import { SettingsSwitch } from "../../components/ui/SettingsControls";
import { useTranslation } from "../../i18n";
import type {
  LlatiaApi,
  LlatiaDiscoveredModel,
  LlatiaLocalModelStatus,
  TiallaAccountState,
} from "../../../../shared/llatia";
import "./LlatiaSettingsPanel.css";

type Page = "llatia" | "localAI" | "agentMemory" | "tialla";
interface Provider { id: string; displayName: string; isConfigured: boolean; readinessText: string; maskedKey: string }
interface Context { contextLength: number; compressionThreshold: number; effectiveNote: string }
interface Memory { memoryContent: string; userContent: string; memoryUsage: string; userUsage: string }
interface Pending { id: string; target: string; content: string }
interface Field { key: string; label: string; description: string; kind: string; value: unknown; options: string[]; minimum?: number; maximum?: number; requiresRestart: boolean }
interface Section { id: string; title: string; description: string; fields: Field[] }
interface Catalog { currentProvider: string; currentModel: string; providers: Array<{ id: string; displayName: string; models: Array<{ model: string; providerId: string; isVisible: boolean; isAuthenticated: boolean }> }> }
interface McpServer { name: string; endpoint?: string; command?: string; isEnabled: boolean; status?: string; toolCount?: number }
interface BackendSkill { name: string; description?: string; category?: string; isEnabled: boolean }
interface DoctorReport { errorCount: number; warningCount: number; findings: Array<{ code: string; message: string; fixHint?: string; severity?: string }> }
interface CredentialHealth { id: string; displayName: string; status: string; detail?: string }
interface TiallaAiAccess { plan: string; remaining: number; dailyLimit: number; hostedMonthlyRemaining: number; latiaOwned: boolean; models: string[] }

function Row({ title, description, children }: { title: string; description?: string; children: ReactNode }) {
  return <div className="cy-settings-row"><div className="cy-settings-row__copy"><strong>{title}</strong>{description && <span>{description}</span>}</div><div className="llatia-setting-control">{children}</div></div>;
}

function formatBytes(bytes?: number): string {
  if (!bytes || bytes <= 0) return "";
  const gb = bytes / (1024 * 1024 * 1024);
  if (gb >= 1) return `${gb.toFixed(1)} GB`;
  const mb = bytes / (1024 * 1024);
  return `${mb.toFixed(0)} MB`;
}

function formatEngineState(state: unknown, t: (key: string) => string): { label: string; color?: string } {
  const normalized = typeof state === "number"
    ? (["unloaded", "loading", "ready", "inferring"][state] ?? String(state))
    : String(state ?? "unloaded").toLowerCase();
  if (normalized === "ready" || normalized === "loaded") return { label: t("llatiaSettings.engine.ready"), color: "success" };
  if (normalized === "inferring") return { label: t("llatiaSettings.engine.inferring"), color: "processing" };
  if (normalized === "loading") return { label: t("llatiaSettings.engine.loading"), color: "processing" };
  return { label: t("llatiaSettings.engine.unloaded") };
}

export function LlatiaSettingsPanel({ page }: { page: Page }) {
  const { t } = useTranslation();
  const [api, setApi] = useState<LlatiaApi>();
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [revision, refresh] = useState(0);

  // Agent core settings
  const [providers, setProviders] = useState<Provider[]>([]);
  const [provider, setProvider] = useState("");
  const [key, setKey] = useState("");
  const [mode, setMode] = useState("manual");
  const [catalog, setCatalog] = useState<Catalog>();
  const [sections, setSections] = useState<Array<{ id: string; title: string; description: string }>>([]);
  const [section, setSection] = useState<Section>();
  const [sectionId, setSectionId] = useState("");
  const [endpoint, setEndpoint] = useState({ id: "", name: "", baseUrl: "", model: "", apiKey: "" });
  const [gateway, setGateway] = useState({ mode: "local", url: "", token: "" });

  // C# AgentWorkspace tools & diagnostics (merged from LLATIA.Electron)
  const [mcpServers, setMcpServers] = useState<McpServer[]>([]);
  const [mcpDraft, setMcpDraft] = useState({ name: "", endpoint: "" });
  const [skills, setSkills] = useState<BackendSkill[]>([]);
  const [doctor, setDoctor] = useState<DoctorReport | null>(null);
  const [credHealth, setCredHealth] = useState<CredentialHealth[]>([]);

  // Local AI Control Center state
  const [local, setLocal] = useState<LlatiaLocalModelStatus>({ state: "unloaded" });
  const [discoveredModels, setDiscoveredModels] = useState<LlatiaDiscoveredModel[]>([]);
  const [scannedDirs, setScannedDirs] = useState<string[]>([]);
  const [modelPath, setModelPath] = useState("");
  const [gpu, setGpu] = useState(999);
  const [moeCpuLayers, setMoeCpuLayers] = useState(0);
  const [localContext, setLocalContext] = useState(32768);
  const [flashAttention, setFlashAttention] = useState(true);
  const [kvQuant, setKvQuant] = useState("Auto");

  // Context & Memory
  const [context, setContext] = useState<Context>({ contextLength: 32768, compressionThreshold: 0.8, effectiveNote: "" });
  const [memory, setMemory] = useState<Memory>();
  const [pending, setPending] = useState<Pending[]>([]);
  const [memoryTarget, setMemoryTarget] = useState("memory");
  const [memoryText, setMemoryText] = useState("");

  // TIALLA Account
  const [account, setAccount] = useState<TiallaAccountState>();
  const [aiAccess, setAiAccess] = useState<TiallaAiAccess | null>(null);
  const [identifier, setIdentifier] = useState("");
  const [password, setPassword] = useState("");
  const [factor, setFactor] = useState("");

  useEffect(() => {
    let disposed = false;
    setLoading(true); setError(""); setNotice("");
    const service = window.llatia;
    if (!service) { setError(t("llatiaSettings.serviceUnavailable")); setLoading(false); return; }
    void service.connect().then(async () => {
      if (disposed) return;
      setApi(service);
      if (page === "llatia") {
        const [items, approval, schema, profile, models, mcps, skillList] = await Promise.all([
          service.invoke<Provider[]>("provider.list"),
          service.invoke<{ mode: string }>("approval.get"),
          service.invoke<typeof sections>("settings.sections"),
          service.invoke<{ mode: string; remoteUri?: string }>("gateway.profile"),
          service.invoke<Catalog>("model.catalog"),
          service.invoke<McpServer[]>("mcp.list").catch(() => []),
          service.invoke<BackendSkill[]>("skills.list").catch(() => []),
        ]);
        if (!disposed) {
          setProviders(items);
          setMode(approval.mode);
          setSections(schema);
          setCatalog(models);
          setGateway({ mode: profile.mode, url: profile.remoteUri ?? "", token: "" });
          setMcpServers(Array.isArray(mcps) ? mcps : []);
          setSkills(Array.isArray(skillList) ? skillList : []);
        }
      } else if (page === "localAI") {
        const [value, discovered] = await Promise.all([
          service.invoke<LlatiaLocalModelStatus>("model.local.status"),
          service.invoke<{ models: LlatiaDiscoveredModel[]; scannedDirs: string[] }>("model.local.discover").catch(() => ({ models: [], scannedDirs: [] })),
        ]);
        if (!disposed) {
          setLocal(value);
          setModelPath(value.path ?? value.savedPath ?? "");
          if (typeof value.contextLength === "number" && value.contextLength >= 256) setLocalContext(value.contextLength);
          if (typeof value.gpuLayers === "number") setGpu(value.gpuLayers);
          if (typeof value.moeCpuLayers === "number") setMoeCpuLayers(value.moeCpuLayers);
          if (typeof value.flashAttention === "boolean") setFlashAttention(value.flashAttention);
          if (typeof value.kCacheQuant === "string" && value.kCacheQuant) setKvQuant(value.kCacheQuant);
          setDiscoveredModels(Array.isArray(discovered.models) ? discovered.models : []);
          setScannedDirs(Array.isArray(discovered.scannedDirs) ? discovered.scannedDirs : []);
        }
      } else if (page === "agentMemory") {
        const [config, value, writes] = await Promise.all([
          service.invoke<Context>("context.get"),
          service.invoke<Memory>("memory.get"),
          service.invoke<Pending[]>("memory.pending"),
        ]);
        if (!disposed) { setContext(config); setMemory(value); setPending(writes); }
      } else {
        const [value, access] = await Promise.all([
          service.invoke<NonNullable<typeof account>>("account.state"),
          service.invoke<TiallaAiAccess>("account.aiAccess").catch(() => null),
        ]);
        if (!disposed) { setAccount(value); setAiAccess(access); }
      }
    }).catch(caught => { if (!disposed) setError(String(caught.message ?? caught)); })
      .finally(() => { if (!disposed) setLoading(false); });
    return () => { disposed = true; };
  }, [page, revision]);

  async function act(action: () => Promise<unknown>, message = t("llatiaSettings.saved"), reload = true) {
    if (busy) return;
    setBusy(true); setError(""); setNotice("");
    try { await action(); if (reload) refresh(value => value + 1); else setNotice(message); }
    catch (caught) { setError(caught instanceof Error ? caught.message : String(caught)); }
    finally { setBusy(false); }
  }

  async function loadSection(id: string) {
    setSectionId(id); setSection(undefined);
    try { const value = await api!.invoke<Section>("config.section", { sectionId: id }); setSection(value); }
    catch (caught) { setError(String(caught)); }
  }

  async function loadLocalModel(targetPath: string, overrides?: { context?: number; gpuLayers?: number; moeCpuLayers?: number }) {
    if (!api || !targetPath.trim()) return;
    const nextCtx = overrides?.context ?? localContext;
    const nextGpu = overrides?.gpuLayers ?? gpu;
    const nextMoe = overrides?.moeCpuLayers ?? moeCpuLayers;
    await act(async () => {
      await api.invoke("model.local.load", {
        path: targetPath.trim(),
        context: nextCtx,
        gpuLayers: nextGpu,
        moeCpuLayers: nextMoe,
        flashAttention,
        kCacheQuant: kvQuant,
        vCacheQuant: kvQuant,
      });
      await api.invoke("model.select", { providerId: "custom:local-llama", model: "local" });
      await api.useAsDefault();
    }, t("llatiaSettings.localLoaded"));
  }

  const engineBadge = formatEngineState(local.state, t);

  return <div className="llatia-settings-panel">
    <h1>{t(`llatiaSettings.titles.${page}`)}</h1>
    <p className="cy-settings-intro">{t(`llatiaSettings.intros.${page}`)}</p>
    {error && <Alert className="cy-settings-alert" type="error" showIcon title={error} action={<Button onClick={() => refresh(value => value + 1)}>{t("llatiaSettings.retry")}</Button>} />}
    {notice && <Alert className="cy-settings-alert" type="success" showIcon title={notice} />}
    {loading ? <div className="cy-settings-loading"><Spin /></div> : !api ? null : <fieldset disabled={busy} className="llatia-settings-fields">

      {page === "llatia" && <>
        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Cloud size={18} />{t("llatiaSettings.runtime")}</h2></div><Card>
          <Row title={t("llatiaSettings.defaultAgent")} description={t("llatiaSettings.defaultAgentHint")}><Button loading={busy} onClick={() => void act(() => api.useAsDefault(), t("llatiaSettings.defaultAgentSet"), false)}>{t("llatiaSettings.useAgent")}</Button></Row>
          <Row title={t("llatiaSettings.newSessionModel")} description={t("llatiaSettings.newSessionModelHint")}><Select aria-label={t("llatiaSettings.defaultModel")} value={catalog ? JSON.stringify([catalog.currentProvider, catalog.currentModel]) : undefined} options={catalog?.providers.flatMap(providerItem => providerItem.models.filter(model => model.isVisible).map(model => ({ value: JSON.stringify([model.providerId, model.model]), label: `${providerItem.displayName} · ${model.model}`, disabled: !model.isAuthenticated })))} onChange={value => void act(() => { const [providerId, model] = JSON.parse(value); return api.invoke("model.select", { providerId, model }); })} /></Row>
          <Row title={t("llatiaSettings.providerCredentials")} description={providers.find(item => item.id === provider)?.readinessText}><Select aria-label={t("llatiaSettings.providerAria")} value={provider || undefined} placeholder={t("llatiaSettings.chooseProvider")} options={providers.map(item => ({ value: item.id, label: `${item.displayName}${item.isConfigured ? ` · ${t("llatiaSettings.configured")}` : ""}` }))} onChange={setProvider} /></Row>
          <Row title="API Key"><Input.Password aria-label="API Key" value={key} autoComplete="off" onChange={event => setKey(event.target.value)} /><Button disabled={!provider || !key || busy} onClick={() => void act(async () => { await api.invoke("provider.key", { providerId: provider, secret: key }); setKey(""); })}>{t("llatiaSettings.saveCredential")}</Button></Row>
        </Card></section>

        <OpenRouterConnection onConnected={() => refresh(value => value + 1)} />
        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Shield size={18} />{t("llatiaSettings.permissions")}</h2></div><Card>
          <Row title={t("llatiaSettings.approvalMode")} description={t("llatiaSettings.approvalHint")}><Select aria-label={t("llatiaSettings.approvalMode")} value={mode} options={[{ value: "manual", label: t("llatiaSettings.approvalManual") }, { value: "smart", label: t("llatiaSettings.approvalSmart") }, { value: "off", label: t("llatiaSettings.approvalAuto") }, { value: "full_access", label: t("llatiaSettings.approvalFull") }]} onChange={value => void act(async () => {
            const result = await window.settings?.setPermissionLevel(value === "full_access" ? "full" : "per-action");
            if (!result?.ok) throw new Error(result?.error ?? t("llatiaSettings.approvalUpdateFailed"));
            await api.invoke("approval.set", { mode: value }); setMode(value);
          })} /></Row>
        </Card></section>

        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Plug size={18} />{t("llatiaSettings.tools")}</h2></div><Card>
          <Row title={t("llatiaSettings.mcpServers")} description={t("llatiaSettings.mcpCount", { count: mcpServers.length })}>
            <Button icon={<RefreshCw size={14} />} onClick={() => void act(() => api.invoke("mcp.reload"), t("llatiaSettings.mcpReloaded"))}>{t("llatiaSettings.reloadMcp")}</Button>
          </Row>
          {mcpServers.map(server => (
            <Row key={server.name} title={server.name} description={server.endpoint || server.command || server.status || t("llatiaSettings.mcpConfigured")}>
              <Space>
                {typeof server.toolCount === "number" && <Tag>{t("llatiaSettings.mcpTools", { count: server.toolCount })}</Tag>}
                <SettingsSwitch ariaLabel={t("llatiaSettings.enableMcp", { name: server.name })} checked={server.isEnabled} onChange={value => void act(() => api.invoke("mcp.toggle", { name: server.name, value }))} />
                <Button size="small" danger onClick={() => void act(() => api.invoke("mcp.delete", { name: server.name }))}>{t("common.remove")}</Button>
              </Space>
            </Row>
          ))}
          <Row title={t("llatiaSettings.addRemoteMcp")} description={t("llatiaSettings.addRemoteMcpHint")}>
            <Input aria-label={t("llatiaSettings.mcpName")} placeholder={t("llatiaSettings.mcpNamePlaceholder")} value={mcpDraft.name} onChange={event => setMcpDraft(v => ({ ...v, name: event.target.value }))} />
            <Input aria-label={t("llatiaSettings.mcpUrl")} placeholder="https://..." value={mcpDraft.endpoint} onChange={event => setMcpDraft(v => ({ ...v, endpoint: event.target.value }))} />
            <Button disabled={!mcpDraft.name.trim() || !mcpDraft.endpoint.trim() || busy} onClick={() => void act(async () => { await api.invoke("mcp.add", { name: mcpDraft.name.trim(), endpoint: mcpDraft.endpoint.trim() }); setMcpDraft({ name: "", endpoint: "" }); })}>{t("llatiaSettings.add")}</Button>
          </Row>
          <Row title={t("llatiaSettings.skillLibrary")} description={t("llatiaSettings.skillCount", { count: skills.length })}>
            <Button icon={<Wrench size={14} />} onClick={() => void act(() => api.invoke("skills.rescan"), t("llatiaSettings.skillsRescanned"))}>{t("llatiaSettings.rescanSkills")}</Button>
          </Row>
          {skills.length > 0 && <div className="llatia-skill-grid">
            {skills.slice(0, 24).map(skill => (
              <div key={skill.name} className="llatia-skill-chip">
                <div className="llatia-skill-chip__meta">
                  <strong>{skill.name}</strong>
                  {skill.description && <span>{skill.description}</span>}
                </div>
                <SettingsSwitch ariaLabel={t("llatiaSettings.enableSkill", { name: skill.name })} checked={skill.isEnabled} onChange={() => void act(() => api.invoke("skills.toggle", { name: skill.name }))} />
              </div>
            ))}
          </div>}
        </Card></section>

        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Link size={18} />{t("llatiaSettings.customEndpoint")}</h2><p>{t("llatiaSettings.customEndpointHint")}</p></div><Card>
          {([["id", t("llatiaSettings.endpointId")], ["name", t("llatiaSettings.displayName")], ["baseUrl", t("llatiaSettings.apiUrl")], ["model", t("llatiaSettings.modelName")], ["apiKey", "API Key"]] as const).map(([keyName, label]) => <Row key={keyName} title={label}>{keyName === "apiKey" ? <Input.Password aria-label={label} value={endpoint[keyName]} onChange={event => setEndpoint(value => ({ ...value, [keyName]: event.target.value }))} /> : <Input aria-label={label} value={endpoint[keyName]} onChange={event => setEndpoint(value => ({ ...value, [keyName]: event.target.value }))} />}</Row>)}
          <Row title={t("llatiaSettings.enableEndpoint")}><Button disabled={!endpoint.id || !endpoint.baseUrl || !endpoint.model || busy} onClick={() => void act(async () => { await api.invoke("endpoints.save", { ...endpoint, secretAction: endpoint.apiKey ? "replace" : "preserve", makeDefault: true }); setEndpoint(value => ({ ...value, apiKey: "" })); })}>{t("llatiaSettings.saveAndDefault")}</Button></Row>
        </Card></section>

        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Link size={18} />{t("llatiaSettings.remoteGateway")}</h2></div><Card>
          <Row title={t("llatiaSettings.runLocation")}><Select aria-label={t("llatiaSettings.runLocation")} value={gateway.mode} options={[{ value: "local", label: t("llatiaSettings.localAgent") }, { value: "remote", label: t("llatiaSettings.remoteAgent") }]} onChange={nextMode => setGateway(value => ({ ...value, mode: nextMode }))} /></Row>
          {gateway.mode === "remote" && <><Row title={t("llatiaSettings.gatewayUrl")}><Input value={gateway.url} onChange={event => setGateway(value => ({ ...value, url: event.target.value }))} /></Row><Row title={t("llatiaSettings.accessToken")}><Input.Password value={gateway.token} onChange={event => setGateway(value => ({ ...value, token: event.target.value }))} /></Row></>}
          <Row title={t("llatiaSettings.connectionSettings")} description={t("llatiaSettings.connectionHint")}><Button onClick={() => void act(() => api.invoke("gateway.apply", gateway))}>{t("llatiaSettings.applyConnection")}</Button></Row>
        </Card></section>

        <Collapse items={[
          {
            key: "doctor",
            label: <span className="llatia-collapse-title"><Stethoscope size={15} />{t("llatiaSettings.doctor")}</span>,
            children: <div className="llatia-doctor-box">
              <Button loading={busy} onClick={() => void act(async () => {
                const [report, health] = await Promise.all([
                  api.invoke<DoctorReport>("config.inspect"),
                  api.invoke<CredentialHealth[]>("credential.health").catch(() => []),
                ]);
                setDoctor(report);
                setCredHealth(Array.isArray(health) ? health : []);
              }, t("llatiaSettings.doctorDone"), false)}>{t("llatiaSettings.runDoctor")}</Button>
              {doctor && <div className="llatia-doctor-results">
                <p>{t("llatiaSettings.doctorSummary", { errors: doctor.errorCount, warnings: doctor.warningCount })}</p>
                {doctor.findings.length === 0 ? <Tag color="success">{t("llatiaSettings.doctorPassed")}</Tag> : doctor.findings.map((finding, idx) => (
                  <div key={`${finding.code}-${idx}`} className="llatia-doctor-item">
                    <strong>{finding.code}</strong>
                    <p>{finding.message}</p>
                    {finding.fixHint && <small>{t("llatiaSettings.doctorHint", { hint: finding.fixHint })}</small>}
                  </div>
                ))}
              </div>}
              {credHealth.length > 0 && <div className="llatia-doctor-results">
                {credHealth.map(item => (
                  <div key={item.id} className="llatia-doctor-item">
                    <strong>{item.displayName} · {item.status}</strong>
                    {item.detail && <p>{item.detail}</p>}
                  </div>
                ))}
              </div>}
            </div>,
          },
          {
            key: "advanced",
            label: t("llatiaSettings.advanced"),
            children: <>
              <Select className="llatia-section-picker" aria-label={t("llatiaSettings.sectionAria")} value={sectionId || undefined} placeholder={t("llatiaSettings.chooseSection")} options={sections.map(item => ({ value: item.id, label: item.title }))} onChange={id => void loadSection(id)} />
              {section && <><p>{section.description}</p><Card>{section.fields.map(field => <ConfigField key={field.key} field={field} disabled={busy} save={value => void act(async () => { await api.invoke<{ key: string; value: unknown; message: string }>("config.save", { key: field.key, value }); await loadSection(sectionId); }, t("llatiaSettings.saved"), false)} />)}</Card></>}
            </>,
          },
        ]} />
      </>}

      {page === "localAI" && <>
        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Cpu size={18} />{t("llatiaSettings.localEngine")}</h2></div><Card>
          <Row
            title={t("llatiaSettings.engineStatus")}
            description={local.error || (local.modelName ? `${local.modelName}${local.totalBytes ? ` · ${formatBytes(local.totalBytes)}` : ""}${local.shardCount && local.shardCount > 1 ? ` · ${t("llatiaSettings.shards", { count: local.shardCount })}` : ""}` : t("llatiaSettings.noLocalModel"))}
          >
            <Space wrap>
              <Tag color={engineBadge.color}>{engineBadge.label}</Tag>
              {local.architecture && <Tag color="purple">{local.architecture}</Tag>}
              {local.hasVision && <Tag color="cyan" icon={<Eye size={12} />}>{t("llatiaSettings.vision")}</Tag>}
            </Space>
          </Row>
          <Row
            title={t("llatiaSettings.hardware")}
            description={local.vramAdapter
              ? `${t("llatiaSettings.vram", { adapter: local.vramAdapter, total: local.vramTotalGb ?? 0 })}${local.vramManualGb ? t("llatiaSettings.vramManual", { budget: local.vramManualGb }) : ""}`
              : t("llatiaSettings.noGpu")}
          >
            <Tag color={local.llamaServerReady ? "success" : "warning"}>
              {local.runtime === "Strata" ? "Strata" : local.llamaServerReady ? t("llatiaSettings.llamaReady") : t("llatiaSettings.llamaMissing")}
            </Tag>
          </Row>
        </Card></section>

        <section className="cy-settings-section">
          <div className="cy-settings-section__heading">
            <h2><Sparkles size={18} />{t("llatiaSettings.discover")}</h2>
            <p>{scannedDirs.length > 0 ? t("llatiaSettings.scanned", { dirs: scannedDirs.join(" · ") }) : t("llatiaSettings.scanHint")}</p>
          </div>
          <Card>
            <Row title={t("llatiaSettings.modelLibrary")} description={t("llatiaSettings.modelCount", { count: discoveredModels.length })}>
              <Button icon={<RefreshCw size={14} />} onClick={() => refresh(value => value + 1)}>{t("llatiaSettings.rescan")}</Button>
            </Row>
            {discoveredModels.length > 0 && <div className="llatia-model-list">
              {discoveredModels.map(item => (
                <div key={item.path} className={`llatia-model-card${item.isLoaded ? " is-loaded" : ""}`}>
                  <div className="llatia-model-card__info">
                    <div className="llatia-model-card__title">
                      <strong>{item.name}</strong>
                      {item.isLoaded && <Tag color="success">{t("llatiaSettings.running")}</Tag>}
                      {item.architecture && item.architecture !== "unknown" && <Tag color="purple">{item.architecture}</Tag>}
                      {item.hasVision && <Tag color="cyan">{t("llatiaSettings.visionShort")}</Tag>}
                    </div>
                    <div className="llatia-model-card__meta">
                      <span>{formatBytes(item.totalBytes)}</span>
                      {item.shardCount > 1 && <span>{t("llatiaSettings.shards", { count: item.shardCount })}</span>}
                      <span title={item.path}>{item.directory}</span>
                    </div>
                  </div>
                  <Space>
                    <Button size="small" onClick={() => setModelPath(item.path)}>{t("llatiaSettings.select")}</Button>
                    <Button size="small" type="primary" loading={busy} onClick={() => { setModelPath(item.path); void loadLocalModel(item.path); }}>
                      {item.isLoaded ? t("llatiaSettings.reload") : t("llatiaSettings.loadOnce")}
                    </Button>
                  </Space>
                </div>
              ))}
            </div>}
          </Card>
        </section>

        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Cpu size={18} />{t("llatiaSettings.ggufParams")}</h2></div><Card>
          <Row title={t("llatiaSettings.modelFile")} description={local.path || t("llatiaSettings.modelFileHint")}>
            <Input aria-label={t("llatiaSettings.modelPathAria")} value={modelPath} onChange={event => setModelPath(event.target.value)} />
            <Button onClick={() => void api.selectModel().then(value => { if (value) setModelPath(value); }).catch(caught => setError(String(caught)))}>{t("llatiaSettings.browse")}</Button>
          </Row>
          <Row title={t("llatiaSettings.contextLength")} description={t("llatiaSettings.contextHint")}>
            <Space wrap>
              {[8192, 32768, 65536, 131072].map(preset => (
                <Button key={preset} size="small" type={localContext === preset ? "primary" : "default"} onClick={() => setLocalContext(preset)}>
                  {preset / 1024}K
                </Button>
              ))}
              <InputNumber aria-label={t("llatiaSettings.localContextAria")} min={256} max={262144} step={4096} value={localContext} onChange={value => setLocalContext(value ?? 32768)} />
            </Space>
          </Row>
          <Row title={t("llatiaSettings.offloadPreset")} description={t("llatiaSettings.offloadHint")}>
            <Space wrap>
              <Button size="small" type={gpu >= 99 && moeCpuLayers === 0 ? "primary" : "default"} onClick={() => { setGpu(999); setMoeCpuLayers(0); }}>{t("llatiaSettings.autoGpu")}</Button>
              <Button size="small" type={gpu > 0 && moeCpuLayers > 0 ? "primary" : "default"} onClick={() => { setGpu(999); setMoeCpuLayers(24); }}>{t("llatiaSettings.moeHybrid")}</Button>
              <Button size="small" type={gpu === 0 ? "primary" : "default"} onClick={() => { setGpu(0); setMoeCpuLayers(0); }}>{t("llatiaSettings.cpuOnly")}</Button>
            </Space>
          </Row>
          <Row title={t("llatiaSettings.gpuLayers")} description={t("llatiaSettings.gpuLayersHint")}>
            <InputNumber aria-label={t("llatiaSettings.gpuLayersAria")} min={0} max={999} value={gpu} onChange={value => setGpu(value ?? 999)} />
          </Row>
          <Row title={t("llatiaSettings.moeCpuLayers")} description={t("llatiaSettings.moeCpuHint")}>
            <InputNumber aria-label={t("llatiaSettings.moeCpuAria")} min={0} max={999} value={moeCpuLayers} onChange={value => setMoeCpuLayers(value ?? 0)} />
          </Row>
          <Row title={t("llatiaSettings.flashAttention")} description={t("llatiaSettings.flashHint")}>
            <SettingsSwitch ariaLabel={t("llatiaSettings.flashAria")} checked={flashAttention} onChange={setFlashAttention} />
          </Row>
          <Row title={t("llatiaSettings.kvQuant")} description={t("llatiaSettings.kvHint")}>
            <Select aria-label={t("llatiaSettings.kvQuant")} value={kvQuant} onChange={setKvQuant} options={[
              { value: "Auto", label: t("llatiaSettings.kvAuto") },
              { value: "f16", label: t("llatiaSettings.kvF16") },
              { value: "q8_0", label: t("llatiaSettings.kvQ8") },
              { value: "q4_0", label: t("llatiaSettings.kvQ4") },
            ]} />
          </Row>
          <Row title={t("llatiaSettings.loadAndUnload")}>
            <Space>
              <Button type="primary" disabled={!modelPath.trim() || busy} loading={busy} onClick={() => void loadLocalModel(modelPath)}>{t("llatiaSettings.loadAndUse")}</Button>
              <Button onClick={() => void act(() => api.invoke("model.local.unload"), t("llatiaSettings.localUnloaded"))}>{t("llatiaSettings.unload")}</Button>
            </Space>
          </Row>
        </Card></section>
      </>}

      {page === "agentMemory" && <>
        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><Brain size={18} />{t("llatiaSettings.contextBudget")}</h2></div><Card>
          <Row title={t("llatiaSettings.contextLength")} description={context.effectiveNote || t("llatiaSettings.agentContextHint")}>
            <Space wrap>
              {[32768, 65536, 131072].map(preset => (
                <Button key={preset} size="small" type={context.contextLength === preset ? "primary" : "default"} onClick={() => setContext(current => ({ ...current, contextLength: preset }))}>
                  {preset / 1024}K
                </Button>
              ))}
              <InputNumber aria-label={t("llatiaSettings.agentContextAria")} min={256} max={2097152} value={context.contextLength} onChange={value => setContext(current => ({ ...current, contextLength: value ?? 32768 }))} />
            </Space>
          </Row>
          <Row title={t("llatiaSettings.compression")} description={t("llatiaSettings.compressionHint")}><InputNumber aria-label={t("llatiaSettings.compressionAria")} min={0.1} max={0.95} step={0.05} value={context.compressionThreshold} onChange={value => setContext(current => ({ ...current, compressionThreshold: value ?? 0.8 }))} /></Row>
          <Row title={t("llatiaSettings.saveConfig")}><Button type="primary" onClick={() => void act(() => api.invoke("context.set", { contextLength: context.contextLength, compressionThreshold: context.compressionThreshold }))}>{t("llatiaSettings.saveContext")}</Button></Row>
        </Card></section>
        <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2>{t("llatiaSettings.persistentMemory")}</h2></div><Card>
          <Row title={t("llatiaSettings.agentMemory")} description={memory?.memoryUsage}><pre className="llatia-memory-preview">{memory?.memoryContent || t("llatiaSettings.noMemory")}</pre></Row>
          <Row title={t("llatiaSettings.userInfo")} description={memory?.userUsage}><pre className="llatia-memory-preview">{memory?.userContent || t("llatiaSettings.noUserInfo")}</pre></Row>
          <Row title={t("llatiaSettings.addMemory")}><Select value={memoryTarget} onChange={setMemoryTarget} options={[{ value: "memory", label: t("llatiaSettings.agentMemory") }, { value: "user", label: t("llatiaSettings.userInfo") }]} /><Input.TextArea aria-label={t("llatiaSettings.addMemoryAria")} value={memoryText} onChange={event => setMemoryText(event.target.value)} autoSize={{ minRows: 3, maxRows: 10 }} /><Button disabled={!memoryText.trim() || busy} onClick={() => void act(async () => { await api.invoke("memory.write", { target: memoryTarget, content: memoryText }); setMemoryText(""); })}>{t("llatiaSettings.submitMemory")}</Button></Row>
          {pending.map(item => <Row key={item.id} title={t("llatiaSettings.pendingReview", { target: item.target })} description={item.content}><Space><Button type="primary" onClick={() => void act(() => api.invoke("memory.review", { id: item.id, approve: true }))}>{t("llatiaSettings.keep")}</Button><Button onClick={() => void act(() => api.invoke("memory.review", { id: item.id, approve: false }))}>{t("llatiaSettings.reject")}</Button></Space></Row>)}
        </Card></section>
      </>}

      {page === "tialla" && <section className="cy-settings-section"><div className="cy-settings-section__heading"><h2><UserRound size={18} />{t("llatiaSettings.accountBenefits")}</h2></div><Card>
        <Row title={account?.profile?.displayName || account?.profile?.username || account?.profile?.userid || account?.profile?.email || "TIALLA"} description={account?.message}><Tag color={account?.status === "signedIn" ? "success" : undefined}>{account?.status ?? "signedOut"}</Tag></Row>
        <DesktopAiUsage inline />
        {aiAccess && <>
          <Row title={t("llatiaSettings.currentPlan")} description={aiAccess.latiaOwned ? t("llatiaSettings.latiaOwnedHint") : t("llatiaSettings.cloudPlanHint")}>
            <Space wrap>
              <Tag color="magenta">{aiAccess.plan}</Tag>
              {aiAccess.latiaOwned && <Tag color="gold">{t("llatiaSettings.latiaOwner")}</Tag>}
            </Space>
          </Row>
          <Row title={t("llatiaSettings.dailyQuota")} description={aiAccess.models?.length ? t("llatiaSettings.cloudModels", { models: aiAccess.models.join(", ") }) : undefined}>
            <Tag>{aiAccess.dailyLimit ? Math.round(aiAccess.remaining / aiAccess.dailyLimit * 100) : 0}%</Tag>
            <Tag>GPT / Claude：暂未开通</Tag>
          </Row>
          <Row title={t("llatiaSettings.cloudVoice")} description={t("llatiaSettings.cloudVoiceHint")}>
            <Tag color="blue">{t("settingsPage.tts.engineTialla")}</Tag>
          </Row>
        </>}
        {account?.status === "signedIn" && <DevicePanel/>}
        {account?.status === "signedIn" ? <Row title={t("llatiaSettings.signOut")}><Button onClick={() => void act(() => api.invoke("account.logout"))}>{t("llatiaSettings.signOutAction")}</Button></Row> : <>
          <Row title={t("llatiaSettings.identifier")}><Input aria-label={t("llatiaSettings.identifier")} value={identifier} autoComplete="username" onChange={event => setIdentifier(event.target.value)} /></Row>
          <Row title={t("llatiaSettings.password")}><Input.Password aria-label={t("llatiaSettings.passwordAria")} value={password} autoComplete="current-password" onChange={event => setPassword(event.target.value)} /></Row>
          <Row title={t("llatiaSettings.twoFactor")} description={t("llatiaSettings.twoFactorHint")}><Input aria-label={t("llatiaSettings.twoFactorAria")} value={factor} autoComplete="one-time-code" onChange={event => setFactor(event.target.value)} /></Row>
          <Row title={t("llatiaSettings.signIn")}><Button type="primary" disabled={!identifier || !password || busy} onClick={() => void act(async () => { try { await api.invoke("account.login", { identifier, password, factor: factor || undefined }); } finally { setPassword(""); setFactor(""); } })}>{t("llatiaSettings.signInAction")}</Button></Row>
        </>}
      </Card></section>}
    </fieldset>}
  </div>;
}

function ConfigField({ field, disabled, save }: { field: Field; disabled: boolean; save: (value: unknown) => void }) {
  const { t } = useTranslation();
  const [value, setValue] = useState(field.value);
  useEffect(() => setValue(field.value), [field.value]);
  return <Row title={field.label} description={`${field.description}${field.requiresRestart ? ` · ${t("llatiaSettings.requiresRestart")}` : ""}`}>
    {field.kind === "toggle" ? <SettingsSwitch ariaLabel={field.label} checked={Boolean(value)} onChange={save} /> : <>
      {field.kind === "choice" ? <Select aria-label={field.label} value={String(value ?? "")} options={field.options.map(option => ({ value: option, label: option }))} onChange={setValue} />
        : field.kind === "integer" || field.kind === "number" ? <InputNumber aria-label={field.label} value={typeof value === "number" ? value : undefined} min={field.minimum} max={field.maximum} precision={field.kind === "integer" ? 0 : undefined} onChange={setValue} />
        : <Input.TextArea aria-label={field.label} value={typeof value === "string" ? value : JSON.stringify(value, null, 2)} autoSize={{ minRows: 1, maxRows: 8 }} onChange={event => setValue(event.target.value)} />}
      <Button disabled={disabled} onClick={() => { if (field.kind === "json" || field.kind === "stringList") { try { save(JSON.parse(String(value))); } catch { save(value); } } else save(value); }}>{t("llatiaSettings.save")}</Button>
    </>}
  </Row>;
}
