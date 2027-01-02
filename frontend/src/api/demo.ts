/**
 * An in-browser stand-in for the API gateway, used when the portal is built with `VITE_DEMO_MODE=true`
 * (the GitHub Pages build does this when no gateway is configured). It answers the same routes as the
 * services, seeded with the backend's demo data (`SeedData`, `Coupons.Seed`, `InventorySeed`) plus a few
 * orders, and keeps every change in `localStorage` so the portal can be explored without a backend.
 */
import type {
  Address, AnalyticsReport, AppNotification, CartItem, Coupon, CurrencySales, DeliverySpeed, GiftCard, GiftCardBalance,
  GiftCardEntryKind, InventoryForecast, InventoryItem, Invoice, Order, OrderItem, OrderStatus, Payment, Product, ProductQuestion,
  ProductSales, Review, Shipment, StatusHistory, Subscription, SubscriptionInterval, SupplyChainEvent, SupplyChainStage,
  SupplyChainTrace, User, Vendor, WishListEntry,
} from './client';
import { GIFT_CARD_LIMITS, RETURN_WINDOW_DAYS } from './client';
import { RATES, decimalsOf, moneyFor, roundTo, taxesFor, unconverted } from './demoPricing';
import type { Money } from './demoPricing';

const STORAGE_KEY = 'nakshatra_demo_state_v1';
const DAY = 86_400_000;
/** The services wait an hour; a visitor to the demo would never see the reminder. */
const CHECKOUT_REMINDER_DELAY = 2 * 60_000;
const SUBSCRIPTION_DISCOUNT_PERCENT = 5;
/** As in the payment service, a card ending in these digits can be saved but not charged. */
const DECLINED_ON_FILE_LAST4 = '0341';

// Matches OrderPricing in the order service.
const GIFT_WRAP_PRICE = 3.99;
const FREE_SHIPPING_THRESHOLD = 35;
const SHIPPING_FEES: Record<DeliverySpeed, number> = { Standard: 4.99, Expedited: 9.99, OneDay: 14.99 };
const DELIVERY_DAYS: Record<DeliverySpeed, number> = { Standard: 5, Expedited: 2, OneDay: 1 };

interface SalesPoint { date: string; units: number }
interface StoredInventory extends Omit<InventoryItem, 'available'> { salesHistory: SalesPoint[] }
interface StoredReview extends Omit<Review, 'votedHelpful' | 'helpfulCount'> { voters: string[] }
interface StoredOrder extends Order { history: StatusHistory[] }
interface StoredWishEntry { productId: string; name: string; priceWhenAdded: number; currencyWhenAdded?: string; addedAt: string }
interface StoredCart { items: CartItem[]; savedForLater: CartItem[] }
/** The payment service only keeps a hash of the code; the demo has nobody to hide it from. */
interface StoredGiftCard extends GiftCard { codeHash?: string; code?: string; purchaseHash?: string; purchaseMethod?: string }
interface StoredSubscription extends Subscription { cycle: number; anchorAt: string; cardLast4: string; currency?: string; country?: string; region?: string }
/** A checkout that can be resumed, keyed by the shopper until an order takes it over; settled ones are removed. */
interface CheckoutSession {
  id: string; userId: string; orderId: string; buyNow: boolean; items: { productId: string; name: string; quantity: number }[];
  notified: boolean; updatedAt: string;
}

interface DemoState {
  users: User[];
  vendors: Vendor[];
  products: Product[];
  reviews: StoredReview[];
  questions: ProductQuestion[];
  stockAlerts: { productId: string; userId: string; createdAt: string }[];
  carts: Record<string, StoredCart>;
  wishLists: Record<string, StoredWishEntry[]>;
  addresses: Address[];
  coupons: Coupon[];
  orders: StoredOrder[];
  payments: Payment[];
  invoices: Invoice[];
  shipments: Shipment[];
  inventory: StoredInventory[];
  traces: SupplyChainTrace[];
  notifications: AppNotification[];
  giftCards: StoredGiftCard[];
  subscriptions: StoredSubscription[];
  checkouts: CheckoutSession[];
}

class HttpError extends Error {
  readonly status: number;
  constructor(status: number, message?: string) {
    super(message ?? `HTTP ${status}: ${status === 404 ? 'Not Found' : 'Error'}`);
    this.status = status;
  }
}

const round2 = (n: number) => roundTo(n, 2);
const iso = (ms: number) => new Date(ms).toISOString();
const startOfDayUtc = (ms: number) => { const d = new Date(ms); return Date.UTC(d.getUTCFullYear(), d.getUTCMonth(), d.getUTCDate()); };
const sameText = (a: string, b: string) => a.localeCompare(b, undefined, { sensitivity: 'accent' }) === 0;
const contains = (text: string, term: string) => text.toLowerCase().includes(term.toLowerCase());
const newId = () => (typeof crypto !== 'undefined' && 'randomUUID' in crypto
  ? crypto.randomUUID()
  : `${Date.now().toString(16)}-${Math.random().toString(16).slice(2, 10)}`);

// ---------------------------------------------------------------------------------------------------------
// Seed data
// ---------------------------------------------------------------------------------------------------------

const CUSTOMER = 'user-customer';

function seedProducts(now: number): Product[] {
  const base = [
    { id: 'prod-headphones', name: 'Nova Wireless Headphones', description: 'Over-ear noise cancelling headphones with 40h battery.', category: 'Electronics', price: 199.99, listPrice: 249.99, stock: 42, vendorId: 'vendor-aurora', imageUrl: '', tags: ['audio', 'wireless', 'travel'], averageRating: 4.5, reviewCount: 2 },
    { id: 'prod-earbuds', name: 'Nova Earbuds Pro', description: 'Compact earbuds with adaptive transparency mode.', category: 'Electronics', price: 129.5, stock: 65, vendorId: 'vendor-aurora', imageUrl: '', tags: ['audio', 'wireless'], averageRating: 4, reviewCount: 1 },
    { id: 'prod-case', name: 'Headphone Travel Case', description: 'Hard shell case that fits over-ear headphones.', category: 'Accessories', price: 24, stock: 120, vendorId: 'vendor-aurora', imageUrl: '', tags: ['travel', 'accessory'], averageRating: 0, reviewCount: 0 },
    { id: 'prod-lamp', name: 'Helio Desk Lamp', description: 'Warm/cool adjustable LED desk lamp with USB-C.', category: 'Home', price: 59, listPrice: 79, stock: 30, vendorId: 'vendor-helio', imageUrl: '', tags: ['lighting', 'desk'], averageRating: 5, reviewCount: 1 },
    { id: 'prod-chair', name: 'Helio Ergonomic Chair', description: 'Mesh back office chair with lumbar support.', category: 'Home', price: 349, stock: 12, vendorId: 'vendor-helio', imageUrl: '', tags: ['office', 'furniture'], averageRating: 0, reviewCount: 0 },
    { id: 'prod-mug', name: 'Helio Thermal Mug', description: 'Keeps drinks hot for 8 hours.', category: 'Home', price: 18.75, listPrice: 24.99, stock: 200, vendorId: 'vendor-helio', imageUrl: '', tags: ['kitchen'], averageRating: 0, reviewCount: 0 },
  ];
  return base.map((p, i) => ({ currency: 'USD', ...p, createdAt: iso(now - (60 - i * 5) * DAY) }));
}

/** Deterministic pseudo-random numbers, so the sales history looks the same on every visit (like InventorySeed). */
function stableRandom(seed: string) {
  let h = 17;
  for (const c of seed) h = (Math.imul(h, 31) + c.charCodeAt(0)) | 0;
  let state = h & 0x7fffffff || 1;
  return () => { state = (Math.imul(state, 48271) % 0x7fffffff + 0x7fffffff) % 0x7fffffff; return state / 0x7fffffff; };
}

function seedInventory(products: Product[], now: number): StoredInventory[] {
  const today = startOfDayUtc(now);
  return products.map(p => {
    const random = stableRandom(p.id);
    const baseDemand = Math.max(2, Math.floor(p.stock / 20));
    const salesHistory: SalesPoint[] = [];
    for (let offset = 120; offset >= 1; offset--) {
      const date = today - offset * DAY;
      const trend = (120 - offset) * 0.02;
      const weekday = new Date(date).getUTCDay();
      const weekend = weekday === 0 || weekday === 6 ? 1.4 : 1;
      const units = Math.max(0, Math.round((baseDemand + trend) * weekend + random() - 0.5));
      salesHistory.push({ date: iso(date).slice(0, 10), units });
    }
    return { id: p.id, productId: p.id, vendorId: p.vendorId, warehouse: 'main', onHand: p.stock, reserved: 0, onOrder: 0, leadTimeDays: 7, updatedAt: iso(now), salesHistory };
  });
}

function seedState(): DemoState {
  const now = Date.now();
  const products = seedProducts(now);
  const state: DemoState = {
    users: [
      { id: CUSTOMER, name: 'Asha Customer', email: 'asha@nakshatra.dev', persona: 'Customer', createdAt: iso(now - 90 * DAY) },
      { id: 'user-vendor', name: 'Vikram Vendor', email: 'vikram@nakshatra.dev', persona: 'Vendor', createdAt: iso(now - 90 * DAY) },
      { id: 'user-admin', name: 'Anita Admin', email: 'anita@nakshatra.dev', persona: 'Admin', createdAt: iso(now - 90 * DAY) },
      { id: 'user-fulfillment', name: 'Farhan Fulfillment', email: 'farhan@nakshatra.dev', persona: 'FulfillmentAgent', createdAt: iso(now - 90 * DAY) },
    ],
    vendors: [
      { id: 'vendor-aurora', name: 'Aurora Electronics', email: 'sales@aurora.dev', phone: '+1-202-555-0134', address: '12 Nebula Way, Seattle', rating: 4.6, active: true },
      { id: 'vendor-helio', name: 'Helio Home', email: 'hello@heliohome.dev', phone: '+1-202-555-0177', address: '88 Solar Street, Austin', rating: 4.2, active: true },
    ],
    products,
    reviews: [
      { id: 'review-headphones-1', productId: 'prod-headphones', userId: 'reviewer-meera', title: 'Silence on every flight', body: 'The noise cancelling is excellent and the battery lasted a full week of commuting.', rating: 5, mediaIds: [], createdAt: iso(now - 20 * DAY), verifiedPurchase: true, voters: ['reviewer-arjun', 'reviewer-kiran'] },
      { id: 'review-headphones-2', productId: 'prod-headphones', userId: 'reviewer-arjun', title: 'Comfortable, a little heavy', body: 'Great sound. They get warm after a few hours.', rating: 4, mediaIds: [], createdAt: iso(now - 15 * DAY), verifiedPurchase: false, voters: [] },
      { id: 'review-earbuds-1', productId: 'prod-earbuds', userId: 'reviewer-meera', title: 'Good transparency mode', body: 'Easy to hear announcements without taking them out.', rating: 4, mediaIds: [], createdAt: iso(now - 12 * DAY), verifiedPurchase: true, voters: [] },
      { id: 'review-lamp-1', productId: 'prod-lamp', userId: 'reviewer-arjun', title: 'Perfect for late nights', body: 'The warm setting is easy on the eyes.', rating: 5, mediaIds: [], createdAt: iso(now - 8 * DAY), verifiedPurchase: true, voters: ['reviewer-meera'] },
    ],
    questions: [
      {
        id: 'question-headphones-1', productId: 'prod-headphones', userId: 'reviewer-kiran', userName: 'Kiran', text: 'Can I use them with a wired cable on flights?', createdAt: iso(now - 10 * DAY),
        answers: [{ id: 'answer-headphones-1', userId: 'user-vendor', userName: 'Vikram Vendor', text: 'Yes, a 3.5 mm cable and an airline adapter are in the box.', isSeller: true, createdAt: iso(now - 9 * DAY) }],
      },
    ],
    stockAlerts: [],
    carts: { [CUSTOMER]: { items: [{ productId: 'prod-mug', name: 'Helio Thermal Mug', price: 18.75, quantity: 1, currency: 'USD' }], savedForLater: [] } },
    wishLists: { [CUSTOMER]: [{ productId: 'prod-chair', name: 'Helio Ergonomic Chair', priceWhenAdded: 379, currencyWhenAdded: 'USD', addedAt: iso(now - 14 * DAY) }] },
    addresses: [
      { id: 'address-home', userId: CUSTOMER, fullName: 'Asha Customer', line1: '221 Orion Avenue', line2: 'Apt 4B', city: 'Seattle', state: 'WA', postalCode: '98101', country: 'USA', phone: '+1-206-555-0101', isDefault: true, createdAt: iso(now - 60 * DAY) },
      { id: 'address-work', userId: CUSTOMER, fullName: 'Asha Customer', line1: '500 Pike Street', line2: 'Floor 9', city: 'Seattle', state: 'WA', postalCode: '98104', country: 'USA', phone: '', isDefault: false, createdAt: iso(now - 30 * DAY) },
    ],
    coupons: [
      { id: 'WELCOME10', description: '10% off your order', kind: 'Percent', value: 10, minSubtotal: 0, expiresAt: null, active: true },
      { id: 'SAVE5', description: '5 off orders of 25 or more', kind: 'Fixed', value: 5, minSubtotal: 25, expiresAt: null, active: true },
    ],
    orders: [], payments: [], invoices: [], shipments: [], traces: [], notifications: [], giftCards: [], subscriptions: [], checkouts: [],
    inventory: seedInventory(products, now),
  };

  // A delivered, a shipped and a paid order, so orders, billing, fulfillment and tracking have something to show.
  const address = '221 Orion Avenue, Apt 4B, Seattle, WA 98101, USA';
  const placements: { lines: [string, number][]; daysAgo: number; advance: number }[] = [
    { lines: [['prod-headphones', 1], ['prod-case', 1]], daysAgo: 9, advance: 3 },
    { lines: [['prod-lamp', 1], ['prod-mug', 2]], daysAgo: 3, advance: 2 },
    { lines: [['prod-earbuds', 1]], daysAgo: 1, advance: 0 },
  ];
  placements.forEach(({ lines, daysAgo, advance }, index) => {
    const placedAt = now - daysAgo * DAY;
    const order = placeOrder(state, {
      userId: CUSTOMER, shippingAddress: address, items: lines.map(([productId, quantity]) => ({ productId, quantity })), buyNow: true,
    }, placedAt, `de30000${index + 1}-0000-4000-8000-00000000000${index + 1}`);
    order.buyNow = false;
    pay(state, order, 'Card', '4242424242424242', placedAt + 5 * 60_000);
    for (let step = 1; step <= advance; step++) advanceShipment(state, order.id, placedAt + step * DAY);
  });
  state.notifications.push(
    note({ audience: 'Admin', title: 'Welcome to the Nakshatra demo', body: 'Every page runs on sample data kept in this browser.', topic: 'demo', severity: 'Info', at: now - 2 * 60_000 }),
  );
  return state;
}

// ---------------------------------------------------------------------------------------------------------
// State persistence
// ---------------------------------------------------------------------------------------------------------

let cached: DemoState | null = null;

function load(): DemoState {
  if (cached) return cached;
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    // Data saved before gift cards, subscriptions and checkout reminders existed has none of them.
    if (raw) cached = { giftCards: [], subscriptions: [], checkouts: [], ...JSON.parse(raw) } as DemoState;
  } catch { /* corrupt or unavailable storage: start over */ }
  cached ??= seedState();
  save();
  return cached;
}

function save() {
  try { if (cached) localStorage.setItem(STORAGE_KEY, JSON.stringify(cached)); } catch { /* storage full or disabled */ }
}

/** Forgets every change made in the demo, so the next request starts from the seed data again. */
export function resetDemoData() {
  cached = null;
  try { localStorage.removeItem(STORAGE_KEY); } catch { /* ignore */ }
}

// ---------------------------------------------------------------------------------------------------------
// Domain helpers shared by the routes and the seed
// ---------------------------------------------------------------------------------------------------------

const findProduct = (s: DemoState, id: string) => s.products.find(p => p.id === id);
const requireProduct = (s: DemoState, id: string) => findProduct(s, id) ?? fail(404, `Product '${id}' was not found.`);
const findOrder = (s: DemoState, id: string) => s.orders.find(o => o.id === id) ?? fail(404);

function fail(status: number, message?: string): never { throw new HttpError(status, message); }

function note(n: { userId?: string; audience?: string; title: string; body: string; reference?: string; topic: string; severity?: AppNotification['severity']; at?: number }): AppNotification {
  return {
    id: newId(), userId: n.userId ?? '', audience: n.audience ?? '', title: n.title, body: n.body, reference: n.reference ?? '',
    topic: n.topic, channel: 'InApp', severity: n.severity ?? 'Info', read: false, createdAt: iso(n.at ?? Date.now()),
  };
}

function trace(s: DemoState, order: Order, stage: SupplyChainStage, description: string, at: number, location = '', actor = 'portal') {
  let t = s.traces.find(x => x.reference === order.id);
  if (!t) {
    t = { id: order.id, reference: order.id, referenceType: 'order', userId: order.userId, currentStage: stage, events: [], estimatedDelivery: order.estimatedDelivery ?? null, updatedAt: iso(at) };
    s.traces.push(t);
  }
  const event: SupplyChainEvent = { stage, description, location, actor, timestamp: iso(at) };
  t.events.push(event);
  t.currentStage = stage;
  t.updatedAt = iso(at);
}

function setStatus(order: StoredOrder, status: OrderStatus, note_: string, at = Date.now()) {
  order.status = status;
  order.history.push({ status, timestamp: iso(at), note: note_ });
}

function notifyIfRestocked(s: DemoState, product: Product, previousStock: number) {
  if (previousStock > 0 || product.stock <= 0) return;
  s.stockAlerts.filter(a => a.productId === product.id).forEach(a => {
    s.notifications.push(note({
      userId: a.userId, title: 'Back in stock', body: `${product.name} is back in stock.`,
      reference: product.id, topic: 'products.back-in-stock',
    }));
  });
  s.stockAlerts = s.stockAlerts.filter(a => a.productId !== product.id);
}

function syncStock(s: DemoState, productId: string, delta: number) {
  const product = findProduct(s, productId);
  if (product) {
    const previousStock = product.stock;
    product.stock = Math.max(0, product.stock + delta);
    notifyIfRestocked(s, product, previousStock);
  }
  const item = s.inventory.find(i => i.productId === productId);
  if (item) { item.onHand = Math.max(0, item.onHand + delta); item.updatedAt = iso(Date.now()); }
}

interface CheckoutBody {
  items?: { productId: string; quantity: number }[]; couponCode?: string; deliverySpeed?: DeliverySpeed; giftWrap?: boolean;
  giftMessage?: string; buyNow?: boolean; userId?: string; shippingAddress?: string; currency?: string; country?: string; region?: string;
}

function priceLines(s: DemoState, lines: CheckoutBody['items'], requestedCurrency?: string): { items: OrderItem[]; money: Money } {
  if (!lines?.length) fail(400, 'An order needs at least one item.');
  if (lines.some(l => !(l.quantity > 0))) fail(400, 'Quantity must be greater than zero.');
  const items = lines.map(l => {
    const product = requireProduct(s, l.productId);
    return { productId: product.id, name: product.name, price: product.price, quantity: l.quantity, currency: product.currency, vendorId: product.vendorId };
  });
  const currencies = [...new Set(items.map(i => i.currency.toUpperCase()))];
  const target = requestedCurrency?.trim().toUpperCase();
  if (!target && currencies.length > 1) {
    fail(400, `Items priced in different currencies (${currencies.sort().join(', ')}) cannot be ordered together without choosing a currency to pay in.`);
  }
  if (!target || (currencies.length === 1 && currencies[0] === target)) return { items, money: unconverted(items[0].currency) };
  const unknown = [target, ...currencies].find(c => !(c in RATES));
  if (unknown) fail(400, `Prices cannot be converted: there is no exchange rate for '${unknown}'.`);
  const money = moneyFor(target);
  return {
    money,
    items: items.map(i => {
      const from = i.currency.toUpperCase();
      if (from === target) return i;
      const rate = RATES[target] / RATES[from];
      return { ...i, price: roundTo(i.price * rate, money.decimals), currency: target, originalPrice: i.price, originalCurrency: from, exchangeRate: roundTo(rate, 6) };
    }),
  };
}

function evaluateCoupon(s: DemoState, rawCode: string | undefined, subtotal: number, money: Money, now: number) {
  const code = (rawCode ?? '').trim().toUpperCase();
  if (!code) return { code: '', discount: 0, error: null as string | null };
  const coupon = s.coupons.find(c => c.id === code);
  if (!coupon || !coupon.active) return { code, discount: 0, error: `'${code}' is not a valid coupon code.` };
  if (coupon.expiresAt && Date.parse(coupon.expiresAt) < now) return { code, discount: 0, error: `Coupon '${code}' has expired.` };
  const minimum = money.fromBase(coupon.minSubtotal);
  if (subtotal < minimum) return { code, discount: 0, error: `Coupon '${code}' needs a subtotal of at least ${minimum.toFixed(2)} ${money.currency}.` };
  const discount = coupon.kind === 'Percent' ? roundTo(subtotal * coupon.value / 100, money.decimals) : Math.min(money.fromBase(coupon.value), subtotal);
  return { code, discount, error: null };
}

const shippingFee = (speed: DeliverySpeed, discounted: number, money: Money) =>
  speed === 'Standard' && discounted >= money.fromBase(FREE_SHIPPING_THRESHOLD) ? 0 : money.fromBase(SHIPPING_FEES[speed]);
const estimatedDelivery = (speed: DeliverySpeed, now: number) => iso(startOfDayUtc(now) + DELIVERY_DAYS[speed] * DAY);

function price(subtotal: number, discount: number, body: CheckoutBody, money: Money, now: number) {
  const speed = body.deliverySpeed ?? 'Standard';
  const discounted = round2(subtotal - discount);
  const shipping = shippingFee(speed, discounted, money);
  const giftWrapFee = body.giftWrap ? money.fromBase(GIFT_WRAP_PRICE) : 0;
  const taxes = taxesFor(body.country, body.region, discounted, shipping + giftWrapFee, money.decimals);
  const tax = round2(taxes.taxLines.reduce((sum, line) => sum + line.amount, 0));
  return { shippingFee: shipping, giftWrapFee, tax, ...taxes, total: round2(discounted + shipping + giftWrapFee + tax), estimatedDelivery: estimatedDelivery(speed, now) };
}

function quote(s: DemoState, body: CheckoutBody) {
  const now = Date.now();
  const { items, money } = priceLines(s, body.items, body.currency);
  const subtotal = round2(items.reduce((sum, i) => sum + i.price * i.quantity, 0));
  const coupon = evaluateCoupon(s, body.couponCode, subtotal, money, now);
  return {
    items, subtotal, discount: coupon.discount,
    couponCode: coupon.error ? '' : coupon.code, couponError: coupon.error,
    ...price(subtotal, coupon.discount, body, money, now), currency: money.currency,
    deliverySpeed: body.deliverySpeed ?? 'Standard',
    deliveryOptions: (['Standard', 'Expedited', 'OneDay'] as DeliverySpeed[]).map(d => ({
      speed: d, fee: shippingFee(d, subtotal - coupon.discount, money), estimatedDelivery: estimatedDelivery(d, now),
    })),
    freeShippingThreshold: money.fromBase(FREE_SHIPPING_THRESHOLD),
  };
}

function placeOrder(s: DemoState, body: CheckoutBody, now = Date.now(), id = newId(), subscription?: StoredSubscription): StoredOrder {
  if (!body.userId) fail(400, 'A user id is required.');
  const { items, money } = priceLines(s, body.items, body.currency);
  const { currency } = money;
  for (const item of items) {
    const product = requireProduct(s, item.productId);
    if (product.stock < item.quantity) {
      fail(409, product.stock > 0 ? `Only ${product.stock} of '${item.name}' left in stock.` : `'${item.name}' is out of stock.`);
    }
  }
  const subtotal = round2(items.reduce((sum, i) => sum + i.price * i.quantity, 0));
  let discount = 0;
  let couponCode = '';
  if (subscription) {
    discount = roundTo(subtotal * subscription.discountPercent / 100, money.decimals);
  } else if (body.couponCode?.trim()) {
    const coupon = evaluateCoupon(s, body.couponCode, subtotal, money, now);
    if (coupon.error) fail(400, coupon.error);
    discount = coupon.discount;
    couponCode = coupon.code;
  }
  const order: StoredOrder = {
    id, userId: body.userId, items, subtotal, discount, couponCode, ...price(subtotal, discount, body, money, now),
    currency, status: 'Created', shippingAddress: body.shippingAddress ?? '', createdAt: iso(now), deliverySpeed: body.deliverySpeed ?? 'Standard',
    giftWrap: !!body.giftWrap, giftMessage: body.giftMessage?.trim() ?? '', buyNow: !!body.buyNow, history: [],
    subscriptionId: subscription?.id ?? '',
  };
  setStatus(order, 'Created', 'Order created.', now);
  setStatus(order, 'AwaitingPayment', 'Awaiting payment authorization.', now);
  items.forEach(i => syncStock(s, i.productId, -i.quantity));
  s.orders.push(order);
  s.shipments.push({ orderId: id, status: 'Pending', carrier: '', trackingNumber: '', updatedAt: iso(now) });
  trace(s, order, 'OrderPlaced', 'Order placed', now, '', 'order-service');
  if (!subscription) checkoutBecameOrder(s, order, now);
  if (!order.buyNow) {
    const cart = s.carts[order.userId];
    if (cart) cart.items = cart.items.filter(line => !items.some(i => i.productId === line.productId));
  }
  s.notifications.push(note({ audience: 'FulfillmentAgent', title: 'New order to fulfil', body: `Order ${id.slice(0, 8)} is waiting for payment.`, reference: id, topic: 'order.created', at: now }));
  return order;
}

/** Checks a payment method and returns how it is shown afterwards. */
function instrument(method: Payment['method'], cardNumber: string | undefined) {
  if (method !== 'Card') return method;
  const digits = (cardNumber ?? '').replace(/\D/g, '');
  if (digits.length < 12 || digits.length > 19) fail(400, 'Enter a card number of 12 to 19 digits.');
  return `**** ${digits.slice(-4)}`;
}

function postToGiftCard(card: StoredGiftCard, kind: GiftCardEntryKind, amount: number, payment?: Payment, now = Date.now()) {
  card.balance = round2(card.balance + amount);
  card.entries.push({ kind, amount, balanceAfter: card.balance, orderId: payment?.orderId ?? '', paymentId: payment?.id ?? '', at: iso(now) });
}

/** Part of the total can come off a gift card; `method` pays what is left of it. */
function pay(s: DemoState, order: StoredOrder, method: Payment['method'], cardNumber: string | undefined, now = Date.now(),
  gift?: { card: StoredGiftCard; amount: number }): Payment {
  const rest = round2(order.total - (gift?.amount ?? 0));
  const capture = (amount: number, by: Payment['method'], maskedInstrument: string): Payment => {
    const captured: Payment = { id: newId(), orderId: order.id, amount, currency: order.currency, status: 'Captured', method: by, maskedInstrument, createdAt: iso(now) };
    s.payments.push(captured);
    return captured;
  };
  // Checked before anything is taken off the gift card.
  const shown = rest > 0 ? instrument(method, cardNumber) : '';
  let payment: Payment | undefined;
  if (gift) {
    payment = capture(gift.amount, 'GiftCard', `Gift card ****${gift.card.last4}`);
    postToGiftCard(gift.card, 'Redeemed', -gift.amount, payment, now);
  }
  if (rest > 0 || !payment) payment = capture(rest, method, shown);
  setStatus(order, 'Paid', 'Payment captured.', now);
  closeCheckout(s, order.id);
  trace(s, order, 'PaymentSettled', 'Payment captured', now, '', 'payment-service');
  const lines = order.items.map(i => ({
    description: `${i.name} × ${i.quantity}${i.originalPrice != null ? ` (${i.originalPrice.toFixed(2)} ${i.originalCurrency} each at ${i.exchangeRate})` : ''}`,
    amount: round2(i.price * i.quantity),
  }));
  if (order.discount) lines.push({ description: order.subscriptionId ? 'Subscription discount' : `Discount ${order.couponCode ?? ''}`.trim(), amount: -order.discount });
  if (order.shippingFee) lines.push({ description: `Shipping (${order.deliverySpeed})`, amount: order.shippingFee });
  if (order.giftWrapFee) lines.push({ description: 'Gift wrap', amount: order.giftWrapFee });
  // Orders kept from before taxes were itemised only have the sum.
  (order.taxLines ?? [{ name: 'Tax', jurisdiction: '', rate: 0, amount: order.tax }]).forEach(line => lines.push({
    description: line.jurisdiction ? `${line.name} ${roundTo(line.rate * 100, 3)}% (${line.jurisdiction})` : line.name, amount: line.amount,
  }));
  s.invoices.push({
    id: `inv-${order.id.slice(0, 8)}`, orderId: order.id, userId: order.userId, lines, subtotal: order.subtotal, tax: order.tax,
    total: order.total, currency: order.currency, issuedAt: iso(now), paid: true, taxLines: order.taxLines, taxCountry: order.taxCountry, taxRegion: order.taxRegion,
  });
  s.notifications.push(
    note({ userId: order.userId, title: 'Payment received', body: `We received ${order.total.toFixed(2)} ${order.currency} for your order.`, reference: order.id, topic: 'payment.captured', at: now }),
    note({ userId: order.userId, title: 'Invoice issued', body: `Your invoice for order ${order.id.slice(0, 8)} is ready.`, reference: order.id, topic: 'billing.invoice', at: now }),
  );
  return payment;
}

const SHIPMENT_STEPS: Record<string, { next: Shipment['status']; order: OrderStatus; stage: SupplyChainStage; text: string; location: string }> = {
  Pending: { next: 'Packed', order: 'Packed', stage: 'Packed', text: 'Packed at the warehouse', location: 'Seattle DC' },
  Packed: { next: 'Shipped', order: 'Shipped', stage: 'InTransit', text: 'Handed to Nova Express and in transit', location: 'Tacoma hub' },
  Shipped: { next: 'Delivered', order: 'Delivered', stage: 'Delivered', text: 'Delivered', location: 'Seattle' },
};

function advanceShipment(s: DemoState, orderId: string, now = Date.now()): Shipment {
  const shipment = s.shipments.find(x => x.orderId === orderId) ?? fail(404);
  if (shipment.status === 'Delivered') fail(409, 'Shipment is already delivered.');
  if (shipment.status === 'Cancelled') fail(409, 'This order was cancelled and must not be shipped.');
  const order = s.orders.find(o => o.id === orderId) ?? fail(409, 'The order for this shipment was not found.');
  if (order.status === 'Cancelled') fail(409, 'This order was cancelled and must not be shipped.');
  if (order.status === 'Created' || order.status === 'AwaitingPayment') fail(409, 'This order has not been paid yet.');
  const step = SHIPMENT_STEPS[shipment.status];
  shipment.status = step.next;
  shipment.updatedAt = iso(now);
  if (step.next === 'Shipped') {
    shipment.carrier = 'Nova Express';
    shipment.trackingNumber = `NX${orderId.replace(/\W/g, '').slice(-8).toUpperCase()}`;
  }
  setStatus(order, step.order, step.text, now);
  trace(s, order, step.stage, step.text, now, step.location, step.stage === 'Packed' ? 'fulfillment' : 'carrier');
  if (step.next !== 'Packed') {
    s.notifications.push(note({
      userId: order.userId, title: step.next === 'Shipped' ? 'Order shipped' : 'Order delivered',
      body: step.next === 'Shipped' ? 'Your order is on the way.' : 'Your order was delivered. Enjoy!', reference: order.id, topic: 'order.status', at: now,
    }));
  }
  return shipment;
}

function refund(s: DemoState, orderId: string) {
  s.payments.filter(p => p.orderId === orderId && p.status === 'Captured').forEach(p => {
    p.status = 'Refunded';
    const card = p.method === 'GiftCard' && s.giftCards.find(c => c.entries.some(e => e.paymentId === p.id));
    if (card) postToGiftCard(card, 'Refunded', p.amount, p);
  });
  s.invoices.filter(i => i.orderId === orderId).forEach(i => { i.paid = false; });
}

function cancelOrder(s: DemoState, order: StoredOrder, reason: string, now = Date.now()) {
  setStatus(order, 'Cancelled', reason, now);
  order.items.forEach(i => syncStock(s, i.productId, i.quantity));
  const shipment = s.shipments.find(x => x.orderId === order.id);
  if (shipment) { shipment.status = 'Cancelled'; shipment.updatedAt = iso(now); }
  refund(s, order.id);
  closeCheckout(s, order.id);
  trace(s, order, 'Exception', 'Order cancelled.', now, 'nakshatra.com', 'order-service');
}

// ---------------------------------------------------------------------------------------------------------
// Abandoned checkouts and subscriptions: what the services do on a timer happens on the next request here
// ---------------------------------------------------------------------------------------------------------

const closeCheckout = (s: DemoState, id: string) => { s.checkouts = s.checkouts.filter(c => c.id !== id); };

const snapshot = (items: { productId: string; name: string; quantity: number }[]) => items
  .map(({ productId, name, quantity }) => ({ productId, name, quantity }))
  .sort((a, b) => a.productId.localeCompare(b.productId));

/** The attempt under way for these items, so that it is only reminded of once. */
function currentCheckout(s: DemoState, userId: string, items: CheckoutSession['items'], buyNow: boolean) {
  const lines = (session: CheckoutSession['items']) => session.map(i => `${i.productId}:${i.quantity}`).join();
  return s.checkouts.find(c => c.id === userId && c.buyNow === buyNow && lines(c.items) === lines(items));
}

function startCheckout(s: DemoState, userId: string, items: CheckoutSession['items'], buyNow: boolean, now = Date.now()) {
  const current = currentCheckout(s, userId, items, buyNow);
  if (current) { current.updatedAt = iso(now); return; }
  closeCheckout(s, userId);
  s.checkouts.push({ id: userId, userId, orderId: '', buyNow, items, notified: false, updatedAt: iso(now) });
}

/** What is left to recover is the payment, so the order takes over the attempt and whether it was reminded of. */
function checkoutBecameOrder(s: DemoState, order: StoredOrder, now: number) {
  const items = snapshot(order.items);
  const current = currentCheckout(s, order.userId, items, !!order.buyNow);
  if (current) closeCheckout(s, current.id);
  s.checkouts.push({ id: order.id, userId: order.userId, orderId: order.id, buyNow: !!order.buyNow, items, notified: current?.notified ?? false, updatedAt: iso(now) });
}

function remindAbandoned(s: DemoState, now: number) {
  let changed = false;
  for (const c of s.checkouts.filter(x => !x.notified && Date.parse(x.updatedAt) + CHECKOUT_REMINDER_DELAY <= now)) {
    changed = true;
    if (!c.orderId && !c.buyNow && !s.carts[c.userId]?.items.length) { closeCheckout(s, c.id); continue; }
    c.notified = true;
    const [first, second] = c.items;
    const summary = c.items.length > 2 ? `${first.name} and ${c.items.length - 1} other items` : second ? `${first.name} and ${second.name}` : first.name;
    s.notifications.push(note({
      userId: c.userId, title: 'Your checkout is waiting', body: `You left ${summary} in your checkout. Pick up where you left off.`,
      reference: c.orderId ? `/checkout?order=${c.orderId}` : c.buyNow ? `/checkout?buyNow=${first.productId}&qty=${first.quantity}` : '/checkout',
      topic: 'checkout.abandoned', at: now,
    }));
  }
  return changed;
}

/** First renewal after `now`, counted from the anchor. Missed ones are skipped, never billed in arrears. */
function nextBilling(anchorAt: string, interval: SubscriptionInterval, now: number) {
  const anchor = new Date(anchorAt);
  for (let n = 1; ; n++) {
    let at = anchor.getTime() + n * 7 * DAY;
    if (interval !== 'Weekly') {
      const months = anchor.getUTCMonth() + n * (interval === 'Yearly' ? 12 : 1);
      const lastDay = new Date(Date.UTC(anchor.getUTCFullYear(), months + 1, 0)).getUTCDate();
      at = Date.UTC(anchor.getUTCFullYear(), months, Math.min(anchor.getUTCDate(), lastDay)) + anchor.getTime() % DAY;
    }
    if (at > now) return iso(at);
  }
}

/** Orders one delivery and charges the saved card. Throws when it cannot be ordered; a declined charge pauses the subscription. */
function deliver(s: DemoState, subscription: StoredSubscription, now: number): StoredOrder {
  const order = placeOrder(s, {
    userId: subscription.userId, items: [{ productId: subscription.productId, quantity: subscription.quantity }], buyNow: true,
    shippingAddress: subscription.shippingAddress, currency: subscription.currency, country: subscription.country, region: subscription.region,
  }, now, `${subscription.id}-${subscription.cycle}`, subscription);
  subscription.productName = order.items[0].name;
  subscription.lastOrderId = order.id;
  subscription.lastError = '';
  if (subscription.cardLast4 !== DECLINED_ON_FILE_LAST4) {
    pay(s, order, 'Card', `00000000${subscription.cardLast4}`, now);
    return order;
  }
  subscription.lastError = 'The card was declined.';
  subscription.status = 'Paused';
  cancelOrder(s, order, `Subscription payment failed: ${subscription.lastError}`, now);
  s.notifications.push(note({
    userId: subscription.userId, title: 'Subscription paused', severity: 'Warning', topic: 'subscriptions.paused', reference: subscription.id, at: now,
    body: `Your subscription to ${subscription.productName} could not be charged, so it is paused. Resume it to try again.`,
  }));
  return order;
}

function renewSubscriptions(s: DemoState, now: number) {
  const due = s.subscriptions.filter(x => x.status === 'Active' && Date.parse(x.nextBillingAt) <= now);
  for (const subscription of due) {
    subscription.cycle++;
    subscription.nextBillingAt = nextBilling(subscription.anchorAt, subscription.interval, now);
    try { deliver(s, subscription, now); } catch (e) {
      subscription.lastError = e instanceof Error ? e.message : String(e);
      subscription.nextBillingAt = iso(now + DAY);
    }
  }
  return due.length > 0;
}

// ---------------------------------------------------------------------------------------------------------
// Analytics
// ---------------------------------------------------------------------------------------------------------

function analyticsReport(s: DemoState, vendorId: string | null, from: string | null, to: string | null): AnalyticsReport {
  const last = to ? Date.parse(to) : startOfDayUtc(Date.now());
  const first = from ? Date.parse(from) : last - 29 * DAY;
  if (!(first <= last) || last - first >= 366 * DAY) fail(400, 'Choose a period of 1 to 366 days.');
  const vendorOf = (i: { productId: string; vendorId?: string | null }) => i.vendorId ?? findProduct(s, i.productId)?.vendorId;
  const mine = (i: { productId: string; vendorId?: string | null }) => !vendorId || vendorOf(i) === vendorId;
  const orders = s.orders
    .filter(o => { const at = Date.parse(o.createdAt); return at >= first && at < last + DAY; })
    .map(o => {
      const reached = (...statuses: OrderStatus[]) => o.history.some(h => statuses.includes(h.status as OrderStatus));
      const lines = o.items.filter(mine);
      const paid = reached('Paid');
      return {
        order: o, lines, paid, amount: round2(lines.reduce((sum, l) => sum + l.price * l.quantity, 0)), delivered: reached('Delivered'),
        returned: reached('ReturnRequested', 'Returned'), refunded: paid && (o.status === 'Cancelled' || o.status === 'Returned'),
      };
    })
    .filter(o => o.lines.length);
  const paid = orders.filter(o => o.paid);
  const buyers = new Set(paid.map(o => o.order.userId)).size;
  // The demo does not record when something was added to a cart, so everyone with one counts as a shopper.
  const shoppers = new Set([
    ...orders.map(o => o.order.userId), ...Object.keys(s.carts).filter(userId => s.carts[userId].items.some(mine)),
  ]).size;
  const delivered = orders.filter(o => o.delivered).length;
  const returned = orders.filter(o => o.returned).length;
  const ratio = (part: number, whole: number) => (whole ? roundTo(part / whole, 4) : 0);
  const sum = (list: typeof paid) => round2(list.reduce((total, o) => total + o.amount, 0));
  const days = Array.from({ length: Math.round((last - first) / DAY) + 1 }, (_, i) => iso(first + i * DAY).slice(0, 10));
  const sales: CurrencySales[] = [...new Set(paid.map(o => o.order.currency))].map(currency => {
    const list = paid.filter(o => o.order.currency === currency);
    const gross = sum(list);
    const refunded = sum(list.filter(o => o.refunded));
    return {
      currency, orders: list.length, gross, refunded, net: round2(gross - refunded), averageOrderValue: round2(gross / list.length),
      daily: days.map(date => ({ date, amount: sum(list.filter(o => o.order.createdAt.startsWith(date))) })),
    };
  }).sort((a, b) => b.orders - a.orders || a.currency.localeCompare(b.currency));
  const products = new Map<string, ProductSales>();
  paid.filter(o => !o.refunded).forEach(({ order, lines }) => lines.forEach(l => {
    const key = `${l.productId} ${order.currency}`;
    const entry = products.get(key) ?? { productId: l.productId, name: l.name, currency: order.currency, units: 0, amount: 0 };
    products.set(key, { ...entry, name: l.name, units: entry.units + l.quantity, amount: round2(entry.amount + l.price * l.quantity) });
  }));
  return {
    from: days[0], to: days[days.length - 1], vendorId: vendorId || null, orders: orders.length, paidOrders: paid.length, shoppers, buyers,
    conversionRate: ratio(buyers, shoppers), deliveredOrders: delivered, returnedOrders: returned, returnRate: ratio(returned, delivered), sales,
    topProducts: [...products.values()].sort((a, b) => b.units - a.units || a.name.localeCompare(b.name)).slice(0, 10),
  };
}

// ---------------------------------------------------------------------------------------------------------
// Response shapes
// ---------------------------------------------------------------------------------------------------------

function cartView(s: DemoState, userId: string) {
  const cart = s.carts[userId] ?? { items: [], savedForLater: [] };
  const currencies = new Set(cart.items.map(i => i.currency?.trim().toUpperCase() || null));
  const currency = cart.items.length && currencies.size === 1 && !currencies.has(null) ? cart.items[0].currency : null;
  return { userId, items: cart.items, savedForLater: cart.savedForLater, subtotal: round2(cart.items.reduce((sum, i) => sum + i.price * i.quantity, 0)), currency };
}

function cartFor(s: DemoState, userId: string) {
  return (s.carts[userId] ??= { items: [], savedForLater: [] });
}

function wishListView(s: DemoState, userId: string) {
  const items: WishListEntry[] = (s.wishLists[userId] ?? []).map(e => {
    const product = findProduct(s, e.productId);
    return {
      ...e, price: product?.price ?? null, currency: product?.currency ?? null, stock: product?.stock ?? null,
      imageUrl: product?.imageUrl ?? '', priceDropped: !!product && !!e.currencyWhenAdded?.trim()
        && e.currencyWhenAdded.toUpperCase() === product.currency.toUpperCase() && product.price < e.priceWhenAdded,
    };
  });
  return { id: userId, userId, items };
}

const reviewView = ({ voters, ...r }: StoredReview, viewer: string | null): Review =>
  ({ ...r, helpfulCount: voters.length, votedHelpful: !!viewer && voters.includes(viewer) });

const inventoryView = ({ salesHistory: _history, ...i }: StoredInventory): InventoryItem => ({ ...i, available: i.onHand - i.reserved });

const orderView = ({ history: _history, ...o }: StoredOrder): Order => o;

/** Holt's linear smoothing with weekday factors, as DemandForecaster does in the inventory service. */
function forecast(item: StoredInventory, horizon = 30): InventoryForecast {
  horizon = Math.min(Math.max(horizon, 1), 365);
  const history = item.salesHistory;
  let level = history[0]?.units ?? 0;
  let trend = history.length > 1 ? history[1].units - history[0].units : 0;
  for (let i = 1; i < history.length; i++) {
    const previous = level;
    level = 0.4 * history[i].units + 0.6 * (level + trend);
    trend = 0.2 * (level - previous) + 0.8 * trend;
  }
  if (history.length < 2) trend = 0;
  level = Math.max(level, 0);
  const factors = Array<number>(7).fill(1);
  const mean = history.length ? history.reduce((sum, p) => sum + p.units, 0) / history.length : 0;
  if (history.length >= 14 && mean > 0) {
    for (let day = 0; day < 7; day++) {
      const units = history.filter(p => new Date(p.date).getUTCDay() === day).map(p => p.units);
      if (units.length) factors[day] = Math.min(Math.max(units.reduce((a, b) => a + b, 0) / units.length / mean, 0.5), 2);
    }
  }
  const today = startOfDayUtc(Date.now());
  const dailyForecast = Array.from({ length: horizon }, (_, i) => {
    const date = today + (i + 1) * DAY;
    return { date: iso(date).slice(0, 10), forecastUnits: Math.max(0, (level + trend * (i + 1)) * factors[new Date(date).getUTCDay()]) };
  });
  const average = dailyForecast.reduce((sum, p) => sum + p.forecastUnits, 0) / horizon;
  const stdDev = history.length < 2 ? 0 : Math.sqrt(history.reduce((sum, p) => sum + (p.units - mean) ** 2, 0) / (history.length - 1));
  const lead = Math.max(item.leadTimeDays, 1);
  const safetyStock = 1.65 * stdDev * Math.sqrt(lead);
  const reorderPoint = average * lead + safetyStock;
  const eoq = average > 0 ? Math.sqrt(2 * average * 365 * 40 / 6) : 0;
  const available = item.onHand - item.reserved;
  const reorderNow = available + item.onOrder < reorderPoint;
  const r = (n: number, digits: number) => Math.round(n * 10 ** digits) / 10 ** digits;
  return {
    productId: item.productId, horizonDays: horizon, averageDailyDemand: r(average, 3), demandStdDev: r(stdDev, 3), trendPerDay: r(trend, 4),
    forecastDemand: r(average * horizon, 2), safetyStock: r(safetyStock, 2), reorderPoint: r(reorderPoint, 2), economicOrderQuantity: r(eoq, 2),
    recommendedOrderQuantity: reorderNow ? Math.ceil(Math.max(eoq, reorderPoint - available - item.onOrder)) : 0,
    daysOfCoverRemaining: average <= 0.0001 ? 2_147_483_647 : Math.floor(available / average), reorderNow,
    dailyForecast: dailyForecast.map(p => ({ ...p, forecastUnits: r(p.forecastUnits, 2) })),
  };
}

// ---------------------------------------------------------------------------------------------------------
// Search (mirrors the search service)
// ---------------------------------------------------------------------------------------------------------

interface Filters { q?: string; category?: string; minPrice?: number; maxPrice?: number; minRating?: number; inStock: boolean; deals: boolean }

const isOnDeal = (p: Product) => p.listPrice != null && p.listPrice > p.price;

function score(p: Product, q?: string) {
  if (!q?.trim()) return 0;
  return q.split(' ').filter(Boolean).reduce((sum, term) => sum
    + (contains(p.name, term) ? 5 : 0) + (p.tags.some(t => contains(t, term)) ? 3 : 0)
    + (contains(p.category, term) ? 2 : 0) + (contains(p.description, term) ? 1 : 0), 0);
}

const matches = (p: Product, f: Filters) =>
  (!f.category || sameText(p.category, f.category))
  && (f.minPrice == null || p.price >= f.minPrice) && (f.maxPrice == null || p.price <= f.maxPrice)
  && (!f.q?.trim() || score(p, f.q) > 0)
  && (f.minRating == null || (p.averageRating ?? 0) >= f.minRating)
  && (!f.inStock || p.stock > 0) && (!f.deals || isOnDeal(p));

function search(s: DemoState, query: URLSearchParams) {
  const num = (key: string) => (query.get(key) ? Number(query.get(key)) : undefined);
  const sort = (query.get('sort') || 'relevance').toLowerCase();
  if (!['relevance', 'price-asc', 'price-desc', 'rating', 'newest'].includes(sort)) fail(400, `Unknown sort '${sort}'.`);
  const filters: Filters = {
    q: query.get('q') ?? undefined, category: query.get('category') || undefined, minPrice: num('minPrice'), maxPrice: num('maxPrice'),
    minRating: num('minRating'), inStock: query.get('inStock') === 'true', deals: query.get('deals') === 'true',
  };
  const page = Math.max(num('page') ?? 1, 1);
  const pageSize = Math.min(Math.max(num('pageSize') ?? 12, 1), 100);
  const byName = (a: Product, b: Product) => a.name.localeCompare(b.name);
  const sorters: Record<string, (a: Product, b: Product) => number> = {
    'price-asc': (a, b) => a.price - b.price || byName(a, b),
    'price-desc': (a, b) => b.price - a.price || byName(a, b),
    rating: (a, b) => (b.averageRating ?? 0) - (a.averageRating ?? 0) || (b.reviewCount ?? 0) - (a.reviewCount ?? 0) || byName(a, b),
    newest: (a, b) => (b.createdAt ?? '').localeCompare(a.createdAt ?? '') || byName(a, b),
    relevance: (a, b) => score(b, filters.q) - score(a, filters.q) || byName(a, b),
  };
  const found = s.products.filter(p => matches(p, filters)).sort(sorters[sort]);
  const matching = (others: Filters) => s.products.filter(p => matches(p, others));
  const categoryCounts = new Map<string, number>();
  matching({ ...filters, category: undefined }).forEach(p => p.category && categoryCounts.set(p.category, (categoryCounts.get(p.category) ?? 0) + 1));
  const rated = matching({ ...filters, minRating: undefined });
  return {
    items: found.slice((page - 1) * pageSize, page * pageSize), total: found.length, page, pageSize, sort,
    facets: {
      categories: [...categoryCounts].map(([value, count]) => ({ value, count })).sort((a, b) => b.count - a.count || a.value.localeCompare(b.value)),
      ratings: [4, 3, 2, 1].map(stars => ({ value: stars, count: rated.filter(p => (p.averageRating ?? 0) >= stars).length })),
      inStock: matching({ ...filters, inStock: false }).filter(p => p.stock > 0).length,
      deals: matching({ ...filters, deals: false }).filter(isOnDeal).length,
    },
  };
}

function suggest(s: DemoState, q: string) {
  if (!q.trim()) return s.products.slice(0, 5).map(p => p.name);
  const seen: string[] = [];
  for (const term of s.products.flatMap(p => [p.name, p.category, ...p.tags])) {
    if (term && contains(term, q) && !seen.some(x => sameText(x, term))) seen.push(term);
  }
  return seen.slice(0, 8);
}

// ---------------------------------------------------------------------------------------------------------
// Routing
// ---------------------------------------------------------------------------------------------------------

type Body = any;
interface Request { method: string; parts: string[]; query: URLSearchParams; body: Body }
type Handler = (s: DemoState, req: Request, params: string[]) => unknown;

const routes: [string, string, Handler][] = [];
const on = (method: string, pattern: string, handler: Handler) => routes.push([method, pattern, handler]);

// Users and addresses
on('GET', 'users', s => s.users);
on('POST', 'users', (s, { body }) => {
  if (!body?.name?.trim() || !body?.email?.trim()) fail(400, 'A name and an email are required.');
  const user: User = { id: newId(), name: body.name.trim(), email: body.email.trim(), persona: body.persona ?? 'Customer', createdAt: iso(Date.now()) };
  s.users.push(user);
  return user;
});
on('GET', 'users/:id', (s, _r, [id]) => s.users.find(u => u.id === id) ?? fail(404));
on('PUT', 'users/:id', (s, { body }, [id]) => {
  const user = s.users.find(u => u.id === id) ?? fail(404);
  Object.assign(user, { ...body, id });
  return user;
});

const listAddresses = (s: DemoState, userId: string) => s.addresses.filter(a => a.userId === userId)
  .sort((a, b) => Number(b.isDefault) - Number(a.isDefault) || b.createdAt.localeCompare(a.createdAt));
const makeDefault = (s: DemoState, userId: string, id: string) => s.addresses.filter(a => a.userId === userId).forEach(a => { a.isDefault = a.id === id; });
const findAddress = (s: DemoState, userId: string, id: string) => s.addresses.find(a => a.userId === userId && a.id === id) ?? fail(404, 'Address not found.');
function validateAddress(body: Body) {
  for (const field of ['fullName', 'line1', 'city', 'postalCode', 'country']) {
    if (!String(body?.[field] ?? '').trim()) fail(400, `${field} is required.`);
  }
}
on('GET', 'users/:id/addresses', (s, _r, [userId]) => listAddresses(s, userId));
on('POST', 'users/:id/addresses', (s, { body }, [userId]) => {
  validateAddress(body);
  const { isDefault, ...fields } = body;
  const address: Address = { line2: '', state: '', phone: '', ...fields, id: newId(), userId, isDefault: false, createdAt: iso(Date.now()) };
  s.addresses.push(address);
  if (isDefault || listAddresses(s, userId).length === 1) makeDefault(s, userId, address.id);
  return address;
});
on('PUT', 'users/:id/addresses/:addressId', (s, { body }, [userId, id]) => {
  validateAddress(body);
  const address = findAddress(s, userId, id);
  const { isDefault, ...fields } = body;
  Object.assign(address, fields, { id, userId });
  if (isDefault) makeDefault(s, userId, id);
  return address;
});
on('POST', 'users/:id/addresses/:addressId/default', (s, _r, [userId, id]) => {
  const address = findAddress(s, userId, id);
  makeDefault(s, userId, id);
  return address;
});
on('DELETE', 'users/:id/addresses/:addressId', (s, _r, [userId, id]) => {
  const address = findAddress(s, userId, id);
  s.addresses.splice(s.addresses.indexOf(address), 1);
  const newest = listAddresses(s, userId)[0];
  if (address.isDefault && newest) makeDefault(s, userId, newest.id);
});

// Vendors
on('GET', 'vendors', s => s.vendors);
on('POST', 'vendors', (s, { body }) => {
  if (!body?.name?.trim()) fail(400, 'A vendor name is required.');
  const vendor: Vendor = { rating: 0, active: true, phone: '', address: '', email: '', ...body, id: newId() };
  s.vendors.push(vendor);
  return vendor;
});
on('GET', 'vendors/:id', (s, _r, [id]) => s.vendors.find(v => v.id === id) ?? fail(404));
on('PUT', 'vendors/:id', (s, { body }, [id]) => {
  const vendor = s.vendors.find(v => v.id === id) ?? fail(404);
  return Object.assign(vendor, { ...body, id });
});

// Catalog
on('GET', 'products', s => s.products);
on('POST', 'products', (s, { body }) => {
  if (!body?.name?.trim()) fail(400, 'A product name is required.');
  if (!(body.price >= 0)) fail(400, 'The price cannot be negative.');
  const product: Product = { currency: 'USD', tags: [], imageUrl: '', description: '', ...body, id: newId(), averageRating: 0, reviewCount: 0, createdAt: iso(Date.now()) };
  s.products.push(product);
  s.inventory.push({ id: product.id, productId: product.id, vendorId: product.vendorId, warehouse: 'main', onHand: product.stock, reserved: 0, onOrder: 0, leadTimeDays: 7, updatedAt: iso(Date.now()), salesHistory: [] });
  return product;
});
on('GET', 'products/categories', s => [...new Set(s.products.map(p => p.category).filter(Boolean))].sort((a, b) => a.localeCompare(b)));
on('GET', 'products/:id', (s, _r, [id]) => requireProduct(s, id));
on('PUT', 'products/:id', (s, { body }, [id]) => {
  const product = requireProduct(s, id);
  const stockBefore = product.stock;
  Object.assign(product, { ...body, id, averageRating: product.averageRating, reviewCount: product.reviewCount });
  const item = s.inventory.find(i => i.productId === id);
  if (item && product.stock !== stockBefore) item.onHand = product.stock;
  notifyIfRestocked(s, product, stockBefore);
  return product;
});
on('DELETE', 'products/:id', (s, _r, [id]) => {
  s.products = s.products.filter(p => p.id !== id);
  s.inventory = s.inventory.filter(i => i.productId !== id);
});

// Reviews
function refreshRating(s: DemoState, productId: string) {
  const product = findProduct(s, productId);
  const reviews = s.reviews.filter(r => r.productId === productId);
  if (product) {
    product.reviewCount = reviews.length;
    product.averageRating = reviews.length ? Math.round(reviews.reduce((sum, r) => sum + r.rating, 0) / reviews.length * 10) / 10 : 0;
  }
}
on('GET', 'products/:id/reviews', (s, { query }, [id]) =>
  s.reviews.filter(r => r.productId === id).sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(r => reviewView(r, query.get('userId'))));
on('POST', 'products/:id/reviews', (s, { body }, [id]) => {
  requireProduct(s, id);
  if (!(body?.rating >= 1 && body.rating <= 5)) fail(400, 'Rating must be between 1 and 5.');
  const verifiedPurchase = s.orders.some(o => o.userId === body.userId && o.status === 'Delivered' && o.items.some(i => i.productId === id));
  const review: StoredReview = {
    id: newId(), productId: id, userId: body.userId, title: body.title ?? '', body: body.body ?? '', rating: body.rating,
    mediaIds: [], createdAt: iso(Date.now()), verifiedPurchase, voters: [],
  };
  s.reviews.push(review);
  refreshRating(s, id);
  return reviewView(review, body.userId);
});
on('POST', 'products/:id/reviews/:reviewId/helpful', (s, { body }, [, reviewId]) => {
  if (!body?.userId) fail(400, 'A user id is required to vote.');
  const review = s.reviews.find(r => r.id === reviewId) ?? fail(404, `Review '${reviewId}' was not found.`);
  if (review.userId === body.userId) fail(400, 'You cannot vote on your own review.');
  if (!review.voters.includes(body.userId)) review.voters.push(body.userId);
  return reviewView(review, body.userId);
});

// Questions and answers
on('GET', 'products/:id/questions', (s, _r, [id]) => s.questions.filter(q => q.productId === id).sort((a, b) => b.createdAt.localeCompare(a.createdAt)));
on('POST', 'products/:id/questions', (s, { body }, [id]) => {
  requireProduct(s, id);
  if (!body?.text?.trim()) fail(400, 'Text must be between 1 and 500 characters.');
  const question: ProductQuestion = { id: newId(), productId: id, userId: body.userId, userName: body.userName, text: body.text.trim(), createdAt: iso(Date.now()), answers: [] };
  s.questions.push(question);
  return question;
});
on('POST', 'products/:id/questions/:questionId/answers', (s, { body }, [, questionId]) => {
  const question = s.questions.find(q => q.id === questionId) ?? fail(404, `Question '${questionId}' was not found.`);
  if (!body?.text?.trim()) fail(400, 'Text must be between 1 and 500 characters.');
  question.answers.push({ id: newId(), userId: body.userId, userName: body.userName, text: body.text.trim(), isSeller: body.persona === 'Vendor', createdAt: iso(Date.now()) });
  return question;
});

// Back-in-stock alerts
on('GET', 'products/:id/stock-alerts/:userId', (s, _r, [id, userId]) => ({ subscribed: s.stockAlerts.some(a => a.productId === id && a.userId === userId) }));
on('POST', 'products/:id/stock-alerts', (s, { body }, [id]) => {
  if (!body?.userId) fail(400, 'A user id is required.');
  const product = requireProduct(s, id);
  if (product.stock > 0) fail(409, 'The product is in stock.');
  const alert = { productId: id, userId: body.userId, createdAt: iso(Date.now()) };
  if (!s.stockAlerts.some(a => a.productId === id && a.userId === body.userId)) s.stockAlerts.push(alert);
  return alert;
});
on('DELETE', 'products/:id/stock-alerts/:userId', (s, _r, [id, userId]) => {
  s.stockAlerts = s.stockAlerts.filter(a => !(a.productId === id && a.userId === userId));
});

// Search
on('GET', 'search', (s, { query }) => search(s, query));
on('GET', 'search/suggest', (s, { query }) => suggest(s, query.get('q') ?? ''));

// Cart
function addLine(s: DemoState, userId: string, productId: string, quantity: number) {
  if (!(quantity > 0)) fail(400, 'Quantity must be greater than zero.');
  const product = requireProduct(s, productId);
  if (product.stock <= 0) fail(409, `'${product.name}' is out of stock.`);
  const cart = cartFor(s, userId);
  const line = cart.items.find(i => i.productId === productId);
  const total = (line?.quantity ?? 0) + quantity;
  if (total > product.stock) fail(409, `Only ${product.stock} of '${product.name}' left in stock.`);
  if (line) Object.assign(line, { quantity: total, price: product.price, currency: product.currency });
  else cart.items.push({ productId, name: product.name, price: product.price, quantity, currency: product.currency });
  cart.savedForLater = cart.savedForLater.filter(i => i.productId !== productId);
}
function recommendationsFor(s: DemoState, productId: string, limit = 5) {
  const product = findProduct(s, productId);
  const together = new Map<string, number>();
  s.orders.filter(o => o.items.some(i => i.productId === productId))
    .forEach(o => o.items.forEach(i => i.productId !== productId && together.set(i.productId, (together.get(i.productId) ?? 0) + 1)));
  return s.products
    .filter(p => p.id !== productId && p.stock > 0 && (together.has(p.id) || (product && (p.category === product.category || p.tags.some(t => product.tags.includes(t))))))
    .sort((a, b) => (together.get(b.id) ?? 0) - (together.get(a.id) ?? 0) || a.name.localeCompare(b.name))
    .slice(0, limit);
}
on('GET', 'cart/:userId', (s, _r, [userId]) => cartView(s, userId));
on('DELETE', 'cart/:userId', (s, _r, [userId]) => { cartFor(s, userId).items = []; return cartView(s, userId); });
on('POST', 'cart/:userId/items', (s, { body }, [userId]) => {
  addLine(s, userId, body?.productId, body?.quantity);
  return { cart: cartView(s, userId), recommendations: recommendationsFor(s, body.productId, 4) };
});
on('POST', 'cart/:userId/items/bulk', (s, { body }, [userId]) => {
  const items: { productId: string; quantity: number }[] = body?.items ?? [];
  if (!items.length || items.length > 20) fail(400, 'Add between 1 and 20 products at a time.');
  if (new Set(items.map(i => i.productId)).size !== items.length) fail(400, 'Each product can only be listed once.');
  const before = JSON.stringify(cartFor(s, userId));
  try { items.forEach(i => addLine(s, userId, i.productId, i.quantity)); } catch (e) { s.carts[userId] = JSON.parse(before); throw e; }
  return cartView(s, userId);
});
on('PUT', 'cart/:userId/items/:productId', (s, { body }, [userId, productId]) => {
  const line = cartFor(s, userId).items.find(i => i.productId === productId) ?? fail(404);
  if (!(body?.quantity > 0)) fail(400, 'Quantity must be greater than zero.');
  const product = findProduct(s, productId);
  if (product && body.quantity > product.stock) fail(409, `Only ${product.stock} of '${product.name}' left in stock.`);
  line.quantity = body.quantity;
  return cartView(s, userId);
});
on('DELETE', 'cart/:userId/items/:productId', (s, _r, [userId, productId]) => {
  const cart = cartFor(s, userId);
  cart.items = cart.items.filter(i => i.productId !== productId);
  return cartView(s, userId);
});
on('POST', 'cart/:userId/items/:productId/save-for-later', (s, _r, [userId, productId]) => {
  const cart = cartFor(s, userId);
  const line = cart.items.find(i => i.productId === productId) ?? fail(404, 'That product is not in the cart.');
  cart.items = cart.items.filter(i => i !== line);
  cart.savedForLater = [line, ...cart.savedForLater.filter(i => i.productId !== productId)];
  return cartView(s, userId);
});
on('POST', 'cart/:userId/saved/:productId/move-to-cart', (s, _r, [userId, productId]) => {
  const cart = cartFor(s, userId);
  const saved = cart.savedForLater.find(i => i.productId === productId) ?? fail(404, 'That product is not saved for later.');
  addLine(s, userId, productId, saved.quantity);
  return cartView(s, userId);
});
on('DELETE', 'cart/:userId/saved/:productId', (s, _r, [userId, productId]) => {
  const cart = cartFor(s, userId);
  cart.savedForLater = cart.savedForLater.filter(i => i.productId !== productId);
  return cartView(s, userId);
});

on('POST', 'cart/:userId/checkout', (s, { body }, [userId]) => {
  const buyNow = !!body?.buyNowProductId;
  const quantity = Number(body?.quantity ?? 1);
  if (buyNow && !(quantity >= 1 && quantity <= 100)) fail(400, 'The quantity must be between 1 and 100.');
  const items = buyNow
    ? [{ productId: body.buyNowProductId as string, name: requireProduct(s, body.buyNowProductId).name, quantity }]
    : snapshot(cartFor(s, userId).items);
  if (!items.length) fail(400, 'There is nothing to check out.');
  startCheckout(s, userId, items, buyNow);
});

// Wish list
on('GET', 'wishlist/:userId', (s, _r, [userId]) => wishListView(s, userId));
on('POST', 'wishlist/:userId/items', (s, { body }, [userId]) => {
  const product = requireProduct(s, body?.productId);
  const list = (s.wishLists[userId] ??= []);
  if (!list.some(e => e.productId === product.id)) list.push({ productId: product.id, name: product.name, priceWhenAdded: product.price, currencyWhenAdded: product.currency, addedAt: iso(Date.now()) });
  return wishListView(s, userId);
});
on('DELETE', 'wishlist/:userId/items/:productId', (s, _r, [userId, productId]) => {
  s.wishLists[userId] = (s.wishLists[userId] ?? []).filter(e => e.productId !== productId);
  return wishListView(s, userId);
});
on('POST', 'wishlist/:userId/items/:productId/move-to-cart', (s, _r, [userId, productId]) => {
  if (!(s.wishLists[userId] ?? []).some(e => e.productId === productId)) fail(404, 'That product is not on the wish list.');
  addLine(s, userId, productId, 1);
  s.wishLists[userId] = s.wishLists[userId].filter(e => e.productId !== productId);
  return { wishList: wishListView(s, userId), cart: cartView(s, userId) };
});

// Recommendations
on('GET', 'recommendations/also-purchased/:productId', (s, { query }, [productId]) => recommendationsFor(s, productId, Number(query.get('limit') ?? 5)));
on('GET', 'recommendations/for-you', (s, { query }) => {
  const viewed = query.getAll('viewed');
  const limit = Number(query.get('limit') ?? 8);
  const seen = viewed.map(id => findProduct(s, id)).filter((p): p is Product => !!p);
  if (!seen.length) return [];
  return s.products
    .filter(p => !viewed.includes(p.id) && p.stock > 0 && seen.some(v => v.category === p.category || v.tags.some(t => p.tags.includes(t))))
    .slice(0, limit);
});

// Orders and coupons
on('POST', 'orders/quote', (s, { body }) => quote(s, body ?? {}));
on('GET', 'orders/shipping-policy', () => ({ freeShippingThreshold: FREE_SHIPPING_THRESHOLD, standardShippingFee: SHIPPING_FEES.Standard }));
on('GET', 'orders/currencies', () => ({ baseCurrency: 'USD', rates: RATES }));
on('POST', 'orders', (s, { body }) => orderView(placeOrder(s, body ?? {})));
on('GET', 'orders', s => [...s.orders].sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(orderView));
on('GET', 'orders/user/:userId', (s, _r, [userId]) =>
  s.orders.filter(o => o.userId === userId).sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(orderView));
on('GET', 'orders/:id', (s, _r, [id]) => orderView(findOrder(s, id)));
on('GET', 'orders/:id/status', (s, _r, [id]) => {
  const order = findOrder(s, id);
  return { orderId: order.id, status: order.status, history: order.history };
});
on('POST', 'orders/:id/cancel', (s, _r, [id]) => {
  const order = findOrder(s, id);
  if (['Shipped', 'Delivered'].includes(order.status)) fail(409, 'Shipped orders cannot be cancelled.');
  if (['ReturnRequested', 'Returned'].includes(order.status)) fail(409, 'Orders being returned cannot be cancelled.');
  if (order.status !== 'Cancelled') {
    cancelOrder(s, order, 'Cancelled by user.');
    s.notifications.push(note({ userId: order.userId, title: 'Order cancelled', body: 'Your order was cancelled and any payment refunded.', reference: id, topic: 'order.status' }));
  }
  return orderView(order);
});
on('POST', 'orders/:id/return', (s, { body }, [id]) => {
  const reason = String(body?.reason ?? '').trim();
  if (!reason || reason.length > 500) fail(400, 'A return reason of 1 to 500 characters is required.');
  const order = findOrder(s, id);
  if (order.status === 'ReturnRequested') return orderView(order);
  if (order.status !== 'Delivered') fail(409, 'Only delivered orders can be returned.');
  const delivered = [...order.history].reverse().find(h => h.status === 'Delivered');
  if (delivered && Date.now() - Date.parse(delivered.timestamp) > RETURN_WINDOW_DAYS * DAY) fail(409, `The ${RETURN_WINDOW_DAYS}-day return window has closed.`);
  order.returnReason = reason;
  setStatus(order, 'ReturnRequested', `Return requested: ${reason}`);
  trace(s, order, 'ReturnRequested', 'Return requested', Date.now(), '', 'customer');
  return orderView(order);
});
on('POST', 'orders/:id/return/complete', (s, _r, [id]) => {
  const order = findOrder(s, id);
  if (order.status === 'Returned') return orderView(order);
  if (order.status !== 'ReturnRequested') fail(409, 'Only orders with a requested return can be completed.');
  setStatus(order, 'Returned', 'Return received and refunded.');
  order.items.forEach(i => syncStock(s, i.productId, i.quantity));
  refund(s, id);
  trace(s, order, 'Returned', 'Return received at the warehouse', Date.now(), 'Seattle DC', 'fulfillment');
  s.notifications.push(note({ userId: order.userId, title: 'Refund issued', body: 'Your return was received and refunded.', reference: id, topic: 'payment.refunded' }));
  return orderView(order);
});

function couponFromBody(body: Body, id: string): Coupon {
  if (!/^[A-Z0-9]{3,20}$/.test(id)) fail(400, 'Coupon codes are 3 to 20 letters or digits.');
  if (!(body?.value > 0)) fail(400, 'The coupon value must be greater than zero.');
  if ((body.kind ?? 'Percent') === 'Percent' && body.value > 100) fail(400, 'A percent coupon cannot be more than 100%.');
  return { id, description: body.description ?? '', kind: body.kind ?? 'Percent', value: body.value, minSubtotal: body.minSubtotal ?? 0, expiresAt: body.expiresAt ?? null, active: body.active ?? true };
}
on('GET', 'coupons', s => [...s.coupons].sort((a, b) => a.id.localeCompare(b.id)));
on('POST', 'coupons', (s, { body }) => {
  const id = String(body?.code ?? '').trim().toUpperCase();
  const coupon = couponFromBody(body, id);
  if (s.coupons.some(c => c.id === id)) fail(409, `Coupon '${id}' already exists.`);
  s.coupons.push(coupon);
  return coupon;
});
on('PUT', 'coupons/:code', (s, { body }, [code]) => {
  const index = s.coupons.findIndex(c => c.id === code.toUpperCase());
  if (index < 0) fail(404, `Coupon '${code}' was not found.`);
  s.coupons[index] = couponFromBody(body, s.coupons[index].id);
  return s.coupons[index];
});
on('DELETE', 'coupons/:code', (s, _r, [code]) => {
  if (!s.coupons.some(c => c.id === code.toUpperCase())) fail(404, `Coupon '${code}' was not found.`);
  s.coupons = s.coupons.filter(c => c.id !== code.toUpperCase());
});

// Fulfillment, payments and billing
on('GET', 'fulfillment/shipments', s => [...s.shipments].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt)));
on('POST', 'fulfillment/shipments/:orderId/advance', (s, _r, [orderId]) => advanceShipment(s, orderId));
on('POST', 'payments', (s, { body }) => {
  if (!body?.orderId) fail(400, 'An order id is required.');
  if (!['Card', 'UPI', 'NetBanking', 'GiftCard'].includes(body.method)) fail(400, `Unsupported payment method '${body.method}'.`);
  const order = s.orders.find(o => o.id === body.orderId) ?? fail(404, 'Order was not found.');
  if (order.status === 'Cancelled') fail(409, 'This order was cancelled.');
  if (!['Created', 'AwaitingPayment'].includes(order.status)) fail(409, 'This order has already been paid.');
  if (Math.abs(Number(body.amount) - order.total) > 0.001) fail(400, `The payment amount must equal the order total of ${order.total} ${order.currency}.`);
  let gift: { card: StoredGiftCard; amount: number } | undefined;
  if (String(body.giftCardCode ?? '').trim()) {
    const card = findGiftCard(s, body.giftCardHash);
    if (card.currency !== order.currency.toUpperCase()) fail(400, `This gift card can only pay for orders in ${card.currency}.`);
    const amount = body.giftCardAmount ?? Math.min(card.balance, order.total);
    if (card.balance <= 0 || amount > card.balance) fail(409, `The gift card balance is ${card.balance} ${card.currency}.`);
    if (!(amount > 0 && amount <= order.total)) fail(400, 'The gift card amount must be more than zero and at most the order total.');
    if (roundTo(amount, decimalsOf(card.currency)) !== amount) fail(400, 'The amount has too many decimals for its currency.');
    gift = { card, amount };
  }
  if (body.method === 'GiftCard' && gift?.amount !== order.total) {
    fail(400, gift ? 'The gift card does not cover this order. Choose another payment method for the rest.' : 'A gift card code is required.');
  }
  return pay(s, order, body.method, body.cardNumber, Date.now(), gift);
});
on('GET', 'payments/:id', (s, _r, [id]) => s.payments.find(p => p.id === id) ?? fail(404));
on('GET', 'payments/by-order/:orderId', (s, _r, [orderId]) => s.payments.filter(p => p.orderId === orderId).sort((a, b) => b.createdAt.localeCompare(a.createdAt)));
on('POST', 'payments/methods', (_s, { body }) => {
  const maskedInstrument = instrument('Card', body?.cardNumber);
  return { token: `simcard_${maskedInstrument.slice(-4)}_${newId()}`, maskedInstrument };
});

// Gift cards
const plainCode = (code: unknown) => String(code ?? '').toUpperCase().replace(/[^A-Z0-9]/g, '');
const findGiftCard = (s: DemoState, hash: unknown) => s.giftCards.find(c => c.codeHash && c.codeHash === hash) ?? fail(404, 'Gift card was not found.');
const giftCardView = ({ code: _code, codeHash: _codeHash, purchaseHash: _hash, purchaseMethod: _method, ...card }: StoredGiftCard): GiftCard => card;
async function digest(value: string) {
  return new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(value)));
}
const hex = (bytes: Uint8Array) => Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
async function giftCardCode(key: string) {
  const alphabet = '23456789ABCDEFGHJKLMNPQRSTUVWXYZ';
  const bytes = await digest(`gift-card-code:${key}`);
  let accumulator = 0, bits = 0, characters = '';
  for (const byte of bytes) {
    accumulator = (accumulator << 8) | byte;
    bits += 8;
    while (bits >= 5 && characters.length < 16) {
      bits -= 5;
      characters += alphabet[(accumulator >> bits) & 31];
    }
    if (characters.length === 16) break;
  }
  return `NKGC-${characters.match(/.{4}/g)!.join('-')}`;
}
on('POST', 'gift-cards', (s, { body }) => {
  if (!body?.userId) fail(400, 'A user id is required.');
  const currency = String(body.currency ?? 'USD').trim().toUpperCase();
  const amount = Number(body.amount);
  const limits = GIFT_CARD_LIMITS[currency] ?? fail(400, `Gift cards are not sold in '${currency}'.`);
  if (!(amount >= limits.min && amount <= limits.max)) fail(400, `Gift cards hold between ${limits.min} and ${limits.max} ${currency}.`);
  if (roundTo(amount, decimalsOf(currency)) !== amount) fail(400, 'The amount has too many decimals for its currency.');
  if (!['Card', 'UPI', 'NetBanking'].includes(body.method)) fail(400, `Unsupported payment method '${body.method}'.`);
  if (!/^[0-9a-f]{64}$/.test(body.purchaseKey ?? '')) fail(400, 'A 256-bit lowercase hexadecimal purchase key is required.');
  const hash = body.purchaseHash as string;
  const existing = s.giftCards.find(c => c.purchaseHash === hash);
  if (existing) {
    if (existing.purchaserUserId !== body.userId || existing.initialAmount !== amount || existing.currency !== currency || existing.purchaseMethod !== body.method)
      fail(409, 'The purchase key belongs to a different purchase.');
    return { code: body.generatedCode, card: giftCardView(existing) };
  }
  if (body.recoverOnly) fail(404, 'Purchase not found.');
  const now = Date.now();
  const id = newId();
  const payment: Payment = { id: newId(), orderId: `giftcard-${id}`, amount, currency, status: 'Captured', method: body.method, maskedInstrument: instrument(body.method, body.cardNumber), createdAt: iso(now) };
  const code = body.generatedCode as string;
  const card: StoredGiftCard = { id, codeHash: body.giftCardHash, purchaseHash: hash, purchaseMethod: body.method, last4: code.slice(-4), purchaserUserId: body.userId, currency, initialAmount: amount, balance: 0, createdAt: iso(now), entries: [] };
  postToGiftCard(card, 'Issued', amount, { ...payment, orderId: '' }, now);
  s.payments.push(payment);
  s.giftCards.push(card);
  return { code, card: giftCardView(card) };
});
on('POST', 'gift-cards/balance', (s, { body }): GiftCardBalance => {
  const { last4, currency, initialAmount, balance, entries } = findGiftCard(s, body?.giftCardHash);
  return { last4, currency, initialAmount, balance, entries };
});
on('GET', 'gift-cards/user/:userId', (s, _r, [userId]) =>
  s.giftCards.filter(c => c.purchaserUserId === userId).sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(giftCardView));

// Subscriptions
const subscriptionView = ({ cardLast4: _cardLast4, ...subscription }: StoredSubscription): Subscription => subscription;
on('GET', 'subscriptions/options', () => ({ discountPercent: SUBSCRIPTION_DISCOUNT_PERCENT }));
on('GET', 'subscriptions/user/:userId', (s, _r, [userId]) =>
  s.subscriptions.filter(x => x.userId === userId).sort((a, b) => b.createdAt.localeCompare(a.createdAt)).map(subscriptionView));
on('POST', 'subscriptions', (s, { body }) => {
  if (!body?.userId || !body.productId) fail(400, 'A subscription requires a user and a product.');
  if (!(Number.isInteger(body.quantity) && body.quantity >= 1 && body.quantity <= 100)) fail(400, 'The quantity must be between 1 and 100.');
  if (!['Weekly', 'Monthly', 'Yearly'].includes(body.interval)) fail(400, 'Choose a weekly, monthly or yearly interval.');
  if (!String(body.shippingAddress ?? '').trim()) fail(400, 'A shipping address is required.');
  const cardLast4 = /^simcard_(\d{4})_/.exec(body.paymentMethodToken ?? '')?.[1]
    ?? fail(400, 'A saved payment method is required; send its token, never the card number.');
  const now = Date.now();
  const subscription: StoredSubscription = {
    id: newId(), userId: body.userId, productId: body.productId, productName: '', quantity: body.quantity, interval: body.interval, status: 'Active',
    discountPercent: SUBSCRIPTION_DISCOUNT_PERCENT, shippingAddress: body.shippingAddress.trim(), nextBillingAt: nextBilling(iso(now), body.interval, now),
    createdAt: iso(now), pendingOrderId: '', lastOrderId: '', lastError: '', cycle: 1, anchorAt: iso(now), cardLast4,
    currency: body.currency, country: body.country, region: body.region,
  };
  const order = deliver(s, subscription, now);
  s.subscriptions.push(subscription);
  return { subscription: subscriptionView(subscription), order: orderView(order) };
});
on('POST', 'subscriptions/:id/:action', (s, _r, [id, action]) => {
  if (!['pause', 'resume', 'cancel'].includes(action)) fail(404);
  const subscription = s.subscriptions.find(x => x.id === id) ?? fail(404);
  if (subscription.status === 'Cancelled' && action !== 'cancel') fail(409, 'Cancelled subscriptions cannot be changed.');
  if (action === 'cancel') subscription.status = 'Cancelled';
  else if (action === 'pause') subscription.status = 'Paused';
  else if (subscription.status === 'Paused') {
    const now = Date.now();
    // Orders right away when the renewal date passed during the pause or the last charge failed.
    if (Date.parse(subscription.nextBillingAt) <= now || subscription.lastError) {
      subscription.anchorAt = iso(now);
      subscription.nextBillingAt = iso(now);
    }
    subscription.status = 'Active';
    subscription.lastError = '';
  }
  return subscriptionView(subscription);
});

on('GET', 'analytics/report', (s, { query }) => analyticsReport(s, query.get('vendorId'), query.get('from'), query.get('to')));
on('GET', 'billing/invoices', (s, { query }) => {
  const userId = query.get('userId');
  return s.invoices.filter(i => !userId || i.userId === userId).sort((a, b) => b.issuedAt.localeCompare(a.issuedAt));
});
on('GET', 'billing/invoices/:orderId', (s, _r, [orderId]) => s.invoices.find(i => i.orderId === orderId) ?? fail(404));

// Inventory
const findInventory = (s: DemoState, productId: string) => s.inventory.find(i => i.productId === productId) ?? fail(404);
on('GET', 'inventory', (s, { query }) => {
  const vendorId = query.get('vendorId');
  return s.inventory.filter(i => !vendorId || i.vendorId === vendorId).map(inventoryView);
});
on('GET', 'inventory/reorder-suggestions', (s, { query }) => s.inventory
  .map(i => forecast(i, Number(query.get('horizonDays') ?? 30)))
  .filter(f => f.reorderNow)
  .sort((a, b) => a.daysOfCoverRemaining - b.daysOfCoverRemaining));
on('GET', 'inventory/:productId/forecast', (s, { query }, [productId]) => forecast(findInventory(s, productId), Number(query.get('horizonDays') ?? 30)));
on('POST', 'inventory/:productId/adjust', (s, { body }, [productId]) => {
  const item = findInventory(s, productId);
  const delta = Number(body?.delta);
  if (!Number.isInteger(delta) || delta === 0) fail(400, 'The adjustment must be a whole number other than zero.');
  if (item.onHand + delta < item.reserved) fail(409, 'On-hand stock cannot drop below the reserved quantity.');
  syncStock(s, productId, delta);
  if (delta > 0) item.onOrder = Math.max(0, item.onOrder - delta);
  return inventoryView(item);
});
on('POST', 'inventory/:productId/replenish', (s, { body }, [productId]) => {
  const item = findInventory(s, productId);
  const quantity = Number(body?.quantity);
  if (!Number.isInteger(quantity) || quantity <= 0) fail(400, 'Quantity must be greater than zero.');
  item.onOrder += quantity;
  item.updatedAt = iso(Date.now());
  return inventoryView(item);
});

// Supply chain
on('GET', 'supplychain/traces', (s, { query }) => s.traces.filter(t =>
  (!query.get('userId') || t.userId === query.get('userId')) && (!query.get('referenceType') || t.referenceType === query.get('referenceType'))));
on('GET', 'supplychain/traces/:reference', (s, _r, [reference]) => s.traces.find(t => t.reference === reference) ?? fail(404));

// Notifications
function notificationsFor(s: DemoState, userId: string | null, audience: string | null) {
  return s.notifications.filter(n => (userId ? n.userId === userId || (!!audience && n.audience === audience) : !audience || n.audience === audience));
}
on('GET', 'notifications', (s, { query }) => {
  const items = notificationsFor(s, query.get('userId'), query.get('audience'))
    .filter(n => query.get('unreadOnly') !== 'true' || !n.read)
    .sort((a, b) => b.createdAt.localeCompare(a.createdAt));
  return { unreadCount: items.filter(n => !n.read).length, items };
});
on('POST', 'notifications/read-all', (s, { body }) => {
  const unread = notificationsFor(s, body?.userId ?? null, body?.audience ?? null).filter(n => !n.read);
  unread.forEach(n => { n.read = true; });
  return { updated: unread.length };
});
on('POST', 'notifications/:id/read', (s, _r, [id]) => {
  const n = s.notifications.find(x => x.id === id) ?? fail(404);
  n.read = true;
  return n;
});

function match(pattern: string, parts: string[]): string[] | null {
  const segments = pattern.split('/');
  if (segments.length !== parts.length) return null;
  const params: string[] = [];
  for (let i = 0; i < segments.length; i++) {
    if (segments[i].startsWith(':')) params.push(parts[i]);
    else if (segments[i] !== parts[i]) return null;
  }
  return params;
}

/** Answers one API call the way the gateway would; failures throw with the service's error message. */
export async function demoRequest<T>(path: string, init?: RequestInit): Promise<T> {
  await Promise.resolve();
  const url = new URL(path, 'http://demo.local');
  const parts = url.pathname.replace(/^\/api\//, '').split('/').filter(Boolean).map(decodeURIComponent);
  const method = (init?.method ?? 'GET').toUpperCase();
  let body: Body = typeof init?.body === 'string' && init.body ? JSON.parse(init.body) : undefined;
  if (method === 'POST' && url.pathname === '/api/gift-cards' && /^[0-9a-f]{64}$/.test(body?.purchaseKey ?? '')) {
    body.purchaseHash = hex(await digest(`gift-card-purchase:${body.purchaseKey}`));
    body.generatedCode = await giftCardCode(body.purchaseKey);
    body.giftCardHash = hex(await digest(plainCode(body.generatedCode)));
  } else if (method === 'POST' && url.pathname === '/api/gift-cards/balance') {
    body ??= {};
    body.giftCardHash = hex(await digest(plainCode(body?.code)));
  } else if (method === 'POST' && url.pathname === '/api/payments' && body?.giftCardCode) {
    body.giftCardHash = hex(await digest(plainCode(body.giftCardCode)));
  }
  // Exact segments win over parameters, so "products/categories" is not read as a product id.
  const candidates = routes
    .filter(([m]) => m === method)
    .map(([, pattern, handler]) => ({ pattern, handler, params: match(pattern, parts) }))
    .filter(c => c.params)
    .sort((a, b) => a.pattern.split(':').length - b.pattern.split(':').length);
  const route = candidates[0];
  if (!route) throw new HttpError(404);
  const state = load();
  for (const card of state.giftCards) {
    if (card.code) {
      card.codeHash = hex(await digest(plainCode(card.code)));
      delete card.code;
      save();
    }
  }
  const now = Date.now();
  const reminded = remindAbandoned(state, now);
  if (renewSubscriptions(state, now) || reminded) save();
  try {
    const result = route.handler(state, { method, parts, query: url.searchParams, body }, route.params!);
    if (method !== 'GET') save();
    return (result === undefined ? undefined : JSON.parse(JSON.stringify(result))) as T;
  } catch (e) {
    // A failed write may have changed the state part-way; reload what was last saved.
    if (method !== 'GET') { cached = null; }
    throw e;
  }
}
