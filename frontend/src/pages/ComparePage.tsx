import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { addToCart, getProduct } from '../api/client';
import type { Product } from '../api/client';
import PriceTag from '../components/PriceTag';
import StarRating from '../components/StarRating';
import StockNotice from '../components/StockNotice';
import { useBadges } from '../context/BadgeContext';
import { useCompare } from '../context/compare';
import { useMiniCart } from '../context/miniCart';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';
import { useToast } from '../hooks/useToast';

// Catalog details remember which list they were read for; products that could not be read are listed apart.
interface Details { ids: string; products: Record<string, Product>; missing: string[]; }

/** Picked products side by side, re-read from the catalog so prices and stock are current. */
export default function ComparePage() {
  const { t } = useLocale();
  const { items, remove, clear } = useCompare();
  const { currentUser } = usePersona();
  const canShop = currentUser?.persona === 'Customer' || currentUser?.persona === 'Admin';
  const { syncCart } = useBadges();
  const { showAddedToCart } = useMiniCart();
  const { toast, showToast } = useToast();
  const [details, setDetails] = useState<Details>({ ids: '', products: {}, missing: [] });
  const [adding, setAdding] = useState<string | null>(null);
  const ids = items.map(i => i.id).join(',');

  useEffect(() => {
    if (!ids) return;
    let current = true;
    const wanted = ids.split(',');
    Promise.allSettled(wanted.map(id => getProduct(id))).then(results => {
      if (!current) return;
      const products: Record<string, Product> = {};
      const missing: string[] = [];
      results.forEach((r, i) => {
        if (r.status === 'fulfilled') products[wanted[i]] = r.value;
        else missing.push(wanted[i]);
      });
      setDetails({ ids, products, missing });
    });
    return () => { current = false; };
  }, [ids]);

  // While a shorter list reloads, keep showing what was already read for the products still on it.
  const products = items.flatMap(i => (details.products[i.id] ? [details.products[i.id]] : []));
  const missing = items.filter(i => details.missing.includes(i.id));
  const loading = !!ids && details.ids !== ids && products.length === 0;

  async function handleAdd(product: Product, trigger: HTMLButtonElement) {
    if (!currentUser) return;
    setAdding(product.id);
    try {
      const res = await addToCart(currentUser.id, product.id, 1);
      syncCart(res.cart);
      showAddedToCart(res.cart, [product.id], trigger);
    } catch { showToast(t('home.addToCartFailed')); }
    setAdding(null);
  }

  if (items.length === 0) {
    return (
      <div data-testid="compare-page">
        <h1>{t('compare.title')}</h1>
        <div className="empty-state" data-testid="compare-empty">
          <p>{t('compare.empty')}</p>
          <Link to="/search" className="section-link" data-testid="compare-browse">{t('compare.browse')}</Link>
        </div>
      </div>
    );
  }

  // Badges only mean something when there is a real difference to point at.
  const currencies = new Set(products.map(p => p.currency));
  const prices = products.map(p => p.price);
  const lowest = currencies.size === 1 && new Set(prices).size > 1 ? Math.min(...prices) : null;
  const rated = products.filter(p => (p.reviewCount ?? 0) > 0);
  const ratings = rated.map(p => p.averageRating ?? 0);
  const topRating = rated.length > 1 && new Set(ratings).size > 1 ? Math.max(...ratings) : null;

  return (
    <div data-testid="compare-page">
      <div className="compare-header">
        <h1>{t('compare.title')}</h1>
        <button type="button" className="btn-link" data-testid="compare-clear" onClick={clear}>{t('compare.clear')}</button>
      </div>
      {items.length < 2 && <p className="notice" data-testid="compare-need-more">{t('compare.pickMore')}</p>}
      {missing.length > 0 && (
        <div className="notice" data-testid="compare-missing">
          <p>{t('compare.missing')}</p>
          <ul className="compare-missing-list">
            {missing.map(item => (
              <li key={item.id}>
                {item.name}{' '}
                <button type="button" className="btn-link" data-testid={`compare-remove-${item.id}`} onClick={() => remove(item.id)}>{t('compare.remove')}</button>
              </li>
            ))}
          </ul>
        </div>
      )}
      {loading && <div data-testid="compare-loading" role="status">{t('home.loading')}</div>}
      {products.length > 0 && (
        <div className="table-scroll">
          <table className="compare-table" data-testid="compare-table">
            <caption className="sr-only">{t('compare.caption')}</caption>
            <thead>
              <tr>
                <td />
                {products.map(p => (
                  <th key={p.id} scope="col" data-testid={`compare-col-${p.id}`}>
                    <img src={p.imageUrl || 'https://placehold.co/200x150'} alt="" className="compare-img" />
                    <Link to={`/product/${p.id}`} className="compare-name" id={`compare-name-${p.id}`} data-testid={`compare-name-${p.id}`}>{p.name}</Link>
                    <button
                      type="button"
                      className="btn-link compare-remove"
                      data-testid={`compare-remove-${p.id}`}
                      aria-label={t('compare.removeItem', { name: p.name })}
                      onClick={() => remove(p.id)}
                    >{t('compare.remove')}</button>
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              <tr>
                <th scope="row">{t('compare.price')}</th>
                {products.map(p => (
                  <td key={p.id}>
                    <PriceTag product={p} testId={`compare-price-${p.id}`} />
                    {lowest !== null && p.price === lowest && (
                      <span className="compare-badge" data-testid={`compare-lowest-${p.id}`}>{t('compare.lowestPrice')}</span>
                    )}
                  </td>
                ))}
              </tr>
              <tr>
                <th scope="row">{t('compare.rating')}</th>
                {products.map(p => (
                  <td key={p.id} data-testid={`compare-rating-${p.id}`}>
                    {(p.reviewCount ?? 0) > 0
                      ? <StarRating rating={p.averageRating ?? 0} count={p.reviewCount} />
                      : <span className="compare-muted">{t('compare.noRatings')}</span>}
                    {topRating !== null && (p.reviewCount ?? 0) > 0 && p.averageRating === topRating && (
                      <span className="compare-badge" data-testid={`compare-top-rated-${p.id}`}>{t('compare.topRated')}</span>
                    )}
                  </td>
                ))}
              </tr>
              <tr>
                <th scope="row">{t('product.category')}</th>
                {products.map(p => <td key={p.id} data-testid={`compare-category-${p.id}`}>{p.category}</td>)}
              </tr>
              <tr>
                <th scope="row">{t('compare.availability')}</th>
                {products.map(p => <td key={p.id}><StockNotice stock={p.stock} testId={`compare-stock-${p.id}`} /></td>)}
              </tr>
              <tr>
                <th scope="row">{t('compare.description')}</th>
                {products.map(p => <td key={p.id} className="compare-desc">{p.description}</td>)}
              </tr>
              {canShop && (
                <tr>
                  <td />
                  {products.map(p => (
                    <td key={p.id}>
                      <button
                        type="button"
                        className="btn-add-cart"
                        data-testid={`compare-add-${p.id}`}
                        aria-describedby={`compare-name-${p.id}`}
                        disabled={p.stock <= 0 || adding !== null}
                        onClick={e => handleAdd(p, e.currentTarget)}
                      >{t('product.addToCart')}</button>
                    </td>
                  ))}
                </tr>
              )}
            </tbody>
          </table>
        </div>
      )}
      <div className="toast-region" role="status" aria-live="polite">
        {toast && <div className="toast" data-testid="compare-toast">{toast}</div>}
      </div>
    </div>
  );
}
