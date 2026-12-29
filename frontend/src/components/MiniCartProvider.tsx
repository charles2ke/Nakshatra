import { useCallback, useMemo, useState } from 'react';
import type { ReactNode } from 'react';
import { Link, useLocation } from 'react-router-dom';
import { cartCurrencyOf, lineCurrency } from '../api/client';
import type { Cart } from '../api/client';
import { usePersona } from '../context/PersonaContext';
import { MiniCartContext } from '../context/miniCart';
import { useLocale } from '../i18n/LocaleContext';
import FreeShippingProgress from './FreeShippingProgress';
import ModalDialog from './ModalDialog';

// Remembers the page visit and persona it opened for, so navigating or switching persona closes it.
interface Shown { cart: Cart; addedIds: string[]; owner: string; locationKey: string; returnFocus?: HTMLElement; }

/** Provides `useMiniCart()` and renders the slide-out cart that confirms an add to cart. */
export default function MiniCartProvider({ children }: { children: ReactNode }) {
  const { currentUser } = usePersona();
  const { key: locationKey } = useLocation();
  const owner = currentUser ? `${currentUser.id}:${currentUser.persona}` : '';
  const [shown, setShown] = useState<Shown | null>(null);

  // An add that finishes after the shopper has moved on opens nothing.
  if (shown && (shown.owner !== owner || shown.locationKey !== locationKey)) setShown(null);

  const showAddedToCart = useCallback(
    (cart: Cart, addedIds: string[], returnFocus?: HTMLElement) => setShown({ cart, addedIds, owner, locationKey, returnFocus }),
    [owner, locationKey],
  );
  const close = useCallback(() => setShown(null), []);
  const value = useMemo(() => ({ showAddedToCart }), [showAddedToCart]);

  return (
    <MiniCartContext.Provider value={value}>
      {children}
      <ModalDialog open={!!shown} onClose={close} returnFocus={shown?.returnFocus} labelledBy="mini-cart-title" className="drawer mini-cart" testId="mini-cart">
        {shown && <MiniCartContents cart={shown.cart} addedIds={shown.addedIds} onClose={close} />}
      </ModalDialog>
    </MiniCartContext.Provider>
  );
}

function MiniCartContents({ cart, addedIds, onClose }: { cart: Cart; addedIds: string[]; onClose: () => void }) {
  const { t, formatCurrency, formatNumber } = useLocale();
  const { currentUser } = usePersona();
  const canShop = currentUser?.persona === 'Customer' || currentUser?.persona === 'Admin';
  const currency = cartCurrencyOf(cart.items);
  const itemCount = cart.items.reduce((sum, item) => sum + item.quantity, 0);
  const unknownCurrency = cart.items.some(item => !lineCurrency(item));

  return (
    <div className="drawer-panel">
      <div className="drawer-header">
        <h2 id="mini-cart-title"><span aria-hidden="true">✓ </span>{t('miniCart.title')}</h2>
        <button type="button" className="dialog-close" data-testid="mini-cart-close" aria-label={t('common.close')} onClick={onClose}>✕</button>
      </div>
      <p className="mini-cart-count" data-testid="mini-cart-count">{itemCount === 1 ? t('miniCart.itemCountOne') : t('miniCart.itemCount', { count: formatNumber(itemCount) })}</p>
      <ul className="mini-cart-items" data-testid="mini-cart-items">
        {cart.items.map(item => {
          const added = addedIds.includes(item.productId);
          const itemCurrency = lineCurrency(item);
          const lineTotal = item.price * item.quantity;
          return (
            <li key={item.productId} className={added ? 'mini-cart-item just-added' : 'mini-cart-item'} data-testid={`mini-cart-item-${item.productId}`}>
              <span className="mini-cart-name">{item.name}</span>
              <span className="mini-cart-line-total">
                {itemCurrency ? formatCurrency(lineTotal, itemCurrency) : `${formatNumber(lineTotal)} (${t('cart.unknownCurrency')})`}
              </span>
              <span className="mini-cart-qty">{t('miniCart.qty', { count: formatNumber(item.quantity) })}</span>
              {added && <span className="mini-cart-added">{t('miniCart.justAdded')}</span>}
            </li>
          );
        })}
      </ul>
      <div className="drawer-footer">
        {currency ? (
          <>
            <div className="mini-cart-subtotal" data-testid="mini-cart-subtotal">
              <span>{t('cart.subtotal')}</span> <strong>{formatCurrency(cart.subtotal, currency)}</strong>
            </div>
            <FreeShippingProgress subtotal={cart.subtotal} currency={currency} testId="free-shipping-progress" />
          </>
        ) : cart.items.length > 0 && (
          <div className="notice" data-testid="mini-cart-currency-notice">{t(unknownCurrency ? 'cart.unknownCurrencies' : 'cart.mixedCurrencies')}</div>
        )}
        <div className="drawer-actions">
          {canShop && !unknownCurrency && cart.items.length > 0 && <Link to="/checkout" className="btn-primary" data-testid="mini-cart-checkout">{t('miniCart.checkout')}</Link>}
          {canShop && <Link to="/cart" className="btn-secondary" data-testid="mini-cart-view-cart">{t('miniCart.viewCart')}</Link>}
          <button type="button" className="btn-link" data-testid="mini-cart-continue" onClick={onClose}>{t('miniCart.continue')}</button>
        </div>
      </div>
    </div>
  );
}
