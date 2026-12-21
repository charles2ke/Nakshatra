import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useLocale, LOCALE_NAMES } from '../i18n/LocaleContext';
import type { Locale } from '../i18n/LocaleContext';
import LanguageFlag from './LanguageFlag';

/** Shows the flag of the language on screen; opens a list of flags with the language names to pick another. */
export default function LanguageSwitcher() {
  const { locale, setLocale, t } = useLocale();
  const [open, setOpen] = useState(false);
  const containerRef = useRef<HTMLDivElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLUListElement>(null);
  const label = `${t('lang.switcher.label')}: ${LOCALE_NAMES[locale]}`;

  useLayoutEffect(() => {
    if (!open) return;
    function keepMenuInViewport() {
      const menu = menuRef.current;
      if (!menu) return;
      menu.style.transform = '';
      const { left, right } = menu.getBoundingClientRect();
      const offset = Math.max(0, -left) - Math.max(0, right - window.innerWidth);
      menu.style.transform = `translateX(${offset}px)`;
    }
    keepMenuInViewport();
    window.addEventListener('resize', keepMenuInViewport);
    return () => window.removeEventListener('resize', keepMenuInViewport);
  }, [open]);

  useEffect(() => {
    if (!open) return;
    function onKeyDown(e: KeyboardEvent) {
      if (e.key !== 'Escape') return;
      setOpen(false);
      buttonRef.current?.focus();
    }
    function onPointerDown(e: MouseEvent) {
      if (!containerRef.current?.contains(e.target as Node)) setOpen(false);
    }
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('mousedown', onPointerDown);
    return () => {
      document.removeEventListener('keydown', onKeyDown);
      document.removeEventListener('mousedown', onPointerDown);
    };
  }, [open]);

  function pick(code: Locale) {
    setLocale(code);
    setOpen(false);
    buttonRef.current?.focus();
  }

  return (
    <div className="lang-switcher" data-testid="lang-switcher" ref={containerRef}>
      <button
        type="button"
        ref={buttonRef}
        className="lang-switcher-btn"
        data-testid="lang-switcher-btn"
        aria-label={label}
        title={label}
        aria-expanded={open}
        aria-controls={open ? 'lang-menu' : undefined}
        onClick={() => setOpen(o => !o)}
      >
        <LanguageFlag locale={locale} />
      </button>
      {open && (
        <ul id="lang-menu" className="lang-menu" data-testid="lang-menu" aria-label={t('lang.switcher.label')} ref={menuRef}>
          {(Object.entries(LOCALE_NAMES) as [Locale, string][]).map(([code, name]) => (
            <li key={code}>
              <button
                type="button"
                className="lang-option"
                data-testid={`lang-option-${code}`}
                aria-current={code === locale ? 'true' : undefined}
                onClick={() => pick(code)}
              >
                <LanguageFlag locale={code} />
                <span lang={code}>{name}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
