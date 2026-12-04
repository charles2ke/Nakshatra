import { useEffect, useState } from 'react';
import { useLocale } from '../i18n/LocaleContext';
import { DARK_QUERY, activeTheme, applyTheme, saveTheme, storedTheme, systemTheme } from '../theme';
import type { Theme } from '../theme';

/** Switches dark mode on and off. Until the shopper picks, the portal follows the system setting. */
export default function ThemeToggle() {
  const { t } = useLocale();
  const [theme, setTheme] = useState<Theme>(activeTheme);

  useEffect(() => {
    const media = window.matchMedia?.(DARK_QUERY);
    if (!media) return;
    const follow = () => {
      if (storedTheme()) return;
      const next = systemTheme();
      applyTheme(next);
      setTheme(next);
    };
    media.addEventListener('change', follow);
    return () => media.removeEventListener('change', follow);
  }, []);

  const dark = theme === 'dark';
  function toggle() {
    const next: Theme = dark ? 'light' : 'dark';
    saveTheme(next);
    setTheme(next);
  }

  return (
    <button type="button" className="theme-toggle" data-testid="theme-toggle" aria-pressed={dark} title={t('theme.dark')} onClick={toggle}>
      <span aria-hidden="true">{dark ? '☀️' : '🌙'}</span>
      <span className="sr-only">{t('theme.dark')}</span>
    </button>
  );
}
