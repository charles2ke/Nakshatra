import { useLocale } from '../i18n/LocaleContext';

/** Shown when the portal runs on in-browser sample data (`VITE_DEMO_MODE`), so nobody mistakes it for a live shop. */
export default function DemoBanner() {
  const { t } = useLocale();

  async function reset() {
    (await import('../api/demo')).resetDemoData();
    window.location.assign(import.meta.env.BASE_URL);
  }

  return (
    <div className="demo-banner" role="note" data-testid="demo-banner">
      <span>{t('demo.notice')}</span>
      <button type="button" className="demo-reset" data-testid="demo-reset" onClick={reset}>{t('demo.reset')}</button>
    </div>
  );
}
