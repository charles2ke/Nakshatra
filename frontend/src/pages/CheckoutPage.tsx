import { useState, useEffect, useRef } from 'react';
import type { FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import {
  getCart, getAddresses, getCurrencies, getGiftCardBalance, getOrder, quoteOrder, createOrder, createPayment, startCheckout, formatAddress, errorMessage,
  cartCurrencyOf, lineCurrency,
} from '../api/client';
import type { Address, CardDetails, Cart, CheckoutQuote, CheckoutRequest, DeliverySpeed, GiftCardBalance, Order, OrderItem, PaymentMethod } from '../api/client';
import CardFields from '../components/CardFields';
import TaxLines from '../components/TaxLines';
import { usePersona } from '../context/PersonaContext';
import { useBadges } from '../context/BadgeContext';
import { useLocale } from '../i18n/LocaleContext';

const SPEEDS: DeliverySpeed[] = ['Standard', 'Expedited', 'OneDay'];
const MAX_BUY_NOW_QUANTITY = 10;
const MAX_GIFT_MESSAGE = 250;
const NEW_ADDRESS = 'new';

export default function CheckoutPage() {
  const { currentUser } = usePersona();
  const [searchParams] = useSearchParams();
  const key = JSON.stringify([currentUser?.id, currentUser?.persona, searchParams.get('order'), searchParams.get('buyNow'), searchParams.get('qty')]);
  return <CheckoutContents key={key} />;
}

function CheckoutContents() {
  const { currentUser } = usePersona();
  const { t, formatCurrency, formatDay, formatNumber } = useLocale();
  const { refreshBadges } = useBadges();
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  // "Buy Now" checks out a single product straight from its page and leaves the cart alone.
  const buyNowId = searchParams.get('buyNow');
  const buyNowQuantity = Math.min(MAX_BUY_NOW_QUANTITY, Math.max(1, Math.floor(Number(searchParams.get('qty'))) || 1));

  // A recovery reminder for an unpaid order links straight to its payment step.
  const resumeOrderId = searchParams.get('order');

  const [cart, setCart] = useState<Cart | null>(null);
  // Remembers whose address book it is, so switching persona never offers someone else's addresses.
  const [addressBook, setAddressBook] = useState<{ userId: string; addresses: Address[] } | null>(null);
  const [selectedAddressId, setSelectedAddressId] = useState<string | null>(null);
  const [address, setAddress] = useState('');
  const [newCountry, setNewCountry] = useState('');
  const [newRegion, setNewRegion] = useState('');
  const [currencies, setCurrencies] = useState<string[]>([]);
  const [chosenCurrency, setChosenCurrency] = useState<string | null>(null);
  const [deliverySpeed, setDeliverySpeed] = useState<DeliverySpeed>('Standard');
  const [couponInput, setCouponInput] = useState('');
  const [couponCode, setCouponCode] = useState('');
  const [giftWrap, setGiftWrap] = useState(false);
  const [giftMessage, setGiftMessage] = useState('');
  // A quote remembers which request it prices, so a slow reply never overwrites a newer one.
  const [quoteState, setQuoteState] = useState<{ key: string; quote: CheckoutQuote | null; error: string } | null>(null);

  const [method, setMethod] = useState<PaymentMethod>('Card');
  const [card, setCard] = useState<CardDetails>({});
  const [upiId, setUpiId] = useState('');
  const [giftCardInput, setGiftCardInput] = useState('');
  const [giftCard, setGiftCard] = useState<{ code: string; card: GiftCardBalance } | null>(null);
  const [giftCardError, setGiftCardError] = useState('');
  const [lookingUpGiftCard, setLookingUpGiftCard] = useState(false);
  // Guard synchronously, including submissions before disabled controls have rendered.
  const paymentAction = useRef<'lookup' | 'payment' | null>(null);
  const [error, setError] = useState('');
  // Once placed, the order (not the cart) is what gets paid.
  const [order, setOrder] = useState<Order | null>(null);
  const [loading, setLoading] = useState(false);

  const userId = currentUser?.id;
  useEffect(() => {
    if (userId && !buyNowId && !resumeOrderId) getCart(userId).then(setCart).catch(() => {});
  }, [userId, buyNowId, resumeOrderId]);

  useEffect(() => {
    if (!userId || !resumeOrderId) return;
    let current = true;
    getOrder(resumeOrderId)
      .then(found => {
        if (!current) return;
        if (found.userId === userId && found.status === 'AwaitingPayment') setOrder(found);
        else navigate(`/orders/${encodeURIComponent(resumeOrderId)}`, { replace: true });
      })
      .catch(e => { if (current) setError(errorMessage(e)); });
    return () => { current = false; };
  }, [userId, resumeOrderId, navigate]);

  // Lets the cart service remind the shopper if this checkout is left unfinished; checking out works without it.
  const checkoutStarted = !!buyNowId || (cart?.items.length ?? 0) > 0;
  useEffect(() => {
    if (!userId || !checkoutStarted) return;
    startCheckout(userId, buyNowId ? { buyNowProductId: buyNowId, quantity: buyNowQuantity } : {}).catch(() => {});
  }, [userId, checkoutStarted, buyNowId, buyNowQuantity]);

  useEffect(() => {
    let current = true;
    getCurrencies()
      .then(({ rates }) => { if (current) setCurrencies(Object.keys(rates ?? {})); })
      .catch(() => {});
    return () => { current = false; };
  }, []);

  useEffect(() => {
    if (!userId) return;
    let current = true;
    getAddresses(userId)
      .then(addresses => { if (current) setAddressBook({ userId, addresses }); })
      .catch(() => { if (current) setAddressBook({ userId, addresses: [] }); });
    return () => { current = false; };
  }, [userId]);

  const items = buyNowId
    ? [{ productId: buyNowId, quantity: buyNowQuantity }]
    : (cart?.items ?? []).map(i => ({ productId: i.productId, quantity: i.quantity }));
  const addresses = addressBook && addressBook.userId === userId ? addressBook.addresses : [];
  const selectedAddress = addresses.find(a => a.id === selectedAddressId)
    ?? (selectedAddressId === NEW_ADDRESS ? undefined : addresses.find(a => a.isDefault) ?? addresses[0]);
  const country = (selectedAddress ? selectedAddress.country : newCountry).trim();
  const region = (selectedAddress ? selectedAddress.state : newRegion).trim();
  const shippingAddress = selectedAddress
    ? formatAddress(selectedAddress)
    : address.trim() && [address.trim(), region, country].filter(Boolean).join(', ');

  // A cart mixing currencies has to be converted, so it starts in the first item's; otherwise prices are only converted on request.
  const cartItems = cart?.items ?? [];
  const mixedCurrencies = !buyNowId && cartItems.every(lineCurrency) && cartItems.length > 0 && !cartCurrencyOf(cartItems);
  const payCurrency = chosenCurrency ?? (mixedCurrencies ? lineCurrency(cartItems[0]) : null);
  const quoteRequest: CheckoutRequest | null = items.length
    ? {
      items, couponCode: couponCode || undefined, deliverySpeed, giftWrap, buyNow: buyNowId ? true : undefined,
      currency: payCurrency ?? undefined, country: country || undefined, region: region || undefined,
    }
    : null;
  const quoteKey = quoteRequest ? JSON.stringify(quoteRequest) : '';

  useEffect(() => {
    if (!quoteKey) return;
    let current = true;
    quoteOrder(JSON.parse(quoteKey) as CheckoutRequest)
      .then(quote => { if (current) setQuoteState({ key: quoteKey, quote, error: '' }); })
      .catch(e => { if (current) setQuoteState({ key: quoteKey, quote: null, error: errorMessage(e) }); });
    return () => { current = false; };
  }, [quoteKey]);

  const quoteCurrent = quoteState?.key === quoteKey;
  // While a new quote loads, keep showing the last one (dimmed) rather than an empty summary.
  const quote = quoteState?.quote ?? null;
  const currency = quote?.currency ?? 'USD';

  function applyCoupon(e: FormEvent) {
    e.preventDefault();
    setCouponCode(couponInput.trim().toUpperCase());
  }

  function removeCoupon() {
    setCouponCode('');
    setCouponInput('');
  }

  async function handlePlaceOrder() {
    if (!currentUser || !quoteRequest) return;
    setError('');
    setLoading(true);
    // A code the current quote already rejected would only fail the order, so leave it off.
    const couponRejected = quoteCurrent && !!quote?.couponError;
    try {
      const placed = await createOrder({
        ...quoteRequest,
        couponCode: couponRejected ? undefined : quoteRequest.couponCode,
        giftMessage: giftMessage.trim() || undefined,
        userId: currentUser.id,
        shippingAddress,
      });
      setOrder(placed);
      // Placing the order removes its items from the cart on the server.
      refreshBadges();
    } catch (e) { setError(errorMessage(e)); }
    setLoading(false);
  }

  async function applyGiftCard(e: FormEvent) {
    e.preventDefault();
    const code = giftCardInput.trim();
    if (!order || !code || paymentAction.current) return;
    paymentAction.current = 'lookup';
    setLookingUpGiftCard(true);
    setGiftCardError('');
    setGiftCard(null);
    try {
      const found = await getGiftCardBalance(code);
      if (found.currency !== order.currency) setGiftCardError(t('checkout.giftCard.otherCurrency', { currency: found.currency }));
      else if (found.balance <= 0) setGiftCardError(t('checkout.giftCard.used'));
      else setGiftCard({ code, card: found });
    } catch (err) { setGiftCardError(errorMessage(err)); }
    finally {
      paymentAction.current = null;
      setLookingUpGiftCard(false);
    }
  }

  const giftCardAmount = order && giftCard ? Math.min(giftCard.card.balance, order.total) : 0;
  const amountDue = order ? Number((order.total - giftCardAmount).toFixed(2)) : 0;
  const coveredByGiftCard = !!giftCard && amountDue === 0;

  async function handlePay() {
    if (!currentUser || !order || paymentAction.current) return;
    paymentAction.current = 'payment';
    setError('');
    setLoading(true);
    try {
      await createPayment({
        orderId: order.id,
        userId: currentUser.id,
        amount: order.total,
        currency: order.currency,
        method: coveredByGiftCard ? 'GiftCard' : method,
        ...(method === 'Card' && !coveredByGiftCard ? card : {}),
        ...(giftCard ? { giftCardCode: giftCard.code, giftCardAmount } : {}),
      });
      navigate(`/orders/${order.id}`);
    } catch (e) { setError(errorMessage(e)); }
    finally {
      paymentAction.current = null;
      setLoading(false);
    }
  }

  if (!currentUser) return <div>{t('checkout.noUser')}</div>;
  if (!order && resumeOrderId) return (
    error ? <div className="error" role="alert" data-testid="checkout-error">{error}</div> : <div>{t('orderDetail.loading')}</div>
  );
  if (!order && !buyNowId && (!cart || cart.items.length === 0)) return (
    <div data-testid="checkout-empty">{t('checkout.cartEmpty')} <Link to="/cart" data-testid="checkout-go-to-cart">{t('checkout.goToCart')}</Link></div>
  );

  const discounted = quote ? quote.subtotal - quote.discount : 0;
  const summaryLines: Pick<OrderItem, 'productId' | 'name' | 'price' | 'quantity' | 'originalPrice' | 'originalCurrency'>[] = quote?.items ?? cart?.items ?? [];

  return (
    <div data-testid="checkout-page">
      <h1>{t('checkout.title')}</h1>
      {error && <div className="error" role="alert" data-testid="checkout-error">{error}</div>}

      {!order && (
        <div className="checkout-layout" data-testid="checkout-address-step">
          <div className="checkout-steps">
            {buyNowId && <div className="buy-now-notice" data-testid="buy-now-notice">{t('checkout.buyNowNotice')}</div>}

            <section className="checkout-step" aria-labelledby="checkout-shipping-title">
              <h2 id="checkout-shipping-title">{t('checkout.shippingTitle')}</h2>
              {addresses.length > 0 && (
                <fieldset className="choice-list" data-testid="checkout-address-options">
                  <legend className="sr-only">{t('checkout.chooseAddress')}</legend>
                  {addresses.map(a => (
                    <label key={a.id} className="choice">
                      <input
                        type="radio"
                        name="checkout-address"
                        data-testid={`checkout-address-${a.id}`}
                        checked={selectedAddress?.id === a.id}
                        onChange={() => setSelectedAddressId(a.id)}
                      />
                      <span>
                        <strong>{a.fullName}</strong> {formatAddress({ ...a, fullName: '' })}
                        {a.isDefault && <span className="default-badge">{t('addresses.default')}</span>}
                      </span>
                    </label>
                  ))}
                  <label className="choice">
                    <input
                      type="radio"
                      name="checkout-address"
                      data-testid="address-option-new"
                      checked={!selectedAddress}
                      onChange={() => setSelectedAddressId(NEW_ADDRESS)}
                    />
                    <span>{t('checkout.newAddress')}</span>
                  </label>
                </fieldset>
              )}
              {!selectedAddress && (
                <textarea
                  data-testid="checkout-address"
                  aria-label={t('checkout.addressPlaceholder')}
                  value={address}
                  onChange={e => setAddress(e.target.value)}
                  placeholder={t('checkout.addressPlaceholder')}
                  rows={3}
                />
              )}
              {!selectedAddress && (
                <>
                  <div className="address-fields">
                    <label>{t('checkout.country')}
                      <input data-testid="checkout-country" value={newCountry} onChange={e => setNewCountry(e.target.value)} />
                    </label>
                    <label>{t('checkout.region')}
                      <input data-testid="checkout-region" value={newRegion} onChange={e => setNewRegion(e.target.value)} />
                    </label>
                  </div>
                  <p className="choice-note">{t('checkout.taxHint')}</p>
                </>
              )}
              <Link to="/addresses" className="section-link" data-testid="checkout-manage-addresses">{t('checkout.manageAddresses')}</Link>
            </section>

            <section className="checkout-step" aria-labelledby="checkout-delivery-title">
              <h2 id="checkout-delivery-title">{t('checkout.deliveryTitle')}</h2>
              <fieldset className="choice-list" data-testid="delivery-options">
                <legend className="sr-only">{t('checkout.deliveryTitle')}</legend>
                {SPEEDS.map(speed => {
                  const option = quote?.deliveryOptions.find(o => o.speed === speed);
                  return (
                    <label key={speed} className="choice">
                      <input
                        type="radio"
                        name="delivery-speed"
                        data-testid={`delivery-${speed}`}
                        checked={deliverySpeed === speed}
                        onChange={() => setDeliverySpeed(speed)}
                      />
                      <span>
                        <strong>{t(`checkout.delivery.${speed}`)}</strong>
                        {option && <> · {option.fee === 0 ? t('checkout.free') : formatCurrency(option.fee, currency)}</>}
                        {option && <span className="choice-note" data-testid={`delivery-eta-${speed}`}>{t('checkout.arrives', { date: formatDay(option.estimatedDelivery) })}</span>}
                      </span>
                    </label>
                  );
                })}
              </fieldset>
            </section>

            <section className="checkout-step" aria-labelledby="checkout-gift-title">
              <h2 id="checkout-gift-title">{t('checkout.giftTitle')}</h2>
              <label className="checkbox-label">
                <input type="checkbox" data-testid="gift-wrap" checked={giftWrap} onChange={e => setGiftWrap(e.target.checked)} />
                {t('checkout.giftWrap')}
              </label>
              <label className="field-label" htmlFor="gift-message">{t('checkout.giftMessage')}</label>
              <textarea
                id="gift-message"
                data-testid="gift-message"
                rows={2}
                maxLength={MAX_GIFT_MESSAGE}
                value={giftMessage}
                onChange={e => setGiftMessage(e.target.value)}
                aria-describedby="gift-message-count"
              />
              <div id="gift-message-count" className="choice-note">
                {t('checkout.giftMessageCount', { count: formatNumber(giftMessage.length), max: formatNumber(MAX_GIFT_MESSAGE) })}
              </div>
            </section>

            <section className="checkout-step" aria-labelledby="checkout-coupon-title">
              <h2 id="checkout-coupon-title">{t('checkout.couponTitle')}</h2>
              <form className="coupon-form" onSubmit={applyCoupon}>
                <input
                  data-testid="coupon-input"
                  aria-label={t('checkout.couponLabel')}
                  placeholder={t('checkout.couponLabel')}
                  value={couponInput}
                  onChange={e => setCouponInput(e.target.value)}
                />
                <button type="submit" className="btn-secondary" data-testid="coupon-apply" disabled={!couponInput.trim()}>{t('checkout.couponApply')}</button>
              </form>
              {quoteCurrent && quote?.couponError && <div className="error" role="alert" data-testid="coupon-error">{quote.couponError}</div>}
              {quoteCurrent && quote?.couponCode && (
                <div className="coupon-applied" data-testid="coupon-applied">
                  {t('checkout.couponApplied', { code: quote.couponCode })}
                  <button type="button" className="btn-link" data-testid="coupon-remove" onClick={removeCoupon}>{t('checkout.couponRemove')}</button>
                </div>
              )}
            </section>
          </div>

          <aside className={quoteCurrent ? 'checkout-summary-card' : 'checkout-summary-card stale'} data-testid="checkout-quote" aria-busy={!quoteCurrent}>
            <h2>{t('checkout.summaryTitle')}</h2>
            {currencies.length > 0 && (quote || payCurrency) && (
              <label className="field-label">{t('checkout.payIn')}
                <select data-testid="checkout-currency" value={payCurrency ?? currency} onChange={e => setChosenCurrency(e.target.value)}>
                  {[...new Set([payCurrency ?? currency, ...currencies])].sort().map(c => <option key={c}>{c}</option>)}
                </select>
              </label>
            )}
            <ul className="summary-items">
              {summaryLines.map(i => (
                <li key={i.productId} data-testid={`checkout-line-${i.productId}`}>
                  <span>
                    {t('checkout.lineItem', { name: i.name, qty: formatNumber(i.quantity) })}
                    {i.originalPrice != null && i.originalCurrency && (
                      <span className="choice-note">{t('checkout.convertedFrom', { price: formatCurrency(i.originalPrice, i.originalCurrency) })}</span>
                    )}
                  </span>
                  {quote && <span>{formatCurrency(i.price * i.quantity, currency)}</span>}
                </li>
              ))}
            </ul>
            {quoteState?.error && quoteCurrent && <div className="error" role="alert" data-testid="quote-error">{quoteState.error}</div>}
            {quote && (
              <dl className="summary-lines">
                <dt>{t('checkout.subtotal')}</dt><dd data-testid="checkout-subtotal">{formatCurrency(quote.subtotal, currency)}</dd>
                {quote.discount > 0 && <><dt>{t('checkout.discount')}</dt><dd data-testid="quote-discount">−{formatCurrency(quote.discount, currency)}</dd></>}
                <dt>{t('checkout.shipping')}</dt><dd data-testid="quote-shipping">{quote.shippingFee === 0 ? t('checkout.free') : formatCurrency(quote.shippingFee, currency)}</dd>
                {quote.giftWrapFee > 0 && <><dt>{t('checkout.giftWrapLine')}</dt><dd data-testid="quote-gift-wrap">{formatCurrency(quote.giftWrapFee, currency)}</dd></>}
                <dt>{t('checkout.tax')}</dt><dd data-testid="quote-tax">{formatCurrency(quote.tax, currency)}</dd>
                <TaxLines taxLines={quote.taxLines} currency={currency} testId="quote-tax-line" />
                <dt className="summary-total">{t('checkout.total')}</dt><dd className="summary-total" data-testid="quote-total">{formatCurrency(quote.total, currency)}</dd>
              </dl>
            )}
            {quote && quote.deliverySpeed === 'Standard' && (
              <div className="free-shipping-hint" data-testid="free-shipping-hint">
                {quote.shippingFee === 0
                  ? t('checkout.freeShippingQualified')
                  : t('checkout.freeShippingAddMore', { amount: formatCurrency(Math.max(0, quote.freeShippingThreshold - discounted), currency) })}
              </div>
            )}
            {quote && <div className="choice-note" data-testid="checkout-eta">{t('checkout.arrives', { date: formatDay(quote.estimatedDelivery) })}</div>}
            <button data-testid="place-order-btn" className="btn-buy-now" onClick={handlePlaceOrder} disabled={!shippingAddress || loading || !quoteRequest}>
              {loading ? t('checkout.placing') : t('checkout.placeOrder')}
            </button>
          </aside>
        </div>
      )}

      {order && (
        <div data-testid="checkout-payment-step">
          <h2>{t('checkout.paymentTitle')}</h2>
          <div className="checkout-summary" data-testid="checkout-summary">
            <div>{t('checkout.subtotal')}: {formatCurrency(order.subtotal, order.currency)}</div>
            {(order.discount ?? 0) > 0 && (
              <div data-testid="checkout-order-discount">
                {t('checkout.discount')}{order.couponCode ? ` (${order.couponCode})` : ''}: −{formatCurrency(order.discount ?? 0, order.currency)}
              </div>
            )}
            {order.shippingFee !== undefined && (
              <div data-testid="checkout-order-shipping">
                {t('checkout.shipping')}: {order.shippingFee === 0 ? t('checkout.free') : formatCurrency(order.shippingFee, order.currency)}
              </div>
            )}
            {(order.giftWrapFee ?? 0) > 0 && (
              <div data-testid="checkout-order-gift-wrap">{t('checkout.giftWrapLine')}: {formatCurrency(order.giftWrapFee ?? 0, order.currency)}</div>
            )}
            <div>{t('checkout.tax')}: {formatCurrency(order.tax, order.currency)}</div>
            <dl className="summary-lines tax-breakdown"><TaxLines taxLines={order.taxLines} currency={order.currency} testId="checkout-order-tax-line" /></dl>
            <div>{t('checkout.total')}: <strong data-testid="checkout-order-total">{formatCurrency(order.total, order.currency)}</strong></div>
            {order.estimatedDelivery && <div data-testid="checkout-order-eta">{t('checkout.arrives', { date: formatDay(order.estimatedDelivery) })}</div>}
          </div>
          <section className="checkout-step" aria-labelledby="checkout-gift-card-title">
            <h3 id="checkout-gift-card-title">{t('checkout.giftCard.title')}</h3>
            <form className="coupon-form" onSubmit={applyGiftCard}>
              <input
                data-testid="gift-card-input"
                aria-label={t('giftCards.code')}
                placeholder={t('giftCards.code')}
                value={giftCardInput}
                disabled={lookingUpGiftCard || loading}
                onChange={e => { if (!paymentAction.current) setGiftCardInput(e.target.value); }}
              />
              <button type="submit" className="btn-secondary" data-testid="gift-card-apply" disabled={!giftCardInput.trim() || lookingUpGiftCard || loading}>{t('checkout.couponApply')}</button>
            </form>
            {giftCardError && <div className="error" role="alert" data-testid="gift-card-error">{giftCardError}</div>}
            {giftCard && (
              <div role="status" data-testid="gift-card-applied">
                <div className="coupon-applied">
                  {t('checkout.giftCard.applied', { amount: formatCurrency(giftCardAmount, order.currency), last4: giftCard.card.last4 })}
                  <button type="button" className="btn-link" data-testid="gift-card-remove" disabled={lookingUpGiftCard || loading} onClick={() => { if (!paymentAction.current) { setGiftCard(null); setGiftCardInput(''); } }}>{t('checkout.couponRemove')}</button>
                </div>
                <div>{t('checkout.giftCard.due')}: <strong data-testid="gift-card-due">{formatCurrency(amountDue, order.currency)}</strong></div>
              </div>
            )}
          </section>
          {!coveredByGiftCard && (
            <select data-testid="payment-method" aria-label={t('checkout.paymentTitle')} value={method} onChange={e => setMethod(e.target.value as PaymentMethod)}>
              <option value="Card">{t('checkout.method.card')}</option>
              <option value="UPI">{t('checkout.method.upi')}</option>
              <option value="NetBanking">{t('checkout.method.netbanking')}</option>
            </select>
          )}
          {method === 'Card' && !coveredByGiftCard && <CardFields card={card} onChange={setCard} />}
          {method === 'UPI' && !coveredByGiftCard && (
            <input data-testid="upi-id" placeholder={t('checkout.upi.id')} value={upiId} onChange={e => setUpiId(e.target.value)} />
          )}
          <button data-testid="pay-btn" onClick={handlePay} disabled={lookingUpGiftCard || loading}>
            {loading ? t('checkout.paying') : t('checkout.payNow')}
          </button>
        </div>
      )}
    </div>
  );
}
