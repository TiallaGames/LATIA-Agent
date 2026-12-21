import { useEffect, useState } from "react";
import { Tooltip, message } from "antd";
import { AudioLines, Clock3, VolumeX } from "lucide-react";
import { resolveVoiceMode, type VoiceMode } from "../../../shared/voice-mode";
import { useTranslation } from "../i18n";
import "./VoiceModeSwitch.css";

type VoiceApi = {
  loadSettings: () => Promise<{ ttsVoiceMode?: unknown; ttsAutoRead?: boolean; ttsEngine?: string }>;
  saveSettings: (patch: Record<string, unknown>) => Promise<unknown>;
  onVoiceModeChanged?: (callback: () => void) => () => void;
};
const modes = ["realtime", "delayed", "off"] as const;
const icons = { realtime: AudioLines, delayed: Clock3, off: VolumeX };
export function VoiceModeSwitch() {
  const { t } = useTranslation();
  const [mode, setMode] = useState<VoiceMode>("off");
  const [ready, setReady] = useState(false);
  const [saving, setSaving] = useState(false);
  const api = (window as Window & { tts?: VoiceApi }).tts;
  useEffect(() => {
    let live = true;
    let revision = 0;
    const refresh = async () => {
      const current = ++revision;
      try {
        const settings = await api?.loadSettings();
        if (live && current === revision) { setMode(resolveVoiceMode(settings)); setReady(Boolean(settings)); }
      } catch { if (live) setReady(false); }
    };
    void refresh();
    const off = api?.onVoiceModeChanged?.(() => void refresh());
    return () => { live = false; off?.(); };
  }, [api]);
  const select = async (next: VoiceMode) => {
    if (!api || saving || next === mode) return;
    setSaving(true);
    try {
      const settings = await api.loadSettings();
      await api.saveSettings({ ttsVoiceMode: next, ttsAutoRead: next !== "off",
        ...(next !== "off" && settings.ttsEngine === "off" ? { ttsEngine: "tialla" } : {}) });
      setMode(next);
      if (next === "realtime") message.warning(t("voiceMode.warning"), 6);
    } catch { message.error(t("voiceMode.saveFailed")); }
    finally { setSaving(false); }
  };
  return <div className="cy-voice-mode" role="group" aria-label={t("voiceMode.title")}>
    {modes.map(value => { const Icon = icons[value]; return <Tooltip key={value} title={t(`voiceMode.${value}Hint`)}>
      <button type="button" disabled={!ready || saving} aria-label={t(`voiceMode.${value}`)}
        aria-pressed={mode === value} className={mode === value ? "is-active" : ""} onClick={() => void select(value)}>
        <Icon size={16} aria-hidden="true" /><span>{t(`voiceMode.${value}`)}</span>
      </button>
    </Tooltip>; })}
  </div>;
}
