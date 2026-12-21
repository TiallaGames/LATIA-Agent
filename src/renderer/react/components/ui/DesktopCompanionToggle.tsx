import { useEffect, useState } from 'react';
import { PawPrint } from 'lucide-react';
import { useTranslation } from '../../i18n';
import { SettingsSwitch } from './SettingsControls';
import './DesktopCompanionToggle.css';

export function DesktopCompanionToggle() {
  const { t } = useTranslation();
  const [visible, setVisible] = useState(false);
  const [ready, setReady] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(false);
  useEffect(() => {
    let active = true;
    const refresh = () => {
      void window.settings?.getGeneral().then(value => {
        const settings = value && typeof value === 'object' ? value as Record<string, unknown> : {};
        if (active) { setVisible(settings.petVisible !== false); setReady(true); }
      }).catch(() => { if (active) setError(true); });
    };
    refresh();
    window.addEventListener('focus', refresh);
    return () => { active = false; window.removeEventListener('focus', refresh); };
  }, []);
  async function change(next: boolean) {
    if (!window.settings || busy) return;
    setBusy(true);
    setError(false);
    try {
      await window.settings.saveGeneral({ petVisible: next });
      setVisible(next);
    } catch { setError(true); }
    finally { setBusy(false); }
  }
  return <div className="cy-desktop-companion-toggle">
    <div className="cy-desktop-companion-toggle__row">
      <PawPrint size={17} aria-hidden="true" />
      <span>{t('settingsPage.pet')}</span>
      <SettingsSwitch checked={visible} ariaLabel={t('settingsPage.petVisible')} disabled={!ready} loading={busy} onChange={next => void change(next)} />
    </div>
    {error && <small role="alert">{t('settingsPage.saveFailed')}</small>}
  </div>;
}
