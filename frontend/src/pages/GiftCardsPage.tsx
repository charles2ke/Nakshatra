import { useCallback, useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { buyGiftCard, errorMessage, getGiftCardBalance, getGiftCards, GIFT_CARD_LIMITS } from '../api/client';
import type { CardDetails, GiftCard, GiftCardBalance, PaymentMethod } from '../api/client';
import CardFields from '../components/CardFields';
import GiftCardLedger from '../components/GiftCardLedger';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';

type PendingPurchase = { userId: string; amount: number; currency: string; method: PaymentMethod; purchaseKey: string };
const purchaseStorageKey = (userId: string) => `nakshatra.gift-purchase.${userId}`;
const purchaseRecordKey = (purchase: PendingPurchase) => `${purchaseStorageKey(purchase.userId)}.${purchase.purchaseKey}`;
function readPendings(userId?: string): PendingPurchase[] {
  if (!userId) return [];
  const purchases: PendingPurchase[] = [];
  try {
    const legacy = purchaseStorageKey(userId);
    const keys = [legacy, ...Object.keys(localStorage).filter(key => key.startsWith(`${legacy}.`))];
    for (const key of keys) {
      try {
        const pending = JSON.parse(localStorage.getItem(key) ?? 'null') as PendingPurchase | null;
        if (pending?.userId === userId && /^[0-9a-f]{64}$/.test(pending.purchaseKey)
          && (key === legacy || key === purchaseRecordKey(pending))
          && !purchases.some(p => p.purchaseKey === pending.purchaseKey)) purchases.push(pending);
      } catch { /* Ignore malformed records without hiding other purchases. */ }
    }
  } catch { /* Storage may be unavailable. */ }
  return purchases;
}

function removePending(purchase: PendingPurchase) {
  localStorage.removeItem(purchaseRecordKey(purchase));
  const legacy = purchaseStorageKey(purchase.userId);
  const serialized = localStorage.getItem(legacy);
  let stored: PendingPurchase | null;
  try {
    stored = JSON.parse(serialized ?? 'null') as PendingPurchase | null;
  } catch { return; }
  if (stored?.userId === purchase.userId && stored.purchaseKey === purchase.purchaseKey) localStorage.removeItem(legacy);
}

export default function GiftCardsPage() {
  const { currentUser } = usePersona();
  return <GiftCardsContents key={currentUser ? `${currentUser.id}:${currentUser.persona}` : ''} />;
}

function GiftCardsContents() {
  const { currentUser } = usePersona();
  const { t, formatCurrency, formatDay } = useLocale();
  const userId = currentUser?.id;
  const [initialPending] = useState<PendingPurchase | null>(() => readPendings(userId)[0] ?? null);
  const [pending, setPending] = useState<PendingPurchase | null>(initialPending);
  const [recovery, setRecovery] = useState<PendingPurchase | null>(initialPending);
  const [, refreshPurchases] = useState(0);
  // Both remember whose they are, so switching persona never shows someone else's cards or code.
  const [owned, setOwned] = useState<{ userId: string; cards: GiftCard[] } | null>(null);
  const [bought, setBought] = useState<{ userId: string; code: string } | null>(null);
  const [amount, setAmount] = useState(() => String(pending?.amount ?? 25));
  const [currency, setCurrency] = useState(() => pending?.currency ?? 'USD');
  const [method, setMethod] = useState<PaymentMethod>(() => pending?.method ?? 'Card');
  const [card, setCard] = useState<CardDetails>({});
  const [busy, setBusy] = useState(!!initialPending);
  const [error, setError] = useState('');
  const [code, setCode] = useState('');
  const [balance, setBalance] = useState<GiftCardBalance | null>(null);
  const [balanceError, setBalanceError] = useState('');

  useEffect(() => {
    const onStorage = (event: StorageEvent) => {
      if (event.storageArea === localStorage && (!event.key || event.key.startsWith('nakshatra.gift-purchase.')))
        refreshPurchases(version => version + 1);
    };
    window.addEventListener('storage', onStorage);
    return () => window.removeEventListener('storage', onStorage);
  }, []);

  const load = useCallback(async (owner: string) => {
    const cards = await getGiftCards(owner);
    setOwned({ userId: owner, cards });
  }, []);

  useEffect(() => {
    if (!userId) return;
    let current = true;
    getGiftCards(userId)
      .then(cards => { if (current) setOwned({ userId, cards }); })
      .catch(e => { if (current) setError(errorMessage(e)); });
    return () => { current = false; };
  }, [userId]);

  useEffect(() => {
    if (!recovery) return;
    let active = true;
    buyGiftCard({ ...recovery, recoverOnly: true })
      .then(result => { if (active) setBought({ userId: recovery.userId, code: result.code }); })
      .catch(() => { /* An unresolved charge must be retried explicitly with its original instrument. */ })
      .finally(() => { if (active) setBusy(false); });
    return () => { active = false; };
  }, [recovery]);

  if (!currentUser) return <div>{t('cart.noUser')}</div>;

  function selectPurchase(next: PendingPurchase | null) {
    setPending(next);
    setRecovery(next);
    setBought(null);
    setCard({});
    if (next) {
      setAmount(String(next.amount));
      setCurrency(next.currency);
      setMethod(next.method);
    }
    setBusy(!!next);
  }

  function advancePurchase(purchase: PendingPurchase) {
    removePending(purchase);
    selectPurchase(readPendings(purchase.userId)[0] ?? null);
  }

  function reviewNextPurchase() {
    if (!pending) return;
    const purchases = readPendings(pending.userId);
    const index = purchases.findIndex(p => p.purchaseKey === pending.purchaseKey);
    const next = purchases[(index + 1) % purchases.length];
    if (next && next.purchaseKey !== pending.purchaseKey) {
      setError('');
      selectPurchase(next);
    }
  }

  async function handleBuy(e: FormEvent) {
    e.preventDefault();
    if (!currentUser) return;
    setError('');
    setBusy(true);
    let purchase = pending;
    try {
      purchase = pending ?? {
        userId: currentUser.id, amount: Number(amount), currency, method,
        purchaseKey: Array.from(crypto.getRandomValues(new Uint8Array(32)), b => b.toString(16).padStart(2, '0')).join(''),
      };
      // Saving the capability must succeed before any charge can be attempted.
      // Keep any legacy copy until acknowledgement; either copy survives an interrupted retry.
      localStorage.setItem(purchaseRecordKey(purchase), JSON.stringify(purchase));
      setPending(purchase);
      const result = await buyGiftCard({ ...purchase, ...(method === 'Card' ? card : {}) });
      setBought({ userId: currentUser.id, code: result.code });
      setCard({});
      load(currentUser.id).catch(() => {});
    } catch (err) {
      const message = errorMessage(err);
      if (message === 'The payment was declined. Start a new purchase.') {
        if (purchase) {
          advancePurchase(purchase);
          setError(message);
          return;
        }
      }
      setError(message);
    }
    setBusy(false);
  }

  async function handleCheck(e: FormEvent) {
    e.preventDefault();
    setBalanceError('');
    setBalance(null);
    try { setBalance(await getGiftCardBalance(code.trim())); } catch (err) { setBalanceError(errorMessage(err)); }
  }

  const cards = owned?.userId === currentUser.id ? owned.cards : [];
  const limits = GIFT_CARD_LIMITS[currency];
  const hasOtherPurchase = pending && readPendings(userId).some(p => p.purchaseKey !== pending.purchaseKey);

  return (
    <div data-testid="gift-cards-page">
      <h1>{t('giftCards.title')}</h1>
      <form className="address-form" onSubmit={handleBuy} data-testid="gift-card-form">
        <h2>{t('giftCards.buyTitle')}</h2>
        {error && <div className="error" role="alert" data-testid="gift-card-error">{error}</div>}
        <div className="address-fields">
          <label>{t('giftCards.amount')}
            <input data-testid="gift-card-amount" type="number" required min={limits.min} max={limits.max} step={currency === 'JPY' ? 1 : 0.01} value={amount} disabled={!!pending} onChange={e => setAmount(e.target.value)} />
          </label>
          <label>{t('giftCards.currency')}
            <select data-testid="gift-card-currency" value={currency} disabled={!!pending} onChange={e => { setCurrency(e.target.value); setAmount(String(GIFT_CARD_LIMITS[e.target.value].min)); }}>
              {Object.keys(GIFT_CARD_LIMITS).map(c => <option key={c}>{c}</option>)}
            </select>
          </label>
          <label>{t('checkout.paymentTitle')}
            <select data-testid="gift-card-method" value={method} disabled={!!pending} onChange={e => setMethod(e.target.value as PaymentMethod)}>
              <option value="Card">{t('checkout.method.card')}</option>
              <option value="UPI">{t('checkout.method.upi')}</option>
              <option value="NetBanking">{t('checkout.method.netbanking')}</option>
            </select>
          </label>
        </div>
        <p className="choice-note">{t('giftCards.limits', { min: formatCurrency(limits.min, currency), max: formatCurrency(limits.max, currency) })}</p>
        {method === 'Card' && <CardFields card={card} onChange={setCard} />}
        {pending && !bought && <p className="choice-note">{t('giftCards.retryPurchase')}</p>}
        <button type="submit" className="btn-primary" data-testid="gift-card-buy" disabled={busy || !!bought}>{busy ? t('checkout.paying') : pending ? t('giftCards.retry') : t('giftCards.buy')}</button>
        {hasOtherPurchase && <button type="button" className="btn-secondary" disabled={busy} onClick={reviewNextPurchase}>{t('giftCards.reviewNextPurchase')}</button>}
      </form>
      {bought?.userId === currentUser.id && (
        <div className="notice" role="status" data-testid="gift-card-bought">
          {t('giftCards.codeReady')} <strong className="gift-card-code" data-testid="gift-card-new-code">{bought.code}</strong>
          <button type="button" className="btn-secondary" onClick={() => {
            if (pending) advancePurchase(pending);
          }}>{t('giftCards.savedCode')}</button>
        </div>
      )}

      <form className="address-form" onSubmit={handleCheck}>
        <h2>{t('giftCards.balanceTitle')}</h2>
        <div className="coupon-form">
          <input data-testid="gift-card-balance-code" aria-label={t('giftCards.code')} placeholder={t('giftCards.code')} value={code} onChange={e => setCode(e.target.value)} />
          <button type="submit" className="btn-secondary" data-testid="gift-card-check" disabled={!code.trim()}>{t('giftCards.check')}</button>
        </div>
        {balanceError && <div className="error" role="alert" data-testid="gift-card-balance-error">{balanceError}</div>}
        {balance && (
          <div role="status">
            <p>{t('giftCards.balance')}: <strong data-testid="gift-card-balance">{formatCurrency(balance.balance, balance.currency)}</strong></p>
            <GiftCardLedger card={balance} testId="gift-card-ledger" />
          </div>
        )}
      </form>

      <h2>{t('giftCards.mine')}</h2>
      {cards.length === 0 && <div className="empty-state" data-testid="gift-cards-empty">{t('giftCards.empty')}</div>}
      {cards.map(c => (
        <div key={c.id} className="invoice-card" data-testid={`gift-card-${c.id}`}>
          <div><strong>{t('giftCards.endingIn', { last4: c.last4 })}</strong> · {formatDay(c.createdAt)}</div>
          <div>{t('giftCards.balance')}: <strong>{formatCurrency(c.balance, c.currency)}</strong></div>
          <details>
            <summary>{t('giftCards.history')}</summary>
            <GiftCardLedger card={c} testId={`gift-card-ledger-${c.id}`} />
          </details>
        </div>
      ))}
    </div>
  );
}
