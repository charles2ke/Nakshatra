import { test, expect } from '@playwright/test';
import path from 'path';
import {
  mockAllApis, injectCustomerPersona, injectAdminPersona, injectPersona, priceCheckout, CART, INVOICES, NOTIFICATIONS, ORDER,
} from './helpers';

const ss = (name: string) => path.join('e2e', 'screenshots', `${name}.png`);

test.use({ timezoneId: 'UTC' });

const AWAITING = {
  ...ORDER, status: 'AwaitingPayment',
  taxLines: [{ name: 'IGST', jurisdiction: 'IN', rate: 0.18, taxableAmount: 2999, amount: 540 }], taxCountry: 'IN', taxRegion: 'MH',
};

const GIFT_CARD = {
  last4: 'WXYZ', currency: 'INR', initialAmount: 1000, balance: 1000,
  entries: [{ kind: 'Issued', amount: 1000, balanceAfter: 1000, orderId: '', paymentId: 'pay-gc', at: '2024-06-01T10:00:00Z' }],
};

test('a mixed-currency cart is quoted in the chosen currency with its taxes before paying', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const lamp = { productId: 'p5', name: 'Brass Lamp', price: 42, quantity: 1, currency: 'USD' };
  await page.route('**/api/cart/u1', route => route.fulfill({ json: { ...CART, items: [...CART.items, lamp], subtotal: 3041, currency: null } }));
  const requests: { currency?: string; country?: string; region?: string }[] = [];
  await page.route('**/api/orders/quote', route => {
    const body = route.request().postDataJSON();
    requests.push(body);
    const inRupees = body.currency === 'INR';
    return route.fulfill({
      json: {
        ...priceCheckout({ items: CART.items }), currency: body.currency, shippingFee: 0, subtotal: inRupees ? 6527 : 77.7,
        items: inRupees
          ? [CART.items[0], { ...lamp, price: 3528, currency: 'INR', originalPrice: 42, originalCurrency: 'USD', exchangeRate: 84 }]
          : [{ ...CART.items[0], price: 35.7, currency: 'USD', originalPrice: 2999, originalCurrency: 'INR', exchangeRate: 0.011905 }, lamp],
        tax: inRupees ? 1174.86 : 13.99, total: inRupees ? 7701.86 : 91.69,
        taxLines: [{ name: 'CGST', jurisdiction: 'IN', rate: 0.09, taxableAmount: 6527, amount: inRupees ? 587.43 : 7 },
          { name: 'SGST', jurisdiction: 'IN-KA', rate: 0.09, taxableAmount: 6527, amount: inRupees ? 587.43 : 6.99 }],
      },
    });
  });
  await page.goto('/checkout');

  // The first line's currency is the starting point.
  await expect(page.getByTestId('checkout-currency')).toHaveValue('INR');
  await expect(page.getByTestId('checkout-line-p5')).toContainText('Converted from $42.00 each');
  await expect(page.getByTestId('quote-total')).toHaveText('₹7,701.86');

  await page.getByTestId('checkout-currency').selectOption('USD');
  await expect(page.getByTestId('quote-total')).toHaveText('$91.69');
  await expect(page.getByTestId('checkout-line-p1')).toContainText('Converted from ₹2,999.00 each');
  await page.getByTestId('checkout-country').fill('India');
  await page.getByTestId('checkout-region').fill('KA');
  await expect.poll(() => requests.at(-1)).toMatchObject({ currency: 'USD', country: 'India', region: 'KA' });
  await expect(page.getByTestId('checkout-quote')).toHaveAttribute('aria-busy', 'false');
  await expect(page.getByTestId('checkout-quote')).toContainText('SGST 9% (IN-KA)');
  await expect(page.getByTestId('quote-tax-line-cgst')).toHaveText('$7.00');
});

test('checking out a single-currency cart asks for no conversion and tells the cart service it started', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const started = page.waitForRequest(r => r.method() === 'POST' && new URL(r.url()).pathname === '/api/cart/u1/checkout');
  const quoted = page.waitForRequest(r => new URL(r.url()).pathname === '/api/orders/quote');
  await page.goto('/checkout');
  await started;
  expect((await quoted).postDataJSON()).not.toHaveProperty('currency');
  await expect(page.getByTestId('checkout-currency')).toHaveValue('INR');
  await expect(page.getByTestId('quote-total')).toHaveText('₹3,539.00');
});

test('a reminder resumes the unpaid order, and a gift card pays part of it', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const reminder = { ...NOTIFICATIONS.items[0], id: 'n9', title: 'Your checkout is waiting', topic: 'checkout.abandoned', reference: `/checkout?order=${ORDER.id}` };
  await page.route(url => url.pathname === '/api/notifications', route => route.fulfill({ json: { unreadCount: 1, items: [reminder] } }));
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: AWAITING }));
  await page.route('**/api/gift-cards/balance', route => {
    const { code } = route.request().postDataJSON();
    if (code === 'WRONG') return route.fulfill({ status: 404, json: { detail: 'Gift card was not found.' } });
    return route.fulfill({ json: code === 'EURO' ? { ...GIFT_CARD, currency: 'EUR' } : GIFT_CARD });
  });
  await page.goto('/notifications');
  await page.getByTestId('notification-link-n9').click();

  await expect(page.getByTestId('checkout-order-total')).toHaveText('₹3,539.00');
  await expect(page.getByTestId('checkout-order-tax-line-igst')).toHaveText('₹540.00');
  await page.getByTestId('gift-card-input').fill('WRONG');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-error')).toBeVisible();
  await page.getByTestId('gift-card-input').fill('EURO');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-error')).toHaveText('This gift card can only pay for orders in EUR.');
  await page.getByTestId('gift-card-input').fill('NKGC-CODE');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toHaveText('₹2,539.00');

  await page.getByTestId('payment-method').selectOption('UPI');
  const payment = page.waitForRequest(r => r.method() === 'POST' && new URL(r.url()).pathname === '/api/payments');
  await page.getByTestId('pay-btn').click();
  expect((await payment).postDataJSON()).toMatchObject({ orderId: ORDER.id, amount: 3539, method: 'UPI', giftCardCode: 'NKGC-CODE', giftCardAmount: 1000 });
});

test('gift card lookup blocks other lookups and payment, including after a failure', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: AWAITING }));
  let releaseLookup!: () => void;
  const lookupReady = new Promise<void>(resolve => { releaseLookup = resolve; });
  let lookups = 0;
  let payments = 0;
  await page.route('**/api/gift-cards/balance', async route => {
    lookups++;
    if (lookups === 1) {
      await lookupReady;
      return route.fulfill({ status: 404, json: { detail: 'Gift card was not found.' } });
    }
    return route.fulfill({ json: GIFT_CARD });
  });
  await page.route('**/api/payments', route => {
    payments++;
    return route.fulfill({ json: {} });
  });
  await page.goto(`/checkout?order=${ORDER.id}`);
  await page.getByTestId('gift-card-input').fill('WRONG');
  await page.getByTestId('gift-card-input').evaluate(input => {
    const form = input.closest('form')!;
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    (document.querySelector('[data-testid="pay-btn"]') as HTMLButtonElement).click();
  });
  await expect.poll(() => lookups).toBe(1);
  await expect(page.getByTestId('gift-card-input')).toBeDisabled();
  await expect(page.getByTestId('gift-card-apply')).toBeDisabled();
  await expect(page.getByTestId('pay-btn')).toBeDisabled();
  await page.getByTestId('gift-card-input').evaluate(input => {
    input.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
  });
  expect(lookups).toBe(1);
  expect(payments).toBe(0);

  releaseLookup();
  await expect(page.getByTestId('gift-card-error')).toBeVisible();
  await expect(page.getByTestId('pay-btn')).toBeEnabled();
  await page.getByTestId('gift-card-input').fill('NKGC-CODE');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toHaveText('₹2,539.00');
  expect(lookups).toBe(2);
  await page.getByTestId('payment-method').selectOption('UPI');
  const payment = page.waitForRequest(r => r.method() === 'POST' && new URL(r.url()).pathname === '/api/payments');
  await page.getByTestId('pay-btn').click();
  expect((await payment).postDataJSON()).toMatchObject({ giftCardCode: 'NKGC-CODE', giftCardAmount: 1000 });
});

test('payment blocks gift card changes and duplicate submissions until it fails', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: AWAITING }));
  let lookups = 0;
  await page.route('**/api/gift-cards/balance', route => {
    lookups++;
    return route.fulfill({ json: GIFT_CARD });
  });
  let releasePayment!: () => void;
  const paymentReady = new Promise<void>(resolve => { releasePayment = resolve; });
  let payments = 0;
  await page.route('**/api/payments', async route => {
    payments++;
    await paymentReady;
    return route.fulfill({ status: 503, json: { detail: 'Payment failed.' } });
  });
  await page.goto(`/checkout?order=${ORDER.id}`);
  await page.getByTestId('gift-card-input').fill('NKGC-CODE');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toBeVisible();
  await page.getByTestId('payment-method').selectOption('UPI');
  await page.getByTestId('pay-btn').evaluate(button => {
    (button as HTMLButtonElement).click();
    (button as HTMLButtonElement).click();
    (document.querySelector('[data-testid="gift-card-remove"]') as HTMLButtonElement).click();
    document.querySelector('[data-testid="gift-card-input"]')!.closest('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
  });
  await expect.poll(() => payments).toBe(1);
  await expect(page.getByTestId('gift-card-input')).toBeDisabled();
  await expect(page.getByTestId('gift-card-apply')).toBeDisabled();
  await expect(page.getByTestId('gift-card-remove')).toBeDisabled();
  await expect(page.getByTestId('gift-card-due')).toHaveText('₹2,539.00');
  await expect(page.getByTestId('pay-btn')).toBeDisabled();
  await page.getByTestId('gift-card-input').evaluate(input => {
    input.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
  });
  expect(lookups).toBe(1);
  expect(payments).toBe(1);

  releasePayment();
  await expect(page.getByTestId('checkout-error')).toBeVisible();
  await expect(page.getByTestId('gift-card-remove')).toBeEnabled();
  await expect(page.getByTestId('pay-btn')).toBeEnabled();
  await page.getByTestId('gift-card-remove').click();
  await expect(page.getByTestId('gift-card-due')).toHaveCount(0);
});

test('checkout context changes clear a placed order when recovery fails or the shopper changes', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const placedOrder = { ...AWAITING, id: 'checkout-order' };
  await page.route(url => url.pathname === '/api/orders' && url.search === '', route => {
    if (route.request().method() === 'POST') return route.fulfill({ json: placedOrder });
    return route.fulfill({ json: [ORDER] });
  });
  await page.route(url => url.pathname === `/api/orders/${placedOrder.id}`, route => route.fulfill({
    status: 503, json: { error: 'Order lookup failed.' },
  }));
  await page.goto('/checkout');
  await page.getByTestId('checkout-address').fill('12 MG Road, Mumbai');
  await page.getByTestId('place-order-btn').click();
  await expect(page.getByTestId('checkout-order-total')).toHaveText('₹3,539.00');
  await expect(page.getByTestId('pay-btn')).toBeVisible();

  const changeCheckoutUrl = (url: string) => page.evaluate(nextUrl => {
    window.history.pushState(null, '', nextUrl);
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, url);

  await changeCheckoutUrl(`/checkout?order=${placedOrder.id}`);
  await expect(page.getByTestId('checkout-error')).toHaveText('Order lookup failed.');
  await expect(page.getByTestId('pay-btn')).toHaveCount(0);

  await changeCheckoutUrl('/checkout?buyNow=p2&qty=2');
  await expect(page.getByTestId('buy-now-notice')).toBeVisible();
  await expect(page.getByTestId('checkout-line-p2')).toContainText('Gold Necklace × 2');
  await expect(page.getByTestId('checkout-error')).toHaveCount(0);
  await page.getByTestId('checkout-address').fill('Address from previous persona');

  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId('persona-option-u3').click();
  await expect(page.getByTestId('checkout-address')).toHaveValue('');
  await expect(page.getByTestId('buy-now-notice')).toBeVisible();
  await page.screenshot({ path: 'e2e/screenshots/checkout-context-regression.png', fullPage: true });
});

test('a reminder for an order that was paid meanwhile opens the order instead', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto(`/checkout?order=${ORDER.id}`);
  await expect(page).toHaveURL(new RegExp(`/orders/${ORDER.id}$`));
  await expect(page.getByTestId('order-detail-page')).toBeVisible();
});

test('checkout state is reset when the checkout target changes', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: AWAITING }));
  let releaseOrder!: () => void;
  const orderReady = new Promise<void>(resolve => { releaseOrder = resolve; });
  await page.route('**/api/orders/other-order', async route => {
    await orderReady;
    await route.fulfill({ json: { ...AWAITING, id: 'other-order' } });
  });
  await page.route('**/api/orders/missing-order', route => route.fulfill({ status: 404, json: { detail: 'Order not found.' } }));
  await page.route('**/api/gift-cards/balance', route => route.fulfill({ json: GIFT_CARD }));
  await page.goto(`/checkout?order=${ORDER.id}`);
  await page.getByTestId('card-number').fill('4242424242424242');
  await page.getByTestId('gift-card-input').fill('NKGC-CODE');
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toBeVisible();

  const navigate = (url: string) => page.evaluate(target => {
    history.pushState({}, '', target);
    dispatchEvent(new PopStateEvent('popstate'));
  }, url);

  await navigate('/checkout?order=other-order');
  await expect(page.getByTestId('pay-btn')).toHaveCount(0);
  releaseOrder();
  await expect(page.getByTestId('checkout-payment-step')).toBeVisible();
  await expect(page.getByTestId('card-number')).toHaveValue('');
  await expect(page.getByTestId('gift-card-input')).toHaveValue('');
  await expect(page.getByTestId('gift-card-due')).toHaveCount(0);
  await navigate('/checkout?order=missing-order');
  await expect(page.getByTestId('checkout-error')).toBeVisible();
  await expect(page.getByTestId('pay-btn')).toHaveCount(0);
  await navigate('/checkout?buyNow=p3&qty=2');
  await expect(page.getByTestId('buy-now-notice')).toBeVisible();
  await expect(page.getByTestId('checkout-line-p3')).toContainText('× 2');
  await navigate('/checkout');
  await expect(page.getByTestId('checkout-line-p1')).toBeVisible();
  await expect(page.getByTestId('buy-now-notice')).toHaveCount(0);
});

test('switching persona clears checkout payment details', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let owner = 'u1';
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: { ...AWAITING, userId: owner } }));
  await page.goto(`/checkout?order=${ORDER.id}`);
  await page.getByTestId('card-number').fill('4242424242424242');
  owner = 'u3';
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId('persona-option-u3').click();
  await expect(page.getByTestId('checkout-payment-step')).toBeVisible();
  await expect(page.getByTestId('card-number')).toHaveValue('');
});

test('an invoice lists its itemised taxes', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const lines = [{ description: 'Silk Saree x 1', amount: 2999 }, { description: 'IGST 18% (IN)', amount: 540 }];
  await page.route(url => url.pathname === '/api/billing/invoices', route => route.fulfill({ json: [{ ...INVOICES[0], lines }] }));
  await page.goto('/billing');
  const details = page.getByTestId(`invoice-details-${INVOICES[0].id}`);
  await details.locator('summary').click();
  await expect(details.getByText('IGST 18% (IN)')).toBeVisible();
  await expect(details.getByText('₹540.00')).toBeVisible();
});

const REPORT = {
  from: '2024-06-01', to: '2024-06-02', vendorId: null, orders: 5, paidOrders: 4, shoppers: 8, buyers: 3, conversionRate: 0.375,
  deliveredOrders: 4, returnedOrders: 1, returnRate: 0.25,
  sales: [{ currency: 'INR', orders: 4, gross: 12000, refunded: 3000, net: 9000, averageOrderValue: 3000, daily: [{ date: '2024-06-01', amount: 9000 }, { date: '2024-06-02', amount: 3000 }] }],
  topProducts: [{ productId: 'p1', name: 'Silk Saree', currency: 'INR', units: 3, amount: 9000 }],
};

test('analytics shows an admin every vendor and filters by vendor and period', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.route('**/api/vendors', route => route.fulfill({ json: [{ id: 'v1', name: 'Test Vendor' }, { id: 'v2', name: 'Other Vendor' }] }));
  const queries: URLSearchParams[] = [];
  await page.route(url => url.pathname === '/api/analytics/report', route => {
    queries.push(new URL(route.request().url()).searchParams);
    return route.fulfill({ json: REPORT });
  });
  await page.goto('/analytics');
  await expect(page.getByTestId('analytics-orders')).toHaveText('4');
  await expect(page.getByTestId('analytics-conversion')).toHaveText('37.5%');
  await expect(page.getByTestId('analytics-returns')).toHaveText('25%');
  await expect(page.getByTestId('analytics-net-INR')).toHaveText('₹9,000.00');
  await expect(page.getByTestId('analytics-top-products')).toContainText('Silk Saree');
  expect(queries[0].has('vendorId')).toBe(false);

  await page.getByTestId('analytics-vendor').selectOption('v2');
  await page.getByTestId('analytics-period').selectOption('7');
  await expect.poll(() => {
    const last = queries.at(-1)!;
    return [last.get('vendorId'), (Date.parse(last.get('to')!) - Date.parse(last.get('from')!)) / 86_400_000];
  }).toEqual(['v2', 6]);
});

test('analytics starts a vendor on one vendor and is closed to customers', async ({ page }) => {
  await mockAllApis(page);
  await injectPersona(page, { id: 'u2', name: 'Bob Vendor', persona: 'Vendor' });
  await page.route('**/api/vendors', route => route.fulfill({ json: [{ id: 'v1', name: 'Test Vendor' }] }));
  await page.route(url => url.pathname === '/api/analytics/report', route => route.fulfill({ json: REPORT }));
  await page.goto('/analytics');
  await expect(page.getByTestId('analytics-orders')).toHaveText('4');
  await expect(page.getByTestId('analytics-vendor')).toHaveValue('v1');
  await expect(page.getByTestId('analytics-vendor').locator('option')).toHaveCount(1);

  await injectCustomerPersona(page);
  await page.goto('/analytics');
  await expect(page.getByTestId('analytics-page')).toHaveCount(0);
});

test('subscription polling retries a failed refresh until the pending charge settles', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = {
    id: 's1', userId: 'u1', productId: 'p1', productName: 'Silk Saree', quantity: 1, interval: 'Monthly', status: 'Active', discountPercent: 5,
    shippingAddress: 'x', nextBillingAt: '2024-07-01T10:00:00Z', createdAt: '2024-06-01T10:00:00Z', pendingOrderId: 'o1', lastOrderId: '', lastError: '',
  };
  let phase: 'initial' | 'fail' | 'pending' | 'settled' = 'initial';
  let refreshes = 0;
  await page.route('**/api/subscriptions/user/u1', route => {
    if (phase === 'initial') return route.fulfill({ json: [pending] });
    refreshes++;
    if (phase === 'fail') {
      phase = 'pending';
      return route.fulfill({ status: 503, json: { error: 'Temporarily unavailable' } });
    }
    if (phase === 'pending') {
      phase = 'settled';
      return route.fulfill({ json: [pending] });
    }
    return route.fulfill({ json: [{ ...pending, status: 'Paused', pendingOrderId: '', lastError: 'Charge failed' }] });
  });
  await page.goto('/subscriptions');
  await expect(page.getByTestId('subscription-status-s1')).toHaveText('Active');
  phase = 'fail';
  await expect(page.getByTestId('subscription-status-s1')).toHaveText('Paused', { timeout: 20_000 });
  await expect(page.getByTestId('subscription-error-s1')).toHaveText('Charge failed');
  expect(refreshes).toBe(3);
  await page.waitForTimeout(5_500);
  expect(refreshes).toBe(3);
});

test('the gift card, subscription and analytics pages fit a phone', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.route(url => url.pathname === '/api/analytics/report', route => route.fulfill({ json: REPORT }));
  await page.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [{ ...GIFT_CARD, id: 'gc1', purchaserUserId: 'u3', createdAt: '2024-06-01T10:00:00Z' }] }));
  await page.route('**/api/subscriptions/user/**', route => route.fulfill({
    json: [{
      id: 's1', userId: 'u3', productId: 'p1', productName: 'Silk Saree', quantity: 1, interval: 'Monthly', status: 'Active', discountPercent: 5,
      shippingAddress: 'x', nextBillingAt: '2024-07-01T10:00:00Z', createdAt: '2024-06-01T10:00:00Z', pendingOrderId: '', lastOrderId: 'o1', lastError: '',
    }],
  }));
  await page.setViewportSize({ width: 375, height: 800 });
  for (const [route, ready] of [['/analytics', 'analytics-orders'], ['/gift-cards', 'gift-card-gc1'], ['/subscriptions', 'subscription-s1']]) {
    await page.goto(route);
    await expect(page.getByTestId(ready)).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth), `${route} scrolls sideways`).toBeLessThanOrEqual(0);
    await page.screenshot({ path: ss(`mobile${route.replace('/', '-')}`), fullPage: true, animations: 'disabled' });
  }
});
