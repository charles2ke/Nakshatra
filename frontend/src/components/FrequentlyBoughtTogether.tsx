import { useState } from 'react';
import { Link } from 'react-router-dom';
import { bulkAddToCart, errorMessage } from '../api/client';
import type { Product } from '../api/client';
import PriceTag from './PriceTag';
import { useBadges } from '../context/BadgeContext';
import { useMiniCart } from '../context/miniCart';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';

const MAX_COMPANIONS = 2;

interface Props {
  product: Product;
  /** Products often bought with this one, best match first. */
  recommendations: Product[];
  onError: (message: string) => void;
}

/** The product plus the in-stock items most often bought with it, added to the cart in one step. */
export default function FrequentlyBoughtTogether({ product, recommendations, onError }: Props) {
  const { t, formatCurrency, formatNumber } = useLocale();
  const { currentUser } = usePersona();
  const canShop = currentUser?.persona === 'Customer' || currentUser?.persona === 'Admin';
  const { syncCart } = useBadges();
  const { showAddedToCart } = useMiniCart();
  const [unchecked, setUnchecked] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);

  // One total only makes sense in one currency.
  const companions = recommendations
    .filter(r => r.id !== product.id && r.stock > 0 && r.currency === product.currency)
    .slice(0, MAX_COMPANIONS);
  if (product.stock <= 0 || companions.length === 0) return null;

  const bundle = [product, ...companions];
  const selected = bundle.filter(p => !unchecked.includes(p.id));
  const total = selected.reduce((sum, p) => sum + p.price, 0);
  const toggle = (id: string) => setUnchecked(prev => (prev.includes(id) ? prev.filter(x => x !== id) : [...prev, id]));

  async function handleAdd(trigger: HTMLButtonElement) {
    if (!currentUser || selected.length === 0) return;
    setBusy(true);
    try {
      const cart = await bulkAddToCart(currentUser.id, selected.map(p => ({ productId: p.id, quantity: 1 })));
      syncCart(cart);
      showAddedToCart(cart, selected.map(p => p.id), trigger);
    } catch (e) {
      onError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section className="fbt" data-testid="fbt-section" aria-labelledby="fbt-title">
      <h2 id="fbt-title">{t('fbt.title')}</h2>
      <div className="fbt-body">
        <ul className="fbt-items">
          {bundle.map((p, index) => {
            const checked = !unchecked.includes(p.id);
            return (
              <li key={p.id} className={checked ? 'fbt-item' : 'fbt-item is-unchecked'} data-testid={`fbt-item-${p.id}`}>
                <input
                  type="checkbox"
                  className="fbt-check"
                  data-testid={`fbt-check-${p.id}`}
                  aria-label={t('fbt.include', { name: p.name })}
                  checked={checked}
                  onChange={() => toggle(p.id)}
                />
                <img src={p.imageUrl || 'https://placehold.co/120x90'} alt="" className="fbt-img" />
                <div className="fbt-info">
                  {index === 0
                    ? <span className="fbt-name"><strong>{t('fbt.thisItem')}</strong> {p.name}</span>
                    : <Link to={`/product/${p.id}`} className="fbt-name" data-testid={`fbt-link-${p.id}`}>{p.name}</Link>}
                  <PriceTag product={p} testId={`fbt-price-${p.id}`} />
                </div>
              </li>
            );
          })}
        </ul>
        <div className="fbt-summary">
          <div className="fbt-total" data-testid="fbt-total">{t('fbt.total', { total: formatCurrency(total, product.currency) })}</div>
          <button
            type="button"
            className="btn-add-cart"
            data-testid="fbt-add"
            disabled={!canShop || selected.length === 0 || busy}
            onClick={e => handleAdd(e.currentTarget)}
          >
            {selected.length === bundle.length
              ? t('fbt.addAll', { count: formatNumber(selected.length) })
              : t('fbt.addSelected', { count: formatNumber(selected.length) })}
          </button>
        </div>
      </div>
    </section>
  );
}
