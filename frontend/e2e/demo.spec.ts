import { test, expect, type Page } from '@playwright/test';
import path from 'path';
import type { AppNotification, CheckoutQuote, InventoryItem, Invoice, Order, Payment, Product, SupplyChainTrace, WishList } from '../src/api/client';

// Runs against the dev server started with VITE_DEMO_MODE=true (the "demo" project in playwright.config.ts),
// the way the GitHub Pages site is built: nothing is mocked here and no backend is running.
const ss = (name: string) => path.join('e2e', 'screenshots', `${name}.png`);

async function pickUser(page: Page, userId: string) {
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId(`persona-option-${userId}`).click();
}

async function demoCall<T>(page: Page, route: string, method = 'GET', body?: unknown): Promise<T> {
  const modulePath = `${process.env.BASE_PATH ?? '/'}src/api/demo.ts`;
  return page.evaluate(async ({ route, method, body, modulePath }) => {
    const { demoRequest } = await import(modulePath);
    return demoRequest(route, { method, body: body === undefined ? undefined : JSON.stringify(body) });
  }, { route, method, body, modulePath });
}

test.beforeEach(async ({ page }) => {
  // Every call has to be answered in the browser; fail loudly if one reaches the network.
  // (A URL predicate, because a `**/api/**` glob would also catch Vite's /src/api/*.ts modules.)
  await page.route(url => url.pathname.startsWith('/api/'), route => route.abort());
});

test('demo mode shows the sample catalog without a backend', async ({ page }) => {
  await page.goto('/');
  await expect(page.getByTestId('demo-banner')).toContainText('Demo mode');
  const grid = page.getByTestId('product-grid');
  await expect(grid.getByTestId('product-card-prod-headphones')).toBeVisible();
  await expect(grid.locator('[data-testid^="product-card-"]')).toHaveCount(6);
  await page.getByTestId('persona-switcher-btn').click();
  await expect(page.getByTestId('persona-option-user-customer')).toContainText('Asha Customer');
  await expect(page.locator('[data-testid^="persona-option-user-"]')).toHaveCount(4);
  await page.keyboard.press('Escape');
  await page.screenshot({ path: ss('demo-home'), animations: 'disabled' });
});

test('a customer can check out and pay in demo mode, and the order is kept', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  await expect(page.getByTestId('nav-cart-badge')).toHaveText('1');

  await page.goto('/orders');
  await expect(page.getByTestId('order-status-de300001-0000-4000-8000-000000000001')).toBeVisible();
  await expect(page.locator('[data-testid^="order-card-"]')).toHaveCount(3);
  await page.screenshot({ path: ss('demo-orders'), animations: 'disabled' });

  await page.goto('/cart');
  await expect(page.getByTestId('cart-item-prod-mug')).toBeVisible();
  await page.getByTestId('checkout-btn').click();
  await expect(page.getByTestId('checkout-quote')).toBeVisible();
  await page.getByTestId('place-order-btn').click();
  await page.getByTestId('card-number').fill('4242 4242 4242 4242');
  await page.getByTestId('card-holder').fill('Asha Customer');
  await page.getByTestId('card-expiry').fill('12/30');
  await page.getByTestId('card-cvv').fill('123');
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-detail-page')).toBeVisible();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');

  // Changes survive a reload: they are kept in this browser.
  await page.goto('/orders');
  await expect(page.locator('[data-testid^="order-card-"]')).toHaveCount(4);
  await expect(page.getByTestId('nav-cart-badge')).toHaveCount(0);
  await page.goto('/billing');
  await expect(page.locator('[data-testid^="invoice-paid-"]')).toHaveCount(4);
});

test('fulfillment, inventory and reset work on the demo data', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-fulfillment');
  await page.goto('/fulfillment');
  await expect(page.getByTestId('shipment-status-de300003-0000-4000-8000-000000000003')).toContainText('Pending');
  await page.getByTestId('advance-de300003-0000-4000-8000-000000000003').click();
  await expect(page.getByTestId('shipment-status-de300003-0000-4000-8000-000000000003')).toContainText('Packed');
  await page.screenshot({ path: ss('demo-fulfillment'), animations: 'disabled' });

  await pickUser(page, 'user-vendor');
  await page.goto('/inventory');
  await expect(page.locator('[data-testid^="inventory-row-"]')).toHaveCount(6);

  await page.getByTestId('demo-reset').click();
  await pickUser(page, 'user-fulfillment');
  await page.goto('/fulfillment');
  await expect(page.getByTestId('shipment-status-de300003-0000-4000-8000-000000000003')).toContainText('Pending');
});

test('cancellation persists an exception trace and clears only the refunded invoice', async ({ page }) => {
  const orderId = 'de300003-0000-4000-8000-000000000003';
  await page.goto('/');
  await pickUser(page, 'user-customer');
  await page.goto(`/orders/${orderId}`);
  await expect(page.getByTestId('trace-current-stage')).toHaveText('PaymentSettled');
  await page.getByTestId('cancel-order-btn').click();
  await page.getByTestId('cancel-order-confirm').click();
  await expect(page.getByTestId('trace-current-stage')).toHaveText('Exception');
  await page.reload();
  await expect(page.getByTestId('trace-current-stage')).toHaveText('Exception');
  await demoCall(page, `/api/orders/${orderId}/cancel`, 'POST');
  const trace = await demoCall<SupplyChainTrace>(page, `/api/supplychain/traces/${orderId}`);
  expect(trace.events.filter(e => e.stage === 'Exception')).toHaveLength(1);
  await page.screenshot({ path: ss('demo-cancelled'), animations: 'disabled' });
  await page.goto('/billing');
  await expect(page.getByTestId('invoice-paid-inv-de300003')).toHaveText('No');
  await expect(page.getByTestId('invoice-paid-inv-de300001')).toHaveText('Yes');
});

test('completed returns clear the invoice and refund the payment', async ({ page }) => {
  const orderId = 'de300001-0000-4000-8000-000000000001';
  await page.goto('/');
  await demoCall(page, `/api/orders/${orderId}`);
  const state = await page.evaluate(() => JSON.parse(localStorage.getItem('nakshatra_demo_state_v1')!));
  const paymentId = state.payments.find((p: Payment) => p.orderId === orderId).id;
  await demoCall(page, `/api/orders/${orderId}/return`, 'POST', { reason: 'Wrong item' });
  expect((await demoCall<Invoice>(page, `/api/billing/invoices/${orderId}`)).paid).toBe(true);
  await demoCall(page, `/api/orders/${orderId}/return/complete`, 'POST');
  await page.reload();
  expect((await demoCall<Invoice>(page, `/api/billing/invoices/${orderId}`)).paid).toBe(false);
  expect((await demoCall<Payment>(page, `/api/payments/${paymentId}`)).status).toBe('Refunded');
  expect((await demoCall<Invoice>(page, '/api/billing/invoices/de300002-0000-4000-8000-000000000002')).paid).toBe(true);
});

test('wish-list price drops require a known matching saved currency', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  await page.goto('/wishlist');
  await expect(page.getByTestId('wishlist-price-drop-prod-chair')).toBeVisible();
  await demoCall(page, '/api/products/prod-chair', 'PUT', { price: 100, currency: 'EUR' });
  await page.reload();
  await expect(page.getByTestId('wishlist-price-drop-prod-chair')).toHaveCount(0);

  await demoCall(page, '/api/wishlist/user-customer/items', 'POST', { productId: 'prod-lamp' });
  await demoCall(page, '/api/products/prod-lamp', 'PUT', { price: 50, currency: 'usd' });
  await page.reload();
  let list = await demoCall<WishList>(page, '/api/wishlist/user-customer');
  expect(list.items.find(i => i.productId === 'prod-lamp')?.priceDropped).toBe(true);
  await demoCall(page, '/api/products/prod-lamp', 'PUT', { price: 59 });
  list = await demoCall<WishList>(page, '/api/wishlist/user-customer');
  expect(list.items.find(i => i.productId === 'prod-lamp')?.priceDropped).toBe(false);

  // Older persisted entries have no saved currency; do not infer it from today's catalog.
  await page.evaluate(() => {
    const key = 'nakshatra_demo_state_v1';
    const state = JSON.parse(localStorage.getItem(key)!);
    delete state.wishLists['user-customer'][0].currencyWhenAdded;
    localStorage.setItem(key, JSON.stringify(state));
  });
  await page.reload();
  await demoCall(page, '/api/products/prod-chair', 'PUT', { currency: 'USD' });
  list = await demoCall<WishList>(page, '/api/wishlist/user-customer');
  expect(list.items.find(i => i.productId === 'prod-chair')?.priceDropped).toBe(false);
});

for (const restockVia of ['product update', 'inventory adjustment', 'cancellation']) {
  test(`restock via ${restockVia} notifies each subscriber once and consumes alerts`, async ({ page }) => {
    await page.goto('/');
    let order: Order | undefined;
    await demoCall(page, '/api/products/prod-chair', 'PUT', { stock: restockVia === 'cancellation' ? 1 : 0 });
    if (restockVia === 'cancellation') {
      order = await demoCall<Order>(page, '/api/orders', 'POST', {
        userId: 'user-customer', buyNow: true, items: [{ productId: 'prod-chair', quantity: 1 }],
      });
    }
    for (const userId of ['user-customer', 'second-shopper']) {
      await demoCall(page, '/api/products/prod-chair/stock-alerts', 'POST', { userId });
    }
    await demoCall(page, '/api/products/prod-chair/stock-alerts', 'POST', { userId: 'user-customer' });
    await demoCall(page, '/api/products/prod-lamp', 'PUT', { stock: 0 });
    await demoCall(page, '/api/products/prod-lamp/stock-alerts', 'POST', { userId: 'user-customer' });
    if (restockVia === 'product update') await demoCall(page, '/api/products/prod-chair', 'PUT', { stock: 10 });
    else if (restockVia === 'inventory adjustment') await demoCall(page, '/api/inventory/prod-chair/adjust', 'POST', { delta: 10 });
    else await demoCall(page, `/api/orders/${order!.id}/cancel`, 'POST');
    await page.reload();
    await demoCall(page, '/api/products/prod-chair', 'PUT', { stock: 11 });
    for (const userId of ['user-customer', 'second-shopper']) {
      const feed = await demoCall<{ items: AppNotification[] }>(page, `/api/notifications?userId=${userId}`);
      const alerts = feed.items.filter(n => n.topic === 'products.back-in-stock');
      expect(alerts).toHaveLength(1);
      expect(alerts[0].reference).toBe('prod-chair');
      expect(alerts[0].body).toContain('Helio Ergonomic Chair');
      expect(await demoCall(page, `/api/products/prod-chair/stock-alerts/${userId}`)).toEqual({ subscribed: false });
    }
    expect(await demoCall(page, '/api/products/prod-lamp/stock-alerts/user-customer')).toEqual({ subscribed: true });
  });
}

test('positive receipts reduce on-order stock without double-counting or going negative', async ({ page }) => {
  await page.goto('/');
  await demoCall(page, '/api/products/prod-chair', 'PUT', { stock: 0 });
  await demoCall(page, '/api/inventory/prod-chair/replenish', 'POST', { quantity: 10 });
  let item = await demoCall<InventoryItem>(page, '/api/inventory/prod-chair/adjust', 'POST', { delta: 4 });
  expect(item.onHand).toBe(4);
  expect(item.onOrder).toBe(6);
  item = await demoCall<InventoryItem>(page, '/api/inventory/prod-chair/adjust', 'POST', { delta: -1 });
  expect(item.onOrder).toBe(6);
  item = await demoCall<InventoryItem>(page, '/api/inventory/prod-chair/adjust', 'POST', { delta: 6 });
  expect(item.onHand).toBe(9);
  expect(item.onOrder).toBe(0);
  item = await demoCall<InventoryItem>(page, '/api/inventory/prod-chair/adjust', 'POST', { delta: 2 });
  expect(item.onOrder).toBe(0);
  await page.reload();
  const inventory = await demoCall<InventoryItem[]>(page, '/api/inventory');
  expect(inventory.find(i => i.productId === 'prod-chair')?.onOrder).toBe(0);
  expect((await demoCall<Product>(page, '/api/products/prod-chair')).stock).toBe(11);
});

test('reset from a newly created order returns to the seeded home page', async ({ page }) => {
  const base = process.env.BASE_PATH ?? '/';
  await page.goto(base);
  await pickUser(page, 'user-customer');
  const order = await demoCall<Order>(page, '/api/orders', 'POST', {
    userId: 'user-customer', buyNow: true, items: [{ productId: 'prod-mug', quantity: 1 }],
  });
  await page.goto(`${base}orders/${order.id}`);
  await expect(page.getByTestId('order-detail-page')).toBeVisible();
  await page.getByTestId('demo-reset').click();
  await expect(page).toHaveURL(`http://localhost:5174${base}`);
  await expect(page.getByTestId('product-grid')).toBeVisible();
  expect(await demoCall<Order[]>(page, '/api/orders')).toHaveLength(3);
});

async function fillCard(page: Page, number = '4242 4242 4242 4242') {
  await page.getByTestId('card-number').fill(number);
  await page.getByTestId('card-holder').fill('Asha Customer');
  await page.getByTestId('card-expiry').fill('12/30');
  await page.getByTestId('card-cvv').fill('123');
}

/** Changes the saved demo data, which the page only reads again on its next load. */
const editState = (page: Page, edit: string) => page.evaluate(source => {
  const key = 'nakshatra_demo_state_v1';
  const state = JSON.parse(localStorage.getItem(key)!);
  new Function('s', source)(state);
  localStorage.setItem(key, JSON.stringify(state));
}, edit);

test('single-currency checkout uses the currency precision for fees and tax', async ({ page }) => {
  await page.goto('/');
  const product = await demoCall<Product>(page, '/api/products/prod-mug');
  const checkout = {
    userId: 'user-customer', items: [{ productId: product.id, quantity: 1 }],
    couponCode: 'WELCOME10', deliverySpeed: 'Expedited', giftWrap: true,
  };
  await demoCall(page, `/api/products/${product.id}`, 'PUT', { ...product, price: 101, currency: 'JPY' });
  for (const currency of [undefined, 'jpy']) {
    const body = { ...checkout, currency };
    const quote = await demoCall<CheckoutQuote>(page, '/api/orders/quote', 'POST', body);
    expect(quote).toMatchObject({ discount: 10, shippingFee: 10, giftWrapFee: 4, tax: 7, total: 112 });
    const order = await demoCall<Order>(page, '/api/orders', 'POST', body);
    expect(order.total).toBe(quote.total);
  }

  await demoCall(page, `/api/products/${product.id}`, 'PUT', { ...product, price: 101, currency: 'XOF' });
  const westAfricanFranc = await demoCall<CheckoutQuote>(page, '/api/orders/quote', 'POST', checkout);
  expect(westAfricanFranc).toMatchObject({ discount: 10, shippingFee: 10, giftWrapFee: 4, tax: 7, total: 112 });

  await demoCall(page, `/api/products/${product.id}`, 'PUT', { ...product, price: 101, currency: 'USD' });
  const dollars = await demoCall<CheckoutQuote>(page, '/api/orders/quote', 'POST', checkout);
  expect(dollars).toMatchObject({ discount: 10.1, shippingFee: 9.99, giftWrapFee: 3.99, tax: 7.27, total: 112.15 });
});

test('a mixed-currency cart is converted, taxed by destination, paid and invoiced', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  const travelCase = await demoCall<Product>(page, '/api/products/prod-case');
  await demoCall(page, '/api/products/prod-case', 'PUT', { ...travelCase, currency: 'EUR' });
  await demoCall(page, '/api/cart/user-customer/items', 'POST', { productId: 'prod-case', quantity: 1 });
  await page.goto('/cart');
  await expect(page.getByTestId('cart-mixed-currencies')).toBeVisible();
  await page.getByTestId('checkout-btn').click();

  // 18.75 + 24 EUR at 0.92 per dollar, with Washington sales tax on the goods.
  await expect(page.getByTestId('checkout-currency')).toHaveValue('USD');
  await expect(page.getByTestId('checkout-subtotal')).toHaveText('$44.84');
  await expect(page.getByTestId('quote-tax-line-sales-tax')).toHaveText('$2.91');
  await expect(page.getByTestId('quote-total')).toHaveText('$47.75');

  // Paid in euros and shipped to Germany, the same cart has German VAT.
  await page.getByTestId('checkout-currency').selectOption('EUR');
  await page.getByTestId('address-option-new').check();
  await page.getByTestId('checkout-address').fill('Asha Customer, Unter den Linden 1, 10117 Berlin');
  await page.getByTestId('checkout-country').fill('Germany');
  await expect(page.getByTestId('checkout-subtotal')).toHaveText('€41.25');
  await expect(page.getByTestId('quote-tax-line-vat')).toHaveText('€7.84');
  await expect(page.getByTestId('quote-total')).toHaveText('€49.09');
  await page.screenshot({ path: ss('demo-checkout-mixed-currency'), fullPage: true, animations: 'disabled' });

  await page.getByTestId('place-order-btn').click();
  await expect(page.getByTestId('checkout-order-total')).toHaveText('€49.09');
  await fillCard(page);
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');
  await expect(page.getByTestId('order-tax-line-vat')).toHaveText('€7.84');

  await page.goto('/billing');
  const invoice = page.locator('[data-testid^="invoice-details-"]').first();
  await invoice.locator('summary').click();
  await expect(invoice).toContainText('VAT 19% (DE)');
  await page.screenshot({ path: ss('demo-invoice-tax'), animations: 'disabled' });
});

test('a gift card is bought, spent in part, refunded and used up', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  await page.goto('/gift-cards');
  await fillCard(page);
  await page.getByTestId('gift-card-buy').click();
  const code = (await page.getByTestId('gift-card-new-code').textContent())!;
  expect(code).toMatch(/^NKGC(-[2-9A-Z]{4}){4}$/);

  // 24.00 + 4.99 delivery + 1.56 tax: more than the card holds.
  await page.goto('/checkout?buyNow=prod-case&qty=1');
  await expect(page.getByTestId('quote-total')).toHaveText('$30.55');
  await page.getByTestId('place-order-btn').click();
  await page.getByTestId('gift-card-input').fill(code);
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toHaveText('$5.55');
  await page.screenshot({ path: ss('demo-checkout-gift-card'), fullPage: true, animations: 'disabled' });
  await fillCard(page);
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');

  // Cancelling puts the gift card's share back on the gift card.
  await page.getByTestId('cancel-order-btn').click();
  await page.getByTestId('cancel-order-confirm').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Cancelled');

  // 18.75 + 4.99 delivery + 1.22 tax: covered, so there is no other payment method to choose.
  await page.goto('/checkout');
  await page.getByTestId('place-order-btn').click();
  await page.getByTestId('gift-card-input').fill(code.toLowerCase().replaceAll('-', ' '));
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toHaveText('$0.00');
  await expect(page.getByTestId('payment-method')).toHaveCount(0);
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');

  await page.goto('/gift-cards');
  await page.getByTestId('gift-card-balance-code').fill(code);
  await page.getByTestId('gift-card-check').click();
  await expect(page.getByTestId('gift-card-balance')).toHaveText('$0.04');
  const ledger = page.getByTestId('gift-card-ledger');
  for (const kind of ['Purchased', 'Refunded']) await expect(ledger.getByText(kind)).toHaveCount(1);
  await expect(ledger.getByText('Spent')).toHaveCount(2);
  await page.screenshot({ path: ss('demo-gift-cards'), fullPage: true, animations: 'disabled' });
});

test('a subscription orders at once, renews when due and pauses when its card is declined', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  await page.goto('/product/prod-mug');
  await page.getByTestId('product-subscribe').click();
  await expect(page.getByTestId('subscribe-price')).toContainText('$17.81 each, 5% off');
  await fillCard(page);
  await page.screenshot({ path: ss('demo-subscribe'), fullPage: true, animations: 'disabled' });
  await page.getByTestId('subscribe-submit').click();
  const status = page.locator('[data-testid^="subscription-status-"]');
  await expect(status).toHaveText('Active');
  const mugOrders = async () => (await demoCall<Order[]>(page, '/api/orders/user/user-customer')).filter(o => o.subscriptionId);
  expect(await mugOrders()).toHaveLength(1);
  expect((await mugOrders())[0]).toMatchObject({ status: 'Paid', discount: 0.94 });

  await editState(page, 's.subscriptions[0].nextBillingAt = "2024-01-01T00:00:00Z"');
  await page.reload();
  await expect(status).toHaveText('Active');
  expect(await mugOrders()).toHaveLength(2);

  await page.locator('[data-testid^="subscription-pause-"]').click();
  await expect(status).toHaveText('Paused');
  await page.locator('[data-testid^="subscription-resume-"]').click();
  await expect(status).toHaveText('Active');
  expect(await mugOrders()).toHaveLength(2);

  await editState(page, 's.subscriptions[0].cardLast4 = "0341"; s.subscriptions[0].nextBillingAt = "2024-01-01T00:00:00Z"');
  await page.reload();
  await expect(status).toHaveText('Paused');
  await expect(page.locator('[data-testid^="subscription-error-"]')).toContainText('declined');
  expect((await mugOrders()).filter(o => o.status === 'Cancelled')).toHaveLength(1);
  await page.screenshot({ path: ss('demo-subscriptions'), fullPage: true, animations: 'disabled' });
  await page.locator('[data-testid^="subscription-cancel-"]').click();
  await expect(status).toHaveText('Cancelled');
});

test('an abandoned checkout is reminded of once, and not after it is paid', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-customer');
  const reminders = async () => (await demoCall<{ items: AppNotification[] }>(page, '/api/notifications?userId=user-customer')).items
    .filter(n => n.topic === 'checkout.abandoned');
  const letTimePass = async () => {
    await editState(page, 's.checkouts.forEach(c => { c.updatedAt = "2024-01-01T00:00:00Z"; })');
    await page.reload();
  };
  await page.goto('/checkout');
  await expect(page.getByTestId('checkout-quote')).toBeVisible();
  await expect.poll(() => page.evaluate(() => JSON.parse(localStorage.getItem('nakshatra_demo_state_v1')!).checkouts.length)).toBe(1);
  expect(await reminders()).toHaveLength(0);

  await page.goto('/notifications');
  await letTimePass();
  await expect(page.getByText('Your checkout is waiting')).toBeVisible();
  await page.screenshot({ path: ss('demo-checkout-reminder'), animations: 'disabled' });
  await letTimePass();
  expect(await reminders()).toHaveLength(1);

  await page.locator('[data-testid^="notification-link-"]').first().click();
  await page.getByTestId('place-order-btn').click();
  await fillCard(page);
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');
  await letTimePass();
  expect(await reminders()).toHaveLength(1);

  // A checkout that is paid before the wait is over is never reminded of.
  await page.goto('/checkout?buyNow=prod-lamp&qty=1');
  await page.getByTestId('place-order-btn').click();
  await fillCard(page);
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');
  await letTimePass();
  expect(await reminders()).toHaveLength(1);
});

test('analytics reports the demo sales for all vendors and for one', async ({ page }) => {
  await page.goto('/');
  await pickUser(page, 'user-admin');
  await page.goto('/analytics');
  await expect(page.getByTestId('analytics-orders')).toHaveText('3');
  // 223.99 + 96.50 + 129.50
  await expect(page.getByTestId('analytics-net-USD')).toHaveText('$449.99');
  await page.screenshot({ path: ss('demo-analytics'), fullPage: true, animations: 'disabled' });
  await page.getByTestId('analytics-vendor').selectOption('vendor-helio');
  await expect(page.getByTestId('analytics-net-USD')).toHaveText('$96.50');
  await page.getByTestId('analytics-vendor').selectOption('');
  await page.getByTestId('analytics-period').selectOption('7');
  await expect(page.getByTestId('analytics-net-USD')).toHaveText('$226.00');
});

test('reset has a contrasting keyboard focus ring even when hovered in either theme', async ({ page }) => {
  await page.goto('/');
  const reset = page.getByTestId('demo-reset');
  await page.keyboard.press('Tab');
  await page.keyboard.press('Tab');
  await expect(reset).toBeFocused();
  for (const theme of ['light', 'dark']) {
    await page.evaluate(theme => { document.documentElement.dataset.theme = theme; }, theme);
    for (const hovered of [false, true]) {
      if (hovered) await reset.hover();
      const colors = await reset.evaluate(button => ({
        focusVisible: button.matches(':focus-visible'),
        outline: getComputedStyle(button).outlineColor,
        background: getComputedStyle(button.parentElement!).backgroundColor,
        style: getComputedStyle(button).outlineStyle,
        width: getComputedStyle(button).outlineWidth,
      }));
      expect(colors.focusVisible).toBe(true);
      expect(colors.outline).toBe('rgb(0, 0, 0)');
      expect(colors.outline).not.toBe(colors.background);
      expect(colors.style).toBe('solid');
      expect(colors.width).toBe('3px');
    }
    await page.screenshot({ path: ss(`demo-reset-focus-${theme}`), animations: 'disabled' });
    await page.mouse.move(0, 0);
  }
});
