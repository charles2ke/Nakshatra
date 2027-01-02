import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import {
  changeSubscription, createSubscription, errorMessage, formatAddress, getAddresses, getProduct, getSubscriptionOptions, getSubscriptions, savePaymentMethod,
} from '../api/client';
import type { Address, CardDetails, Product, Subscription, SubscriptionInterval } from '../api/client';
import CardFields from '../components/CardFields';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';

const INTERVALS: SubscriptionInterval[] = ['Weekly', 'Monthly', 'Yearly'];
/** Charges run in the background, so a list with one under way is read again until it settles. */
const REFRESH_MS = 5000;

export default function SubscriptionsPage() {
  const { currentUser } = usePersona();
  return <SubscriptionsContents key={currentUser ? `${currentUser.id}:${currentUser.persona}` : ''} />;
}

function SubscriptionsContents() {
  const { currentUser } = usePersona();
  const { t, formatDay, formatNumber } = useLocale();
  const [searchParams, setSearchParams] = useSearchParams();
  const productId = searchParams.get('product');
  const userId = currentUser?.id;
  // Remembers whose subscriptions they are, so switching persona never shows someone else's.
  const [loaded, setLoaded] = useState<{ userId: string; subscriptions: Subscription[] } | null>(null);
  const [error, setError] = useState('');
  const [busyId, setBusyId] = useState('');
  const active = useRef(false);

  useLayoutEffect(() => {
    active.current = true;
    return () => { active.current = false; };
  }, []);

  const load = useCallback(async (owner: string) => {
    const subscriptions = await getSubscriptions(owner);
    setLoaded({ userId: owner, subscriptions });
  }, []);

  useEffect(() => {
    if (!userId) return;
    let current = true;
    getSubscriptions(userId)
      .then(subscriptions => { if (current) setLoaded({ userId, subscriptions }); })
      .catch(e => { if (current) setError(errorMessage(e)); });
    return () => { current = false; };
  }, [userId]);

  useEffect(() => {
    if (!userId || loaded?.userId !== userId || !loaded.subscriptions.some(s => s.pendingOrderId)) return;
    let current = true;
    let timer: ReturnType<typeof setTimeout>;
    const refresh = async () => {
      try {
        const subscriptions = await getSubscriptions(userId);
        if (current) setLoaded({ userId, subscriptions });
      } catch {
        if (current) timer = setTimeout(refresh, REFRESH_MS);
      }
    };
    timer = setTimeout(refresh, REFRESH_MS);
    return () => { current = false; clearTimeout(timer); };
  }, [userId, loaded]);

  if (!currentUser) return <div>{t('cart.noUser')}</div>;

  async function handleChange(id: string, action: 'pause' | 'resume' | 'cancel') {
    if (!currentUser) return;
    setError('');
    setBusyId(id);
    try {
      await changeSubscription(id, action);
      await load(currentUser.id);
    } catch (e) { setError(errorMessage(e)); }
    setBusyId('');
  }

  const subscriptions = loaded?.userId === currentUser.id ? loaded.subscriptions : [];

  return (
    <div data-testid="subscriptions-page">
      <h1>{t('subscriptions.title')}</h1>
      {error && <div className="error" role="alert" data-testid="subscriptions-error">{error}</div>}
      {productId && (
        <SubscribeForm
          key={`${currentUser.id}:${productId}`}
          userId={currentUser.id}
          productId={productId}
          initialQuantity={Math.min(100, Math.max(1, Math.floor(Number(searchParams.get('qty'))) || 1))}
          onCreated={() => {
            if (!active.current) return;
            setSearchParams({}, { replace: true });
            load(currentUser.id).catch(e => setError(errorMessage(e)));
          }}
        />
      )}
      {subscriptions.length === 0 && !productId && <div className="empty-state" data-testid="subscriptions-empty">{t('subscriptions.empty')}</div>}
      {subscriptions.map(s => (
        <div key={s.id} className="invoice-card" data-testid={`subscription-${s.id}`}>
          <div>
            <strong>{t('checkout.lineItem', { name: s.productName, qty: formatNumber(s.quantity) })}</strong> · {t(`subscriptions.interval.${s.interval}`)}{' '}
            <span className="status-badge" data-testid={`subscription-status-${s.id}`}>{t(`subscriptions.status.${s.status}`)}</span>
          </div>
          {s.status === 'Active' && <div>{t('subscriptions.next', { date: formatDay(s.nextBillingAt) })}</div>}
          {s.pendingOrderId && <div>{t('subscriptions.pending')}</div>}
          {s.lastError && <div className="error" data-testid={`subscription-error-${s.id}`}>{s.lastError}</div>}
          {s.lastOrderId && <Link className="section-link" to={`/orders/${encodeURIComponent(s.lastOrderId)}`}>{t('subscriptions.lastOrder')}</Link>}
          {s.status !== 'Cancelled' && (
            <div className="row-actions">
              {s.status === 'Active'
                ? <button type="button" className="btn-secondary" data-testid={`subscription-pause-${s.id}`} disabled={busyId === s.id} onClick={() => handleChange(s.id, 'pause')}>{t('subscriptions.pause')}</button>
                : <button type="button" className="btn-secondary" data-testid={`subscription-resume-${s.id}`} disabled={busyId === s.id} onClick={() => handleChange(s.id, 'resume')}>{t('subscriptions.resume')}</button>}
              <button type="button" className="btn-link" data-testid={`subscription-cancel-${s.id}`} disabled={busyId === s.id} onClick={() => handleChange(s.id, 'cancel')}>{t('subscriptions.cancel')}</button>
            </div>
          )}
        </div>
      ))}
    </div>
  );
}

function SubscribeForm({ userId, productId, initialQuantity, onCreated }: { userId: string; productId: string; initialQuantity: number; onCreated: () => void }) {
  const { t, formatCurrency, formatNumber } = useLocale();
  const [product, setProduct] = useState<Product | null>(null);
  const [discountPercent, setDiscountPercent] = useState(0);
  const [addresses, setAddresses] = useState<Address[] | null>(null);
  const [addressId, setAddressId] = useState('');
  const [quantity, setQuantity] = useState(String(initialQuantity));
  const [interval, setInterval] = useState<SubscriptionInterval>('Monthly');
  const [card, setCard] = useState<CardDetails>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    let current = true;
    getProduct(productId).then(p => { if (current) setProduct(p); }).catch(e => { if (current) setError(errorMessage(e)); });
    getSubscriptionOptions().then(o => { if (current) setDiscountPercent(o.discountPercent); }).catch(() => {});
    getAddresses(userId).then(a => { if (current) setAddresses(a); }).catch(e => { if (current) setError(errorMessage(e)); });
    return () => { current = false; };
  }, [productId, userId]);

  const address = addresses?.find(a => a.id === addressId) ?? addresses?.find(a => a.isDefault) ?? addresses?.[0];

  async function handleSubmit(e: FormEvent) {
    e.preventDefault();
    if (!address) return;
    setError('');
    setBusy(true);
    try {
      // The subscription only ever gets a token; the card number goes to the payment service alone.
      const { token } = await savePaymentMethod(card);
      await createSubscription({
        userId, productId, quantity: Number(quantity), interval, shippingAddress: formatAddress(address), paymentMethodToken: token,
        country: address.country, region: address.state,
      });
      onCreated();
    } catch (err) {
      setError(errorMessage(err));
      setBusy(false);
    }
  }

  return (
    <form className="address-form" onSubmit={handleSubmit} data-testid="subscribe-form">
      <h2>{t('subscriptions.subscribeTitle', { name: product?.name ?? '' })}</h2>
      {error && <div className="error" role="alert" data-testid="subscribe-error">{error}</div>}
      {product && (
        <p data-testid="subscribe-price">
          {t('subscriptions.price', { price: formatCurrency(product.price * (1 - discountPercent / 100), product.currency), percent: formatNumber(discountPercent) })}
        </p>
      )}
      <div className="address-fields">
        <label>{t('product.quantity')}
          <input data-testid="subscribe-qty" type="number" required min={1} max={100} value={quantity} onChange={e => setQuantity(e.target.value)} />
        </label>
        <label>{t('subscriptions.interval')}
          <select data-testid="subscribe-interval" value={interval} onChange={e => setInterval(e.target.value as SubscriptionInterval)}>
            {INTERVALS.map(i => <option key={i} value={i}>{t(`subscriptions.interval.${i}`)}</option>)}
          </select>
        </label>
        {address && (
          <label>{t('checkout.shippingTitle')}
            <select data-testid="subscribe-address" value={address.id} onChange={e => setAddressId(e.target.value)}>
              {addresses!.map(a => <option key={a.id} value={a.id}>{formatAddress(a)}</option>)}
            </select>
          </label>
        )}
      </div>
      {addresses?.length === 0 && (
        <p className="notice" data-testid="subscribe-no-address">{t('subscriptions.needAddress')} <Link to="/addresses">{t('checkout.manageAddresses')}</Link></p>
      )}
      <CardFields card={card} onChange={setCard} />
      <p className="choice-note">{t('subscriptions.terms')}</p>
      <button type="submit" className="btn-primary" data-testid="subscribe-submit" disabled={busy || !product || !address}>{busy ? t('checkout.paying') : t('subscriptions.subscribe')}</button>
    </form>
  );
}
