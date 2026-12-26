import { Outlet, NavLink, useLocation } from 'react-router-dom';
import type { MouseEvent } from 'react';
import { usePersona } from '../context/PersonaContext';
import { useBadges } from '../context/BadgeContext';
import { useCompare } from '../context/compare';
import PersonaSwitcher from './PersonaSwitcher';
import LanguageSwitcher from './LanguageSwitcher';
import ThemeToggle from './ThemeToggle';
import CompareTray from './CompareTray';
import DemoBanner from './DemoBanner';
import { useLocale } from '../i18n/LocaleContext';
import { DEMO_MODE } from '../api/client';
import type { Persona } from '../api/client';

interface NavItem { key: string; icon: string; labelKey: string; to: string; allow: Persona[]; }
const NAV: NavItem[] = [
  { key: 'home',             icon: '🏠', labelKey: 'nav.home',           to: '/',               allow: ['Customer','Vendor','Admin','FulfillmentAgent'] },
  { key: 'profile',          icon: '👤', labelKey: 'nav.profile',        to: '/profile',        allow: ['Customer','Vendor','Admin','FulfillmentAgent'] },
  { key: 'search',           icon: '🔍', labelKey: 'nav.search',         to: '/search',         allow: ['Customer','Admin'] },
  { key: 'cart',             icon: '🛒', labelKey: 'nav.cart',           to: '/cart',           allow: ['Customer','Admin'] },
  { key: 'wishlist',         icon: '❤️', labelKey: 'nav.wishlist',       to: '/wishlist',       allow: ['Customer','Admin'] },
  { key: 'orders',           icon: '📦', labelKey: 'nav.orders',         to: '/orders',         allow: ['Customer','Vendor','Admin','FulfillmentAgent'] },
  { key: 'addresses',        icon: '📍', labelKey: 'nav.addresses',      to: '/addresses',      allow: ['Customer','Admin'] },
  { key: 'billing',          icon: '🧾', labelKey: 'nav.billing',        to: '/billing',        allow: ['Customer','Vendor','Admin'] },
  { key: 'fulfillment',      icon: '🚚', labelKey: 'nav.fulfillment',    to: '/fulfillment',    allow: ['FulfillmentAgent','Admin'] },
  { key: 'inventory',        icon: '📋', labelKey: 'nav.inventory',      to: '/inventory',      allow: ['Vendor','Admin'] },
  { key: 'notifications',    icon: '🔔', labelKey: 'nav.notifications',  to: '/notifications',  allow: ['Customer','Vendor','Admin','FulfillmentAgent'] },
  { key: 'products-setup',   icon: '🛍️', labelKey: 'nav.setup.products', to: '/setup/products', allow: ['Vendor','Admin'] },
  { key: 'vendors-setup',    icon: '🏪', labelKey: 'nav.setup.vendors',  to: '/setup/vendors',  allow: ['Admin'] },
  { key: 'users-setup',      icon: '👥', labelKey: 'nav.setup.users',    to: '/setup/users',    allow: ['Admin'] },
  { key: 'coupons-setup',    icon: '🎟️', labelKey: 'nav.setup.coupons',  to: '/setup/coupons',  allow: ['Admin'] },
];

export default function Layout() {
  const { currentUser } = usePersona();
  const { t, formatNumber } = useLocale();
  const { cartCount, unreadCount } = useBadges();
  const counts: Record<string, number> = { cart: cartCount, notifications: unreadCount };
  const { items: compareItems } = useCompare();
  const { pathname } = useLocation();
  const showCompareTray = compareItems.length > 0 && pathname !== '/compare';

  const visibleNav = NAV.filter(n => currentUser && n.allow.includes(currentUser.persona));
  const focusMainContent = (event: MouseEvent<HTMLAnchorElement>) => {
    event.preventDefault();
    window.history.pushState(null, '', '#main-content');
    document.getElementById('main-content')?.focus();
  };

  return (
    <div className={showCompareTray ? 'app-shell has-compare-tray' : 'app-shell'}>
      <a className="skip-link" href="#main-content" data-testid="skip-link" onClick={focusMainContent}>{t('a11y.skipToContent')}</a>
      {DEMO_MODE && <DemoBanner />}
      <header className="app-header" data-testid="app-header">
        <div className="header-brand">🌟 {t('brand')}</div>
        <nav data-testid="main-nav" aria-label={t('a11y.mainNav')}>
          {visibleNav.map(n => {
            const count = counts[n.key] ?? 0;
            const countId = `nav-${n.key}-count`;
            return (
              <span key={n.to} className={count > 0 ? 'nav-item has-badge' : 'nav-item'}>
                <NavLink
                  to={n.to}
                  className={({ isActive }) => isActive ? 'nav-link active' : 'nav-link'}
                  data-testid={`nav-${n.key}`}
                  aria-describedby={count > 0 ? countId : undefined}
                  title={t(n.labelKey)}
                >
                  <span className="nav-icon" aria-hidden="true">{n.icon}</span>
                  <span className="sr-only">{t(n.labelKey)}</span>
                </NavLink>
                {count > 0 && (
                  <>
                    <span className="nav-badge" data-testid={`nav-${n.key}-badge`} aria-hidden="true">
                      {count > 99 ? '99+' : formatNumber(count)}
                    </span>
                    <span id={countId} hidden>{t(`nav.badge.${n.key}`, { count: formatNumber(count) })}</span>
                  </>
                )}
              </span>
            );
          })}
        </nav>
        <div className="header-prefs">
          <LanguageSwitcher />
          <ThemeToggle />
        </div>
        <PersonaSwitcher />
      </header>
      <main className="app-main" id="main-content" tabIndex={-1}>
        <Outlet />
      </main>
      {showCompareTray && <CompareTray />}
    </div>
  );
}
