import { test, expect, type Page } from '@playwright/test';
import path from 'path';

// Runs against the dev server started with VITE_DEMO_MODE=true (the "demo" project in playwright.config.ts),
// the way the GitHub Pages site is built: nothing is mocked here and no backend is running.
const ss = (name: string) => path.join('e2e', 'screenshots', `${name}.png`);

async function pickUser(page: Page, userId: string) {
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId(`persona-option-${userId}`).click();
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
