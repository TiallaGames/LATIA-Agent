import { useEffect, useRef, useState } from "react";
import { AnimatePresence, motion, useReducedMotion } from "motion/react";
import { ArrowLeft, AudioLines, Mic, PhoneOff, Sparkles, X } from "lucide-react";
import { useLatiaAvatar } from "../react/hooks/useLatiaAvatar";
import { useTranslation } from "../react/i18n";
import { useCallSession } from "./useCallSession";

function formatDuration(milliseconds: number): string {
  const seconds = Math.floor(milliseconds / 1000);
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  const rest = seconds % 60;
  const pad = (value: number) => String(value).padStart(2, "0");
  return hours > 0 ? `${pad(hours)}:${pad(minutes)}:${pad(rest)}` : `${pad(minutes)}:${pad(rest)}`;
}

function statusLabel(state: string, error: string, t: (key: string) => string): string {
  if (error) return error;
  switch (state) {
    case "LISTENING": return t("callWindow.listening");
    case "THINKING": return t("callWindow.thinking");
    case "SPEAKING": return t("callWindow.speaking");
    case "ENDED": return t("callWindow.ended");
    case "ERROR": return t("callWindow.error");
    default: return t("callWindow.connecting");
  }
}

export function CallWindow() {
  const { t } = useTranslation();
  const avatar = useLatiaAvatar();
  const { state, messages, elapsed, error, volume, submitTurn, hangup } = useCallSession();
  const [showConversation, setShowConversation] = useState(false);
  const conversationRef = useRef<HTMLDivElement>(null);
  const reduceMotion = useReducedMotion();
  const active = state === "LISTENING" || state === "THINKING" || state === "SPEAKING";

  useEffect(() => {
    const list = conversationRef.current;
    if (list) list.scrollTop = list.scrollHeight;
  }, [messages, showConversation]);

  return (
    <main className={`cy-call-window is-${state.toLowerCase()}`}>
      <header className="cy-call-window__titlebar">
        <div className="cy-call-window__brand"><Sparkles size={14} aria-hidden="true" /><span>{t("callWindow.brand")}</span></div>
        <button type="button" className="cy-call-window__close" onClick={hangup} aria-label={t("callWindow.hangup")}><X size={17} /></button>
      </header>

      <div className="cy-call-window__status" role="status" aria-live="polite">
        <i className={active ? "is-active" : ""} aria-hidden="true" />
        <span>{statusLabel(state, error, t)}</span>
      </div>

      <section className="cy-call-window__stage">
        <AnimatePresence mode="wait" initial={false}>
          {showConversation ? (
            <motion.section
              key="conversation"
              className="cy-call-window__conversation-view"
              aria-label={t("callWindow.conversation")}
              initial={reduceMotion ? false : { opacity: 0, y: 8 }}
              animate={{ opacity: 1, y: 0 }}
              exit={{ opacity: 0, y: -5 }}
              transition={{ duration: reduceMotion ? 0 : 0.18 }}
            >
              <div className="cy-call-window__conversation-heading">
                <span>{t("callWindow.thisConversation")}</span>
                <button type="button" onClick={() => setShowConversation(false)}><ArrowLeft size={14} />{t("callWindow.backToCall")}</button>
              </div>
              <div className="cy-call-window__messages" role="log" aria-live="polite" ref={conversationRef}>
                {messages.length ? messages.map((message) => (
                  <article className={`cy-call-window__message is-${message.speaker}`} key={message.id}>
                    <span>{message.speaker === "user" ? t("callWindow.you") : t("callWindow.character")}</span>
                    <p>{message.text}</p>
                  </article>
                )) : <p className="cy-call-window__empty">{t("callWindow.empty")}</p>}
              </div>
            </motion.section>
          ) : (
            <motion.section
              key="avatar"
              className="cy-call-window__avatar-scene"
              aria-label={t("callWindow.stage")}
              initial={reduceMotion ? false : { opacity: 0, scale: 0.985 }}
              animate={{ opacity: 1, scale: 1 }}
              exit={{ opacity: 0, scale: 0.985 }}
              transition={{ duration: reduceMotion ? 0 : 0.2 }}
            >
              <div className="cy-call-window__presence"><i aria-hidden="true" />{active ? t("callWindow.accompanying") : state === "ERROR" ? t("callWindow.connectionError") : t("callWindow.ready")}</div>
              <div className={`cy-call-window__avatar-wrap ${state === "SPEAKING" ? "is-speaking" : ""} ${state === "LISTENING" ? "is-listening" : ""}`}>
                <span className="cy-call-window__orbit cy-call-window__orbit--outer" aria-hidden="true" />
                <span className="cy-call-window__orbit cy-call-window__orbit--inner" aria-hidden="true" />
                <button type="button" className="cy-call-window__avatar" onClick={() => setShowConversation(true)} aria-label={t("callWindow.viewConversation")}>
                  {avatar && <img src={avatar} alt={t("callWindow.character")} draggable={false} />}
                </button>
                <span className="cy-call-window__sparkle cy-call-window__sparkle--one" aria-hidden="true">✦</span>
                <span className="cy-call-window__sparkle cy-call-window__sparkle--two" aria-hidden="true">✧</span>
              </div>
              <h1>{t("callWindow.character")}</h1>
              <p className="cy-call-window__hint">{t("callWindow.hint")}</p>
              <div className={`cy-call-window__waveform ${active ? "is-active" : ""}`} aria-label={t("callWindow.micVolume", { percent: Math.round(volume * 100) })}>
                <AudioLines size={17} aria-hidden="true" />
                <div>{Array.from({ length: 25 }, (_, index) => {
                  const base = 10 + ((index * 17 + 13) % 23);
                  const height = state === "LISTENING" ? Math.max(5, base * (0.5 + Math.min(volume * 9, 0.9))) : base;
                  return <i key={index} style={{ height: `${height}px`, animationDelay: `${(index % 8) * -0.13}s` }} />;
                })}</div>
                <AudioLines size={17} aria-hidden="true" />
              </div>
              <span className="cy-call-window__duration">{formatDuration(elapsed)}</span>
            </motion.section>
          )}
        </AnimatePresence>
      </section>

      <footer className="cy-call-window__footer">
        <div className="cy-call-window__mic-state"><span><Mic size={15} /></span><span>{state === "LISTENING" ? t("callWindow.micOn") : state === "SPEAKING" ? t("callWindow.playing") : t("callWindow.voiceCall")}</span></div>
        <div className="cy-call-window__actions">
          <button type="button" className="cy-call-window__send" onClick={submitTurn} disabled={state !== "LISTENING"} title={t("callWindow.sendEarly")}>{t("callWindow.send")}</button>
          <button type="button" className="cy-call-window__hangup" onClick={hangup} aria-label={t("callWindow.hangupCall")} title={t("callWindow.hangupCall")}><PhoneOff size={18} /></button>
        </div>
      </footer>
    </main>
  );
}
