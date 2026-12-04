import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { addToCart, errorMessage, MAX_QUANTITY } from '../api/client';
import type { Product } from '../api/client';
import ModalDialog from './ModalDialog';
import PriceTag from './PriceTag';
import StarRating from './StarRating';
import StockNotice from './StockNotice';
import { useBadges } from '../context/BadgeContext';
import { useMiniCart } from '../context/miniCart';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';
import { recordRecentlyViewed } from '../hooks/useRecentlyViewed';

interface Props { product: Product | null; onClose: () => void; }

/** A product's key details and add to cart, without leaving the list it was opened from. */
export default function QuickViewDialog({ product, onClose }: Props) {
  return (
    <ModalDialog open={!!product} onClose={onClose} labelledBy="quick-view-title" className="modal quick-view" testId="quick-view">
      {product && <QuickViewContents key={product.id} product={product} onClose={onClose} />}
    </ModalDialog>
  );
}

function QuickViewContents({ product, onClose }: { product: Product; onClose: () => void }) {
  const { t, formatNumber } = useLocale();
  const { currentUser } = usePersona();
  const userId = currentUser?.id;
  const { syncCart } = useBadges();
  const { showAddedToCart } = useMiniCart();
  const [quantity, setQuantity] = useState(1);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const outOfStock = product.stock <= 0;
  const maxQuantity = Math.min(MAX_QUANTITY, Math.max(1, product.stock));

  useEffect(() => { recordRecentlyViewed(userId, product.id); }, [userId, product.id]);

  async function handleAdd() {
    if (!currentUser) return;
    setBusy(true);
    setError('');
    try {
      const res = await addToCart(currentUser.id, product.id, quantity);
      syncCart(res.cart);
      onClose();
      showAddedToCart(res.cart, [product.id]);
    } catch (e) {
      setError(errorMessage(e));
      setBusy(false);
    }
  }

  return (
    <div className="quick-view-panel">
      <div className="dialog-header">
        <h2 id="quick-view-title" data-testid="quick-view-title">{product.name}</h2>
        <button type="button" className="dialog-close" data-testid="quick-view-close" aria-label={t('common.close')} onClick={onClose}>✕</button>
      </div>
      <div className="quick-view-layout">
        <img src={product.imageUrl || 'https://placehold.co/400x300'} alt={product.name} className="quick-view-img" />
        <div className="quick-view-info">
          {(product.reviewCount ?? 0) > 0 && (
            <StarRating rating={product.averageRating ?? 0} count={product.reviewCount} testId="quick-view-rating" />
          )}
          <PriceTag product={product} testId="quick-view-price" large />
          <StockNotice stock={product.stock} testId="quick-view-stock" />
          <p className="quick-view-desc" data-testid="quick-view-desc">{product.description}</p>
          <div className="quick-view-category">{t('product.category')}: {product.category}</div>
          {!outOfStock && (
            <label className="qty-label">
              {t('product.quantity')}
              <select data-testid="quick-view-qty" value={quantity} onChange={e => setQuantity(Number(e.target.value))}>
                {Array.from({ length: maxQuantity }, (_, i) => i + 1).map(n => <option key={n} value={n}>{formatNumber(n)}</option>)}
              </select>
            </label>
          )}
          {!currentUser && <p className="quick-view-hint" data-testid="quick-view-no-user">{t('home.addToCartNoUser')}</p>}
          {error && <div className="error" role="alert" data-testid="quick-view-error">{error}</div>}
          <div className="quick-view-actions">
            <button type="button" className="btn-add-cart" data-testid="quick-view-add" disabled={!currentUser || outOfStock || busy} onClick={handleAdd}>
              {t('product.addToCart')}
            </button>
            <Link to={`/product/${product.id}`} className="section-link" data-testid="quick-view-details">{t('quickView.details')}</Link>
          </div>
        </div>
      </div>
    </div>
  );
}
