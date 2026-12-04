export type Theme = 'light' | 'dark';

const STORAGE_KEY = 'nakshatra_theme';
export const DARK_QUERY = '(prefers-color-scheme: dark)';

/** The theme the shopper picked in this browser, or null while they follow the system setting. */
export function storedTheme(): Theme | null {
  try {
    const value = localStorage.getItem(STORAGE_KEY);
    return value === 'light' || value === 'dark' ? value : null;
  } catch { return null; }
}

export const systemTheme = (): Theme => (window.matchMedia?.(DARK_QUERY).matches ? 'dark' : 'light');

/** The theme on the page now; index.css keys its colour tokens off this attribute. */
export const activeTheme = (): Theme => (document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light');

export function applyTheme(theme: Theme) {
  document.documentElement.dataset.theme = theme;
}

export function saveTheme(theme: Theme) {
  try { localStorage.setItem(STORAGE_KEY, theme); } catch { /* storage is full or disabled */ }
  applyTheme(theme);
}
