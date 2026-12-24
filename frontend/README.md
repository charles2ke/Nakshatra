# Nakshatra Frontend

React + Vite + TypeScript shopping portal frontend.

## Getting Started

Use Node.js 26, the version `frontend.Dockerfile` and the Pages workflow build with.

```bash
cd frontend
npm install
npm run dev
```

Open http://localhost:5173

## Environment Variables

- `VITE_API_BASE_URL` — Backend API base URL (default: `http://localhost:5000`)
- `VITE_DEMO_MODE` — set to `true` to run without a backend: `src/api/demo.ts` answers every API
  call in the browser from sample data (mirroring the backend seed) and keeps changes in local
  storage. The GitHub Pages build turns it on when no `VITE_API_BASE_URL` is configured. Add any
  new endpoint in `src/api/client.ts` to `demo.ts` too, or it fails in the live demo.

## Running Tests

```bash
npx playwright install --with-deps chromium
npm run test:e2e
```

The e2e tests mock every `/api/*` call, so no backend is needed. The `demo` Playwright project
(`e2e/demo.spec.ts`) instead starts a second dev server on port 5174 with `VITE_DEMO_MODE=true`
and checks the GitHub Pages demo end to end without any mocks:

- `e2e/helpers.ts` holds the fixtures, the persona injectors and `mockAllApis(page)`. The address
  book, wish list and coupon mocks (`mockAddressBook`, `mockWishList`, `mockCoupons`) keep state
  for the page and follow the service rules, the review mock in `mockAllApis` remembers each
  shopper's helpful votes, and `priceCheckout()` mirrors the order service's pricing for
  `/api/orders/quote`.
- `e2e/app.spec.ts` covers navigation, personas, locales, accessibility and the core flows;
  `e2e/shopping.spec.ts` covers deals, recently viewed, Buy Now, reviews, questions and answers,
  stock alerts, the wish list, search refinements, saved for later, carts mixing currencies,
  addresses, delete confirmations, checkout options, order filters, returns, coupon setup, and
  delivery and expiry dates in other time zones; `e2e/experiences.spec.ts` covers the mini-cart and
  free-shipping progress, quick view, product comparison, frequently bought together, *Inspired by
  your browsing history*, search facets and filter chips, price-drop alerts and dark mode, and runs
  axe colour-contrast checks over those features in both themes.
- `mockAllApis` also answers bulk cart adds, `/api/recommendations/for-you` and
  `/api/orders/shipping-policy` (free shipping from ₹2,500). `pricedCart(lines)` builds a cart from
  the exported `CATALOG` fixtures.
- The route registered last wins, and `**/api/search**` also matches `/api/search/suggest`, so
  override search results with a URL predicate rather than another glob.
- A glob is matched against the whole URL, query string included: `**/api/products/*/reviews`
  does not match `.../reviews?userId=u1`. Use a regular expression such as
  `/\/reviews(\?.*)?$/` for routes the portal calls with query parameters.
- Tests that assert dates pin `test.use({ timezoneId: 'UTC' })` and `page.clock.setFixedTime(...)`.
  The `west of UTC` and `east of UTC` blocks in `shopping.spec.ts` run in `America/New_York` and
  `Asia/Kolkata` time instead, so a calendar day that shifts with the browser's time zone fails them.
- The search page's checkboxes follow the URL, so they only show as ticked after the route updates.
  Use `click()` followed by `expect(...).toBeChecked()` rather than `check()`, which fails when the
  state does not change at once.
- Adding to the cart opens the mini-cart, a modal that makes the page behind it inert; close it
  (`mini-cart-close` or `Escape`) before interacting with the page again.
- Tests save screenshots to `e2e/screenshots/`.

## Build

```bash
npm run build
```

---

## UX conventions

- **Design tokens** live in `src/index.css` (`:root`): colours, radii, shadows and spacing. Use the
  variables instead of hard-coded hex values so a theme change stays in one place.
- **Dark mode** overrides the colour tokens in `:root[data-theme="dark"]`, so styles built on the
  tokens work in both themes. An inline script in `index.html` sets `data-theme` before the first
  paint, so the wrong theme never flashes; it follows `prefers-color-scheme` until the shopper picks
  a theme with `ThemeToggle`, and the pick is stored in `localStorage` key `nakshatra_theme`
  (`src/theme.ts` holds the same logic for the app).
- **Header tabs are icons.** Each `NAV` entry in `Layout.tsx` has an emoji `icon`; the translated label
  is kept in a visually hidden span and the `title` tooltip, so it stays the link's accessible name
  (tests use `toHaveAccessibleName`). The language picker (a flag button) and theme toggle share a
  compact `header-prefs` group. `expectNavOnOneLine` in the Spanish test and the newer locale tests
  (`app.spec.ts`) checks that the Customer nav stays on one line at 1280 px. Below 640 px the nav takes
  its own row.
- **Dialogs and drawers** use `ModalDialog` (`src/components/ModalDialog.tsx`), a native `<dialog>`
  opened with `showModal()`: the page behind it is inert, `Escape` or a backdrop click closes it,
  and focus returns to the element that opened it.
- **Adding to the cart** calls `useMiniCart().showAddedToCart(cart, addedIds)` with the server's
  cart instead of showing a toast; the mini-cart marks the added lines and shows progress towards
  free shipping (`FreeShippingProgress`, which reads `/api/orders/shipping-policy` once per page
  load).
- **Comparison**: `CompareToggle` adds a product to the list from `useCompare()` (up to four,
  stored per user in `localStorage` key `nakshatra_compare_<userId>`), and `CompareTray` links to
  `/compare`.
- **Every interactive element carries a `data-testid`** so Playwright can target it without relying
  on visible text, which changes per locale.
- **Destructive actions** (removing an address or a wish-list item, deleting a coupon or a product)
  open `ConfirmPanel` (`src/components/ConfirmPanel.tsx`) inline rather than acting at once. Focus
  starts on *Keep*, so an accidental `Enter` deletes nothing; *Keep* or `Escape` closes the panel
  and returns focus to the opening button, which sets `aria-expanded` and `aria-controls`.
- **Accessibility baseline**: a skip link jumps to `#main-content`, all focusable elements get a
  visible `:focus-visible` ring, icon-only controls have `aria-label`s, toasts sit in an
  `aria-live="polite"` region, and the persona menu is keyboard operable (closes on `Escape` or an
  outside click).
- **Loading and empty states**: lists render shimmer placeholders (`.skeleton-card`) while loading
  and an `.empty-state` panel with an actionable hint when there is nothing to show — never a blank
  page.
- **Motion** is disabled automatically under `prefers-reduced-motion: reduce`.
- **Responsive**: the header wraps and wide tables are wrapped in `.table-scroll` so they scroll
  horizontally on small screens instead of overflowing the page.
- **API errors**: `request()` in `src/api/client.ts` throws the server's `{ error }` message, so show
  `errorMessage(e)` in a `role="alert"` element rather than a generic failure text.
- **Header badges** come from `BadgeContext` (`useBadges()`). Pages that change the cart or the
  notification feed call `syncCart(cart)` / `syncUnread(count)` with the server response, or
  `refreshBadges()` when they have no fresh data; counts also refresh on every navigation.
- **Type-ahead**: `SuggestInput` is an ARIA combobox over `/api/search/suggest` (arrow keys,
  `Enter`, `Escape`); reuse it for any keyword field.
- **Recently viewed** products are kept per user in the browser (`localStorage` key
  `nakshatra_recent_<userId>`, the last 10 product ids) by `useRecentlyViewed`; the history is not
  stored on the server. `useForYou` sends those ids to `/api/recommendations/for-you` for the
  *Inspired by your browsing history* strip.

---

## Localization (i18n)

The app uses a lightweight, zero-dependency i18n layer built on plain React context.

### How it works

| File | Purpose |
|------|---------|
| `src/i18n/LocaleContext.tsx` | `LocaleProvider`, `useLocale()` hook — provides `t()`, `formatCurrency()`, `formatDate()`, `formatDay()`, `formatNumber()` |
| `src/i18n/locales/en.json` | English catalog (default, and the source for every other catalog) |
| `src/i18n/locales/bn.json` | Bengali catalog |
| `src/i18n/locales/de.json` | German catalog |
| `src/i18n/locales/es.json` | Spanish catalog |
| `src/i18n/locales/fr.json` | French catalog |
| `src/i18n/locales/ga.json` | Irish catalog |
| `src/i18n/locales/hi.json` | Hindi catalog |
| `src/i18n/locales/it.json` | Italian catalog |
| `src/i18n/locales/zh.json` | Simplified Chinese catalog |
| `src/components/LanguageSwitcher.tsx` | Flag button in the header (named "Language: <name>") that opens a menu of flags with the native language names; Escape or a click outside closes it |
| `src/components/LanguageFlag.tsx` | Inline SVG flag per locale (SVG rather than flag emoji, which Windows shows as letters) |

- Selected locale is persisted in `localStorage` key `nakshatra_locale`.
- English is bundled with the app; every other catalog is a separate chunk that downloads the first time its
  language is shown. On a reload with a stored language the page renders once that catalog has arrived, and
  a switch keeps the current language on screen until the new catalog is in. If a download fails, the page
  stays in the language it shows (English on a first load) and the switcher goes back to it.
- `document.documentElement.lang` follows the language on screen.
- If a key is missing in the active locale the app falls back to `en` and logs a `console.warn` **once** per key.
  `e2e/app.spec.ts` fails if a catalog lacks a key of `en.json` or changes its `{placeholders}`, so add every
  new key to all catalogs.
- Numbers/currencies use `Intl.NumberFormat`; dates use `Intl.DateTimeFormat` with the active locale.
  Bengali is formatted with Latin digits (`bn-u-nu-latn`, see `INTL_LOCALES`), because some numbers, such
  as cart quantities and stock levels, are rendered without `formatNumber()`. Irish falls back to Irish
  English (`['ga', 'en-IE']`): Chromium has no Irish locale data, so dates there read "4 Nov 2026" rather
  than the US "Nov 4, 2026".
- `formatDate()` shows a moment in time (an order's `createdAt`, a status timestamp) in the browser's
  time zone. `formatDay()` shows a calendar day that the server sends in UTC (an estimated delivery
  date, a coupon's expiry) in UTC, so it reads as the same day in every time zone; a value without a
  zone is read as UTC as well.

### Adding a new locale

1. Copy `src/i18n/locales/en.json` to e.g. `src/i18n/locales/pt.json`.
2. Translate all values (keys and `{placeholders}` must stay identical).
3. Add `'pt'` to the `Locale` type, `LOCALE_NAMES` (the switcher lists the locales in this order) and
   `LOADERS`, which downloads the catalog the first time Portuguese is shown:
   ```ts
   export type Locale = 'bn' | 'de' | 'en' | 'es' | 'fr' | 'ga' | 'hi' | 'it' | 'pt' | 'zh';
   export const LOCALE_NAMES: Record<Locale, string> = { /* … */ it: 'Italiano', pt: 'Português', zh: '简体中文' };
   const LOADERS: Record<Exclude<Locale, 'en'>, () => Promise<{ default: Catalog }>> = {
     /* … */
     pt: () => import('./locales/pt.json'),
     zh: () => import('./locales/zh.json'),
   };
   ```
4. The language switcher will automatically show the new option.
5. If `Intl.DateTimeFormat.supportedLocalesOf(['pt'])` is empty in Chromium, dates and numbers fall back to US
   English; give the language a fallback in `INTL_LOCALES`, as Irish has.
