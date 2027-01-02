import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { getUser } from '../api/client';
import type { Persona, User } from '../api/client';
import { usePersona } from '../context/PersonaContext';
import { useBadges } from '../context/BadgeContext';
import { useLocale } from '../i18n/LocaleContext';

interface ProfileLink { key: string; icon: string; labelKey: string; to: string; allow: Persona[]; }
interface ProfileGroup { key: string; titleKey: string; links: ProfileLink[]; }

const ALL: Persona[] = ['Customer', 'Vendor', 'Admin', 'FulfillmentAgent'];

// Every section a signed-in user can reach, grouped; each persona only sees the links its routes allow.
const GROUPS: ProfileGroup[] = [
  { key: 'shopping', titleKey: 'profile.group.shopping', links: [
    { key: 'cart',     icon: '🛒', labelKey: 'nav.cart',     to: '/cart',     allow: ['Customer', 'Admin'] },
    { key: 'wishlist', icon: '❤️', labelKey: 'nav.wishlist', to: '/wishlist', allow: ['Customer', 'Admin'] },
    { key: 'compare',  icon: '⚖️', labelKey: 'compare.title', to: '/compare', allow: ['Customer', 'Admin'] },
  ] },
  { key: 'orders', titleKey: 'profile.group.orders', links: [
    { key: 'orders',  icon: '📦', labelKey: 'nav.orders',  to: '/orders',  allow: ALL },
    { key: 'billing', icon: '🧾', labelKey: 'nav.billing', to: '/billing', allow: ['Customer', 'Vendor', 'Admin'] },
    { key: 'gift-cards',    icon: '🎁', labelKey: 'giftCards.title',     to: '/gift-cards',    allow: ['Customer', 'Admin'] },
    { key: 'subscriptions', icon: '🔁', labelKey: 'subscriptions.title', to: '/subscriptions', allow: ['Customer', 'Admin'] },
  ] },
  { key: 'account', titleKey: 'profile.group.account', links: [
    { key: 'addresses',     icon: '📍', labelKey: 'nav.addresses',     to: '/addresses',     allow: ['Customer', 'Admin'] },
    { key: 'notifications', icon: '🔔', labelKey: 'nav.notifications', to: '/notifications', allow: ALL },
  ] },
  { key: 'selling', titleKey: 'profile.group.selling', links: [
    { key: 'inventory',      icon: '📋', labelKey: 'nav.inventory',      to: '/inventory',      allow: ['Vendor', 'Admin'] },
    { key: 'products-setup', icon: '🛍️', labelKey: 'nav.setup.products', to: '/setup/products', allow: ['Vendor', 'Admin'] },
    { key: 'analytics',      icon: '📊', labelKey: 'analytics.title',    to: '/analytics',      allow: ['Vendor', 'Admin'] },
  ] },
  { key: 'operations', titleKey: 'profile.group.operations', links: [
    { key: 'fulfillment', icon: '🚚', labelKey: 'nav.fulfillment', to: '/fulfillment', allow: ['FulfillmentAgent', 'Admin'] },
  ] },
  { key: 'admin', titleKey: 'profile.group.admin', links: [
    { key: 'vendors-setup', icon: '🏪', labelKey: 'nav.setup.vendors', to: '/setup/vendors', allow: ['Admin'] },
    { key: 'users-setup',   icon: '👥', labelKey: 'nav.setup.users',   to: '/setup/users',   allow: ['Admin'] },
    { key: 'coupons-setup', icon: '🎟️', labelKey: 'nav.setup.coupons', to: '/setup/coupons', allow: ['Admin'] },
  ] },
];

export default function ProfilePage() {
  const { currentUser } = usePersona();
  const { t, formatDate, formatNumber } = useLocale();
  const { cartCount, unreadCount } = useBadges();
  // Remembers whose details they are, so switching persona never shows the previous user's email.
  const [loaded, setLoaded] = useState<{ userId: string; user: User | null } | null>(null);
  const userId = currentUser?.id;

  useEffect(() => {
    if (!userId) return;
    let current = true;
    getUser(userId)
      .then(user => { if (current) setLoaded({ userId, user }); })
      .catch(() => { if (current) setLoaded({ userId, user: null }); });
    return () => { current = false; };
  }, [userId]);

  if (!currentUser) return <div>{t('cart.noUser')}</div>;

  const details = loaded?.userId === currentUser.id ? loaded.user : null;
  const counts: Record<string, number> = { cart: cartCount, notifications: unreadCount };
  const groups = GROUPS
    .map(g => ({ ...g, links: g.links.filter(l => l.allow.includes(currentUser.persona)) }))
    .filter(g => g.links.length > 0);

  return (
    <div className="profile-page" data-testid="profile-page">
      <h1>{t('profile.title')}</h1>
      <section className="profile-card" data-testid="profile-card" aria-labelledby="profile-name">
        <div className="profile-avatar" aria-hidden="true">{currentUser.name.trim().charAt(0).toUpperCase()}</div>
        <div className="profile-details">
          <h2 id="profile-name" data-testid="profile-name">{currentUser.name}</h2>
          <span className="persona-badge" data-testid="profile-persona">{t(`profile.persona.${currentUser.persona}`)}</span>
          {details?.email && <div data-testid="profile-email">{details.email}</div>}
          {details?.createdAt && (
            <div className="profile-since" data-testid="profile-since">
              {t('profile.memberSince', { date: formatDate(details.createdAt) })}
            </div>
          )}
        </div>
      </section>
      <div className="profile-groups">
        {groups.map(g => (
          <section key={g.key} className="profile-group" data-testid={`profile-group-${g.key}`} aria-labelledby={`profile-group-${g.key}-title`}>
            <h2 id={`profile-group-${g.key}-title`}>{t(g.titleKey)}</h2>
            <ul>
              {g.links.map(l => {
                const count = counts[l.key] ?? 0;
                return (
                  <li key={l.key}>
                    <Link to={l.to} className="profile-link" data-testid={`profile-link-${l.key}`}>
                      <span aria-hidden="true">{l.icon}</span>
                      <span>{t(l.labelKey)}</span>
                      {count > 0 && <span className="profile-count" data-testid={`profile-link-${l.key}-count`}>{formatNumber(count)}</span>}
                    </Link>
                  </li>
                );
              })}
            </ul>
          </section>
        ))}
      </div>
    </div>
  );
}
