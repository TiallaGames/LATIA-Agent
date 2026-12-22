import { useEffect, useRef, useState } from "react";
import { Alert, Button, Space, Tag } from "antd";
import { useTranslation } from "../../i18n";

type Login = { sessionId: string; browserUrl: string };
type LoginStatus = { status: string; message: string };

export function OpenRouterConnection({ onConnected }: { onConnected?: () => void } = {}) {
  const { t } = useTranslation();
  const [connected, setConnected] = useState(false);
  const [canDisconnect, setCanDisconnect] = useState(false);
  const [session, setSession] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const ownedSession = useRef("");
  const mounted = useRef(true);
  const onComplete = useRef(onConnected);
  onComplete.current = onConnected;

  useEffect(() => {
    mounted.current = true;
    const api = window.llatia;
    void api?.connect().then(() => api.invoke<Array<{ id: string; isConnected: boolean; canDisconnect: boolean }>>("provider.accounts"))
      .then(accounts => { if (mounted.current) { const account = accounts.find(account => account.id === "openrouter"); setConnected(!!account?.isConnected); setCanDisconnect(!!account?.canDisconnect); } })
      .catch(() => {});
    return () => {
      mounted.current = false;
      if (ownedSession.current) void api?.invoke("provider.login.cancel", { sessionId: ownedSession.current }).catch(() => {});
    };
  }, []);

  useEffect(() => {
    if (!session) return;
    let gone = false;
    let timer: ReturnType<typeof setTimeout>;
    async function poll() {
      try {
        const result = await window.llatia!.invoke<LoginStatus>("provider.login.poll", { providerId: "openrouter", sessionId: session });
        if (gone) return;
        if (result.status === "pending") { timer = setTimeout(() => void poll(), 2000); return; }
        ownedSession.current = "";
        setSession("");
        void window.llatia?.invoke("provider.login.cancel", { sessionId: session }).catch(() => {});
        if (result.status === "approved") { setConnected(true); setCanDisconnect(true); setError(""); onComplete.current?.(); }
        else setError(result.message || t("openrouter.failed"));
      } catch {
        if (!gone) { setSession(""); setError(t("openrouter.failed")); }
      }
    }
    timer = setTimeout(() => void poll(), 1000);
    return () => { gone = true; clearTimeout(timer); };
  }, [session, t]);

  async function cancel() {
    const id = ownedSession.current;
    ownedSession.current = "";
    setSession("");
    if (id) await window.llatia?.invoke("provider.login.cancel", { sessionId: id });
  }

  async function login() {
    setBusy(true); setError("");
    try {
      const api = window.llatia;
      if (!api) throw Error(t("openrouter.failed"));
      await api.connect();
      const result = await api.invoke<Login>("provider.login", { providerId: "openrouter" });
      ownedSession.current = result.sessionId;
      if (!mounted.current) { await cancel(); return; }
      const url = new URL(result.browserUrl);
      if (url.protocol !== "https:" || url.host !== "openrouter.ai" || url.pathname !== "/auth") throw Error(t("openrouter.failed"));
      const opened = await window.system?.openExternal(url.href);
      if (!opened?.ok) throw Error(opened?.error || t("openrouter.failed"));
      if (!mounted.current) { await cancel(); return; }
      setSession(result.sessionId);
    } catch (cause) {
      await cancel().catch(() => {});
      if (mounted.current) setError(cause instanceof Error ? cause.message : t("openrouter.failed"));
    } finally { if (mounted.current) setBusy(false); }
  }

  async function disconnect() {
    setBusy(true); setError("");
    try {
      await window.llatia!.invoke("provider.disconnect", { providerId: "openrouter" });
      if (mounted.current) { setConnected(false); setCanDisconnect(false); onComplete.current?.(); }
    } catch { if (mounted.current) setError(t("openrouter.failed")); }
    finally { if (mounted.current) setBusy(false); }
  }

  return <section className="cy-settings-section" aria-label="OpenRouter">
    <div className="cy-settings-section__heading"><h2>OpenRouter</h2></div>
    <p className="cy-settings-intro">{t("openrouter.billing")}</p>
    <Space wrap>
      {connected && <Tag color="success">{t("openrouter.connected")}</Tag>}
      <Button loading={busy} disabled={!!session} onClick={() => void login()}>{t("openrouter.login")}</Button>
      {session && <Button onClick={() => void cancel().catch(() => setError(t("openrouter.failed")))}>{t("openrouter.cancel")}</Button>}
      {canDisconnect && <Button disabled={busy || !!session} onClick={() => void disconnect()}>{t("openrouter.disconnect")}</Button>}
      <Button onClick={() => void window.system?.openExternal("https://openrouter.ai/settings/keys")}>{t("openrouter.manage")}</Button>
    </Space>
    {canDisconnect && <p className="cy-settings-intro">{t("openrouter.disconnectHint")}</p>}
    {session && <p role="status">{t("openrouter.waiting")}</p>}
    {error && <Alert type="error" showIcon message={error} />}
  </section>;
}
