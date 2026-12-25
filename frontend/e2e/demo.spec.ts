import { test, expect, type Page } from '@playwright/test';
import path from 'path';
import type { AppNotification, InventoryItem, Invoice, Order, Payment, Product, SupplyChainTrace, WishList } from '../src/api/client';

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
