import { createContext, useContext, useState, useCallback, useEffect } from 'react';
import type { ReactNode } from 'react';
import en from './locales/en.json';

export type Locale = 'bn' | 'de' | 'en' | 'es' | 'fr' | 'ga' | 'hi' | 'it' | 'zh';

// The language switcher lists the locales in this order.
export const LOCALE_NAMES: Record<Locale, string> = {
  bn: 'বাংলা',
  de: 'Deutsch',
  en: 'English',
  es: 'Español',
  fr: 'Français',
  ga: 'Gaeilge',
  hi: 'हिन्दी',
  it: 'Italiano',
  zh: '简体中文',
};

type Catalog = Record<string, string>;

// English is bundled because it is the default and the fallback for missing keys. Every other catalog is
// its own chunk, downloaded the first time its language is shown.
const LOADERS: Record<Exclude<Locale, 'en'>, () => Promise<{ default: Catalog }>> = {
  bn: () => import('./locales/bn.json'),
  de: () => import('./locales/de.json'),
  es: () => import('./locales/es.json'),
  fr: () => import('./locales/fr.json'),
  ga: () => import('./locales/ga.json'),
  hi: () => import('./locales/hi.json'),
  it: () => import('./locales/it.json'),
  zh: () => import('./locales/zh.json'),
};

const english: Catalog = en;
const catalogs: Partial<Record<Locale, Catalog>> = { en: english };

async function loadCatalog(locale: Locale): Promise<void> {
  if (locale !== 'en' && !catalogs[locale]) catalogs[locale] = (await LOADERS[locale]()).default;
}

// Intl writes Bengali numbers and dates in Bengali digits, but some numbers (cart quantities, stock
// levels) are rendered as they are, so Bengali formats with Latin digits to keep one script per page.
// Chromium has no Irish locale data and would fall back to US English ("Nov 4, 2026"); Irish English keeps
// the Irish day-month order there, while browsers with Irish data still use it.
const INTL_LOCALES: Partial<Record<Locale, string | string[]>> = { bn: 'bn-u-nu-latn', ga: ['ga', 'en-IE'] };

const warned = new Set<string>();

function lookup(locale: Locale, key: string, vars?: Record<string, string>): string {
  let msg = (catalogs[locale] ?? english)[key];
  if (msg === undefined) {
    if (locale !== 'en' && !warned.has(key)) {
      console.warn(`[i18n] Missing key "${key}" in locale "${locale}", falling back to "en"`);
      warned.add(key);
    }
    msg = english[key] ?? key;
  }
  if (vars) {
    Object.entries(vars).forEach(([k, v]) => { msg = msg.replace(`{${k}}`, v); });
  }
  return msg;
}

interface LocaleContextValue {
  /** The language picked in the switcher. Text and formats change to it once its catalog has downloaded. */
  locale: Locale;
  setLocale: (l: Locale) => void;
  t: (key: string, vars?: Record<string, string>) => string;
  formatCurrency: (amount: number, currency: string) => string;
  formatDate: (iso: string) => string;
  formatDay: (iso: string) => string;
  formatNumber: (n: number) => string;
}

const LocaleContext = createContext<LocaleContextValue>({
  locale: 'en',
  setLocale: () => {},
  t: (k) => k,
  formatCurrency: (a, c) => `${c} ${a}`,
  formatDate: (s) => s,
  formatDay: (s) => s,
  formatNumber: (n) => String(n),
});

const LS_KEY = 'nakshatra_locale';

interface LocaleState {
  picked: Locale;
  // The locale on screen. It stays on the previous language while the picked one's catalog downloads,
  // and is unset until the catalog of a stored non-English choice arrives.
  shown?: Locale;
}

export function LocaleProvider({ children }: { children: ReactNode }) {
  const [{ picked, shown }, setState] = useState<LocaleState>(() => {
    const stored = localStorage.getItem(LS_KEY);
    const picked = (stored && Object.hasOwn(LOCALE_NAMES, stored) ? stored : 'en') as Locale;
    return { picked, shown: catalogs[picked] ? picked : undefined };
  });

  const setLocale = useCallback((l: Locale) => {
    setState(s => ({ ...s, picked: l }));
    localStorage.setItem(LS_KEY, l);
  }, []);

  useEffect(() => {
    loadCatalog(picked).then(
      () => setState(s => (s.picked === picked && s.shown !== picked ? { ...s, shown: picked } : s)),
      (error: unknown) => {
        // Stay on the language that is showing (English on a first load) and point the switcher back at it.
        console.warn(`[i18n] Could not load the "${picked}" catalog`, error);
        setState(s => (s.picked === picked ? { picked: s.shown ?? 'en', shown: s.shown ?? 'en' } : s));
      },
    );
  }, [picked]);

  useEffect(() => {
    if (shown) document.documentElement.lang = shown;
  }, [shown]);

  const locale = shown ?? 'en';

  const t = useCallback(
    (key: string, vars?: Record<string, string>) => lookup(locale, key, vars),
    [locale],
  );

  const intlLocale = INTL_LOCALES[locale] ?? locale;

  const formatCurrency = useCallback((amount: number, currency: string) => {
    try {
      return new Intl.NumberFormat(intlLocale, { style: 'currency', currency }).format(amount);
    } catch {
      return `${currency} ${amount.toFixed(2)}`;
    }
  }, [intlLocale]);

  const formatDate = useCallback((iso: string) => {
    try {
      return new Intl.DateTimeFormat(intlLocale, { dateStyle: 'medium' }).format(new Date(iso));
    } catch {
      return iso;
    }
  }, [intlLocale]);

  // Calendar days such as delivery estimates and coupon expiry arrive as a UTC day ("2024-06-05T00:00:00Z").
  // Formatting them in the browser's time zone would show the previous or next day away from UTC, so they
  // are formatted in UTC. A value without a zone ("2024-06-05T00:00:00") is read as UTC too, not local time.
  const formatDay = useCallback((iso: string) => {
    try {
      const utc = /T[\d:.]+$/.test(iso) ? `${iso}Z` : iso;
      return new Intl.DateTimeFormat(intlLocale, { dateStyle: 'medium', timeZone: 'UTC' }).format(new Date(utc));
    } catch {
      return iso;
    }
  }, [intlLocale]);

  const formatNumber = useCallback((n: number) => {
    return new Intl.NumberFormat(intlLocale).format(n);
  }, [intlLocale]);

  // Rendering nothing for the moment a stored language downloads avoids flashing the page in English.
  if (!shown) return null;

  return (
    <LocaleContext.Provider value={{ locale: picked, setLocale, t, formatCurrency, formatDate, formatDay, formatNumber }}>
      {children}
    </LocaleContext.Provider>
  );
}

export function useLocale() { return useContext(LocaleContext); }
