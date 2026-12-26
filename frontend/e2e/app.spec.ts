import { test, expect, type Page } from '@playwright/test';
import { mockAllApis, injectPersona, injectCustomerPersona, injectAdminPersona, injectFulfillmentPersona, setPersonaAndReload, CART, NOTIFICATIONS, ORDER, PRODUCTS, SHIPMENTS, USERS } from './helpers';
import fs from 'fs';
import path from 'path';

const ss = (name: string) => path.join('e2e', 'screenshots', `${name}.png`);

// The Customer nav, with its cart and unread badges, has to stay on one line at 1280 px.
// The language switcher shows a flag; picking a language opens its menu and clicks that language.
async function pickLanguage(page: Page, code: string) {
  await page.getByTestId('lang-switcher-btn').click();
  await page.getByTestId(`lang-option-${code}`).click();
}

async function expectNavOnOneLine(page: Page) {
  await expect(page.locator('[data-testid="nav-cart-badge"]')).toBeVisible();
  await expect(page.locator('[data-testid="nav-notifications-badge"]')).toBeVisible();
  const rows = await page.locator('[data-testid="main-nav"] > .nav-item')
    .evaluateAll(items => new Set(items.map(item => Math.round(item.getBoundingClientRect().top))).size);
  expect(rows).toBe(1);
}

test('home page renders product grid and search', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.waitForSelector('[data-testid="home-page"]');
  await expect(page.locator('[data-testid="home-search-input"]')).toBeVisible();
  await expect(page.locator('[data-testid="product-grid"]')).toBeVisible();
  const cards = page.locator('[data-testid^="product-card-"]');
  await expect(cards).toHaveCount(2);
  await expect.poll(() => cards.first().locator('img').evaluate(img => img.naturalWidth)).toBeGreaterThan(0);
  await page.screenshot({ path: ss('home-page'), animations: 'disabled' });
});

test('mobile storefront keeps navigation, menus and search within reach', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.setViewportSize({ width: 320, height: 720 });
  await page.goto('/');
  await expect(page.getByTestId('product-grid')).toBeVisible();
  for (const width of [320, 540, 390]) {
    await page.setViewportSize({ width, height: 844 });
    await page.getByTestId('persona-switcher-btn').click();
    await expect(page.getByTestId('persona-dropdown')).toBeInViewport({ ratio: 1 });
    await page.keyboard.press('Escape');
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    await expect(page.getByTestId('home-search-btn')).toBeInViewport({ ratio: 1 });
  }
  const links = page.getByTestId('main-nav').getByRole('link');
  for (const link of await links.all()) {
    const box = await link.boundingBox();
    expect(box?.width).toBeGreaterThanOrEqual(44);
    expect(box?.height).toBeGreaterThanOrEqual(44);
  }
  await page.mouse.move(0, 0);
  await page.getByTestId('persona-switcher-btn').blur();
  await page.screenshot({ path: ss('home-mobile'), animations: 'disabled' });
});

test('storefront entrances respect reduced motion', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.emulateMedia({ reducedMotion: 'no-preference' });
  await page.goto('/');
  const grid = page.getByTestId('product-grid');
  const artworkAnimation = () => page.locator('.shop-hero').evaluate(el => getComputedStyle(el, '::before').animationName);
  await expect(grid).not.toHaveCSS('animation-name', 'none');
  expect(await artworkAnimation()).not.toBe('none');
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await expect(grid).toHaveCSS('animation-name', 'none');
  expect(await artworkAnimation()).toBe('none');
});

test('home search shows results', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.fill('[data-testid="home-search-input"]', 'Silk');
  await page.click('[data-testid="home-search-btn"]');
  await expect(page.locator('[data-testid="product-grid"]')).toBeVisible();
  await page.screenshot({ path: ss('home-search') });
});

test('add to cart shows recommendations', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.waitForSelector('[data-testid^="add-to-cart-"]');
  await page.click('[data-testid="add-to-cart-p1"]');
  await expect(page.locator('[data-testid="recommendation-strip"]')).toBeVisible();
  // Adding opens the mini-cart; close it so the screenshot shows the recommendations.
  await page.getByTestId('mini-cart-close').click();
  await expect(page.getByTestId('mini-cart')).toBeHidden();
  await page.screenshot({ path: ss('add-to-cart-recs') });
});

test('search page renders with filters', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/search');
  await expect(page.locator('[data-testid="search-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="search-filters"]')).toBeVisible();
  await expect(page.locator('[data-testid="search-results"]')).toBeVisible();
  await page.screenshot({ path: ss('search-page') });
});

test('checkout and payment flow', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/checkout');
  await expect(page.locator('[data-testid="checkout-page"]')).toBeVisible();
  await page.fill('[data-testid="checkout-address"]', '123 Main St, Mumbai');
  await page.screenshot({ path: ss('checkout-address') });
  await page.click('[data-testid="place-order-btn"]');
  await expect(page.locator('[data-testid="checkout-payment-step"]')).toBeVisible();
  // The order total includes tax, so that (not the cart subtotal) is what gets charged.
  await expect(page.locator('[data-testid="checkout-order-total"]')).toContainText('3,539');
  await page.fill('[data-testid="card-number"]', '4111111111111111');
  await page.fill('[data-testid="card-holder"]', 'Alice Kumar');
  await page.fill('[data-testid="card-expiry"]', '12/26');
  await page.fill('[data-testid="card-cvv"]', '123');
  await page.screenshot({ path: ss('checkout-payment') });
  const payment = page.waitForRequest(r => r.url().endsWith('/api/payments') && r.method() === 'POST');
  await page.click('[data-testid="pay-btn"]');
  expect((await payment).postDataJSON()).toMatchObject({ orderId: ORDER.id, amount: ORDER.total, currency: ORDER.currency });
  await page.waitForURL(/\/orders\//);
  await page.screenshot({ path: ss('order-after-payment') });
});

test('order status page shows timeline', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto(`/orders/${ORDER.id}`);
  await expect(page.locator('[data-testid="order-detail-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="order-timeline"]')).toBeVisible();
  await expect(page.locator('[data-testid="timeline-item-0"]')).toBeVisible();
  await page.screenshot({ path: ss('order-status-timeline') });
});

test('orders list page', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/orders');
  await expect(page.locator('[data-testid="orders-page"]')).toBeVisible();
  await page.screenshot({ path: ss('orders-list') });
});

test('persona switching changes nav', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await expect(page.locator('[data-testid="nav-cart"]')).toBeVisible();
  await expect(page.locator('[data-testid="nav-fulfillment"]')).not.toBeVisible();
  await page.screenshot({ path: ss('persona-customer-nav') });

  await setPersonaAndReload(page, { id: 'u4', name: 'Dave Fulfillment', persona: 'FulfillmentAgent' });
  await expect(page.locator('[data-testid="nav-fulfillment"]')).toBeVisible();
  await expect(page.locator('[data-testid="nav-cart"]')).not.toBeVisible();
  await page.screenshot({ path: ss('persona-fulfillment-nav') });
});

test('setup products CRUD form renders', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.goto('/setup/products');
  await expect(page.locator('[data-testid="setup-products-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="product-form"]')).toBeVisible();
  await expect(page.locator('[data-testid="products-table"]')).toBeVisible();
  await page.fill('[data-testid="product-form-name"]', 'Test Product');
  await page.fill('[data-testid="product-form-category"]', 'Clothing');
  await page.fill('[data-testid="product-form-price"]', '999');
  await page.screenshot({ path: ss('setup-products') });
});

test('admins price products in a chosen currency and confirm before deleting', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.goto('/setup/products');
  await expect(page.getByTestId('product-price-p1')).toHaveText('₹2,999.00');
  await expect(page.getByTestId('product-form-currency')).toHaveValue('USD');
  await page.getByTestId('product-form-name').fill('Brass Lamp');
  await page.getByTestId('product-form-price').fill('42');
  await page.getByTestId('product-form-currency').selectOption('EUR');
  const created = page.waitForRequest(r => r.method() === 'POST' && new URL(r.url()).pathname === '/api/products');
  await page.getByTestId('product-form-submit').click();
  expect((await created).postDataJSON()).toMatchObject({ name: 'Brass Lamp', price: 42, currency: 'EUR' });
  await expect(page.getByTestId('product-form-currency')).toHaveValue('USD');

  const deletes: string[] = [];
  page.on('request', r => { if (r.method() === 'DELETE') deletes.push(new URL(r.url()).pathname); });
  await page.getByTestId('delete-product-p2').click();
  await expect(page.getByTestId('delete-product-p2-panel')).toContainText('Delete "Gold Necklace" from the catalog?');
  await expect(page.getByTestId('delete-product-p2-keep')).toBeFocused();
  await page.screenshot({ path: ss('setup-products-delete-confirm') });
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('delete-product-p2-panel')).toHaveCount(0);
  await expect(page.getByTestId('delete-product-p2')).toBeFocused();
  expect(deletes).toEqual([]);

  await page.getByTestId('delete-product-p2').click();
  await page.getByTestId('delete-product-p2-confirm').click();
  await expect(page.getByTestId('delete-product-p2-panel')).toHaveCount(0);
  expect(deletes).toEqual(['/api/products/p2']);
});

test('product edits are disabled while deletion is pending', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  await page.route('**/api/products/p1', async route => {
    if (route.request().method() !== 'DELETE') return route.fallback();
    await pending;
    await route.fulfill({ status: 204 });
  });
  await page.goto('/setup/products');
  await page.getByTestId('edit-product-p1').click();
  await page.getByTestId('delete-product-p1').click();
  await page.getByTestId('delete-product-p1-confirm').click();
  await expect(page.getByTestId('edit-product-p2')).toBeDisabled();
  await expect(page.getByTestId('product-form-name')).toBeDisabled();
  await expect(page.getByTestId('product-form-currency')).toBeDisabled();
  await expect(page.getByTestId('product-form-submit')).toBeDisabled();
  release();
  await expect(page.getByTestId('edit-product-p2')).toBeEnabled();
  await page.getByTestId('edit-product-p2').click();
  await expect(page.getByTestId('product-form-name')).toHaveValue('Gold Necklace');
});

test('fulfillment page shows shipments board', async ({ page }) => {
  await mockAllApis(page);
  await injectFulfillmentPersona(page);
  await page.goto('/fulfillment');
  await expect(page.locator('[data-testid="fulfillment-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="shipments-list"]')).toBeVisible();
  await page.screenshot({ path: ss('fulfillment-board') });
});

test('persona switcher dropdown works', async ({ page }) => {
  await mockAllApis(page);
  await page.goto('/');
  await page.click('[data-testid="persona-switcher-btn"]');
  await expect(page.locator('[data-testid="persona-dropdown"]')).toBeVisible();
  await page.screenshot({ path: ss('persona-switcher') });
});

test('access restricted for wrong persona', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/fulfillment');
  await expect(page.locator('[data-testid="access-restricted"]')).toBeVisible();
  await page.screenshot({ path: ss('access-restricted') });
});

test('switching to Spanish updates visible nav text', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  // Inject Spanish locale before page load
  await page.addInitScript(() => { localStorage.setItem('nakshatra_locale', 'es'); });
  await page.goto('/');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Tienda Nakshatra');
  await expect(page.locator('[data-testid="nav-home"]')).toHaveAccessibleName('Inicio');
  await expect(page.locator('[data-testid="nav-cart"]')).toHaveAccessibleName('Carrito');
  await expect(page.locator('[data-testid="nav-wishlist"]')).toHaveAccessibleName('Lista de deseos');
  await expect(page.locator('[data-testid="nav-addresses"]')).toHaveAccessibleName('Direcciones');
  await expectNavOnOneLine(page);
  await page.screenshot({ path: 'e2e/screenshots/locale-es.png' });
});

test('switching to Hindi updates visible text', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.addInitScript(() => { localStorage.setItem('nakshatra_locale', 'hi'); });
  await page.goto('/');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('नक्षत्र शॉप');
  await expect(page.locator('[data-testid="nav-home"]')).toHaveAccessibleName('मुख्य पृष्ठ');
  await expect(page.locator('[data-testid="nav-wishlist"]')).toHaveAccessibleName('विश लिस्ट');
  await expect(page.locator('[data-testid="nav-addresses"]')).toHaveAccessibleName('पते');
  await page.screenshot({ path: 'e2e/screenshots/locale-hi.png' });
});

test('lang switcher dropdown changes locale live', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  // Default en
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Nakshatra Shop');
  // Switch to Spanish via select
  await pickLanguage(page, 'es');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Tienda Nakshatra');
  await page.screenshot({ path: 'e2e/screenshots/locale-switcher-es.png' });
});

test('nav tabs are icons named by their translated label', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  const cart = page.getByTestId('nav-cart');
  await expect(cart.locator('.nav-icon')).toHaveText('🛒');
  await expect(cart.locator('.nav-icon')).toHaveAttribute('aria-hidden', 'true');
  await expect(cart).toHaveAccessibleName('Cart');
  await expect(cart).toHaveAttribute('title', 'Cart');
  await expect(page.getByRole('link', { name: 'Wish List' })).toHaveAttribute('href', '/wishlist');
  await page.screenshot({ path: ss('nav-icons') });
});

test('language switcher shows flags and a menu of flags with language names', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  const button = page.getByTestId('lang-switcher-btn');
  await expect(button.getByTestId('lang-flag-en')).toBeVisible();
  await expect(button).toHaveAccessibleName('Language: English');
  await expect(button).toHaveAttribute('aria-expanded', 'false');
  await button.click();
  await expect(button).toHaveAttribute('aria-expanded', 'true');
  const menu = page.getByTestId('lang-menu');
  await expect(menu.locator('.lang-option')).toHaveCount(9);
  await expect(page.getByTestId('lang-option-en')).toHaveAttribute('aria-current', 'true');
  await expect(page.getByTestId('lang-option-fr')).toHaveAccessibleName('Français');
  await expect(page.getByTestId('lang-option-fr').getByTestId('lang-flag-fr')).toBeVisible();
  await page.screenshot({ path: ss('lang-flag-menu') });
  // Escape closes the menu and gives focus back to the flag.
  await page.keyboard.press('Escape');
  await expect(menu).toBeHidden();
  await expect(button).toBeFocused();
  await pickLanguage(page, 'fr');
  await expect(page.getByTestId('home-title')).toHaveText('Boutique Nakshatra');
  await expect(button.getByTestId('lang-flag-fr')).toBeVisible();
  await expect(button).toHaveAccessibleName('Langue: Français');
  await expect(menu).toBeHidden();
  await page.screenshot({ path: ss('lang-flag-fr') });
});

test('language menu stays within the viewport when the header wraps', async ({ page }, testInfo) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.getByTestId('lang-switcher-btn').click();
  for (const width of [160, 200, 220, 240, 260, 280, 300, 320, 375, 480, 640, 641, 1280]) {
    await page.setViewportSize({ width, height: 800 });
    const menu = page.getByTestId('lang-menu');
    await expect.poll(async () => {
      const box = await menu.boundingBox();
      return box !== null && box.x >= 0 && box.x + box.width <= width;
    }).toBe(true);
    if (width === 200) await page.screenshot({ path: testInfo.outputPath('language-menu-mobile.png') });
  }
  await page.getByTestId('lang-option-fr').click();
  await expect(page.getByTestId('lang-menu')).toBeHidden();
  await expect(page.getByTestId('home-title')).toHaveText('Boutique Nakshatra');
  await page.setViewportSize({ width: 200, height: 800 });
  await page.getByTestId('lang-switcher-btn').click();
  const box = await page.getByTestId('lang-menu').boundingBox();
  expect(box).not.toBeNull();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(200);
});

const MORE_LOCALES = [
  { code: 'bn', language: 'Bengali', title: 'নক্ষত্র শপ', cart: 'কার্ট' },
  { code: 'de', language: 'German', title: 'Nakshatra-Shop', cart: 'Warenkorb' },
  { code: 'fr', language: 'French', title: 'Boutique Nakshatra', cart: 'Panier' },
  { code: 'ga', language: 'Irish', title: 'Siopa Nakshatra', cart: 'Cairt' },
  { code: 'it', language: 'Italian', title: 'Negozio Nakshatra', cart: 'Carrello' },
  { code: 'zh', language: 'Simplified Chinese', title: 'Nakshatra 商城', cart: '购物车' },
];

for (const { code, language, title, cart } of MORE_LOCALES) {
  test(`switching to ${language} translates the page, keeps Latin digits and fits the nav on one line`, async ({ page }) => {
    await mockAllApis(page);
    await injectCustomerPersona(page);
    await page.goto('/');
    await pickLanguage(page, code);
    await expect(page.locator('html')).toHaveAttribute('lang', code);
    await expect(page.locator('[data-testid="home-title"]')).toHaveText(title);
    await expect(page.locator('[data-testid="nav-cart"]')).toHaveAccessibleName(cart);
    // Intl would write Bengali prices in Bengali digits; every locale prints Latin ones.
    await expect(page.locator('[data-testid="card-price-p1"]')).toContainText(/2\D?999/);
    await expectNavOnOneLine(page);
    await page.screenshot({ path: ss(`locale-${code}`) });
  });
}

test('Irish dates keep the day-month order where the browser has no Irish locale data', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.addInitScript(() => { localStorage.setItem('nakshatra_locale', 'ga'); });
  await page.route('**/api/orders/user/**', route => route.fulfill({
    json: [{ ...ORDER, estimatedDelivery: '2024-06-06T00:00:00Z' }],
  }));
  await page.goto('/orders');
  // Chromium would otherwise print the US "Jun 6, 2024"; Irish English gives "6 Jun 2024".
  await expect(page.getByTestId(`order-eta-${ORDER.id}`)).toContainText(/\b6 \S+ 2024/);
});

test('a catalog other than English downloads only when its language is picked', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const fetched = new Set<string>();
  page.on('request', request => {
    const match = request.url().match(/\/locales\/(\w+)\.json/);
    if (match && match[1] !== 'en') fetched.add(match[1]);
  });
  await page.goto('/');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Nakshatra Shop');
  expect([...fetched]).toEqual([]);
  await pickLanguage(page, 'it');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Negozio Nakshatra');
  expect([...fetched]).toEqual(['it']);
});

test('a language whose catalog fails to download leaves the page in English', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(/\/locales\/de\.json/, route => route.abort());
  await page.addInitScript(() => { localStorage.setItem('nakshatra_locale', 'de'); });
  await page.goto('/');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Nakshatra Shop');
  await expect(page.getByTestId('lang-switcher-btn')).toHaveAccessibleName('Language: English');
  // Picking it again fails the same way, and the switcher goes back to the language on screen.
  await pickLanguage(page, 'de');
  await expect(page.getByTestId('lang-switcher-btn')).toHaveAccessibleName('Language: English');
  await expect(page.locator('[data-testid="home-title"]')).toHaveText('Nakshatra Shop');
});

test('every catalog has the keys and placeholders of the English one', () => {
  const dir = path.join('src', 'i18n', 'locales');
  const read = (file: string): Record<string, string> => JSON.parse(fs.readFileSync(path.join(dir, file), 'utf8'));
  const placeholders = (text: string) => (text.match(/\{\w+\}/g) ?? []).sort();
  const en = read('en.json');
  for (const file of fs.readdirSync(dir).filter(f => f.endsWith('.json') && f !== 'en.json')) {
    const catalog = read(file);
    expect(Object.keys(en).filter(key => !(key in catalog)), `keys missing from ${file}`).toEqual([]);
    expect(Object.keys(catalog).filter(key => !(key in en)), `keys in ${file} that en.json lacks`).toEqual([]);
    for (const [key, text] of Object.entries(en)) {
      expect(placeholders(catalog[key]), `placeholders of ${key} in ${file}`).toEqual(placeholders(text));
    }
  }
});

test('inventory page shows stock positions and reorder suggestions', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.goto('/inventory');
  await expect(page.locator('[data-testid="inventory-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="inventory-table"]')).toBeVisible();
  await expect(page.locator('[data-testid="inventory-row-p1"]')).toBeVisible();
  await expect(page.locator('[data-testid="reorder-qty-p2"]')).toHaveText('60');
  await page.screenshot({ path: ss('inventory-page') });
});

test('inventory forecast panel opens for a product', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.goto('/inventory');
  await page.click('[data-testid="forecast-p2"]');
  await expect(page.locator('[data-testid="forecast-panel"]')).toBeVisible();
  await expect(page.locator('[data-testid="forecast-eoq"]')).toHaveText('55');
  await page.screenshot({ path: ss('inventory-forecast') });
});

test('raising a replenishment updates the on-order position', async ({ page }) => {
  await mockAllApis(page);
  await injectAdminPersona(page);
  await page.goto('/inventory');
  await page.click('[data-testid="replenish-p2"]');
  await expect(page.locator('[data-testid="on-order-p2"]')).toHaveText('60');
  await expect(page.locator('[data-testid="inventory-message"]')).toBeVisible();
  await page.screenshot({ path: ss('inventory-replenish') });
});

test('notifications page lists the feed and marks one read', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/notifications');
  await expect(page.locator('[data-testid="notifications-page"]')).toBeVisible();
  await expect(page.locator('[data-testid="notifications-unread-count"]')).toContainText('2');
  await expect(page.locator('[data-testid="notification-n1"]')).toBeVisible();
  await page.click('[data-testid="notification-read-n1"]');
  await expect(page.locator('[data-testid="notification-read-n1"]')).toHaveCount(0);
  await page.screenshot({ path: ss('notifications-page') });
});

test('late notification loads do not overwrite the active persona', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let releaseCustomerResponse!: () => void;
  let finishCustomerResponse!: () => void;
  let announceCustomerRequest!: () => void;
  const waitForCustomerResponse = new Promise<void>(resolve => { releaseCustomerResponse = resolve; });
  const customerResponseFinished = new Promise<void>(resolve => { finishCustomerResponse = resolve; });
  const customerRequestArrived = new Promise<void>(resolve => { announceCustomerRequest = resolve; });

  await page.route(url =>
    url.pathname === '/api/notifications' &&
    url.searchParams.get('userId') === 'u1' &&
    url.searchParams.get('unreadOnly') === 'false',
  async route => {
    announceCustomerRequest();
    await waitForCustomerResponse;
    await route.fulfill({ json: { unreadCount: 2, items: NOTIFICATIONS.items } });
    finishCustomerResponse();
  });
  await page.route(url => url.pathname === '/api/notifications' && url.searchParams.get('userId') === 'u3', route =>
    route.fulfill({ json: { unreadCount: 7, items: [] } }));

  await page.goto('/notifications');
  await customerRequestArrived;
  await page.click('[data-testid="persona-switcher-btn"]');
  await page.click('[data-testid="persona-option-u3"]');
  await expect(page.locator('[data-testid="notifications-unread-count"]')).toContainText('7');
  await expect(page.locator('[data-testid="nav-notifications-badge"]')).toHaveText('7');

  releaseCustomerResponse();
  await customerResponseFinished;
  await expect(page.locator('[data-testid="notifications-unread-count"]')).toContainText('7');
  await expect(page.locator('[data-testid="nav-notifications-badge"]')).toHaveText('7');
  await page.screenshot({ path: ss('notifications-persona-switch') });
});

test('mark-all reload does not run for a persona that is no longer active', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let releaseMarkAll!: () => void;
  let announceMarkAll!: () => void;
  let finishMarkAll!: () => void;
  const waitForMarkAll = new Promise<void>(resolve => { releaseMarkAll = resolve; });
  const markAllFinished = new Promise<void>(resolve => { finishMarkAll = resolve; });
  const markAllStarted = new Promise<void>(resolve => { announceMarkAll = resolve; });
  let customerNotificationLoads = 0;

  await page.route(url => url.pathname === '/api/notifications' && url.searchParams.get('userId') === 'u1', route => {
    customerNotificationLoads++;
    return route.fulfill({ json: NOTIFICATIONS });
  });
  await page.route('**/api/notifications/read-all', async route => {
    announceMarkAll();
    await waitForMarkAll;
    await route.fulfill({ json: { updated: 3 } });
    finishMarkAll();
  });
  await page.route(url => url.pathname === '/api/notifications' && url.searchParams.get('userId') === 'u3', route =>
    route.fulfill({ json: { unreadCount: 7, items: [] } }));

  await page.goto('/notifications');
  await page.click('[data-testid="notifications-read-all"]');
  await markAllStarted;
  const customerLoadsBeforeSwitch = customerNotificationLoads;
  await page.click('[data-testid="persona-switcher-btn"]');
  await page.click('[data-testid="persona-option-u3"]');
  await expect(page.locator('[data-testid="notifications-unread-count"]')).toContainText('7');

  releaseMarkAll();
  await markAllFinished;
  await expect(page.locator('[data-testid="notifications-unread-count"]')).toContainText('7');
  expect(customerNotificationLoads).toBe(customerLoadsBeforeSwitch);
  await page.screenshot({ path: ss('notifications-mark-all-persona-switch') });
});

test('order detail shows the supply chain trace', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto(`/orders/${ORDER.id}`);
  await expect(page.locator('[data-testid="supplychain-trace"]')).toBeVisible();
  await expect(page.locator('[data-testid="trace-current-stage"]')).toHaveText('InTransit');
  await expect(page.locator('[data-testid="trace-event-3"]')).toBeVisible();
  await page.screenshot({ path: ss('supplychain-trace') });
});

test('inventory is restricted for the customer persona', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/inventory');
  await expect(page.locator('[data-testid="access-restricted"]')).toBeVisible();
});

test('product page lists reviews with an average rating', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/product/p1');
  await expect(page.locator('[data-testid="reviews-section"]')).toBeVisible();
  await expect(page.locator('[data-testid="reviews-list"] li')).toHaveCount(2);
  await expect(page.locator('[data-testid="reviews-average"]')).toContainText('4.5');
  await page.screenshot({ path: ss('product-reviews') });
});

test('customer can submit a product review', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/product/p1');
  await page.selectOption('[data-testid="review-rating"]', '4');
  await page.fill('[data-testid="review-title"]', 'Great buy');
  await page.fill('[data-testid="review-body"]', 'Arrived quickly and looks great.');
  await page.click('[data-testid="review-submit"]');
  await expect(page.locator('.toast')).toBeVisible();
  await page.screenshot({ path: ss('product-review-submitted') });
});

test('cart quantity can be increased and decreased', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/cart');
  await expect(page.locator('[data-testid="qty-p1"]')).toHaveText('1');
  await expect(page.locator('[data-testid="qty-decrease-p1"]')).toBeDisabled();
  await page.click('[data-testid="qty-increase-p1"]');
  await expect(page.locator('[data-testid="qty-p1"]')).toHaveText('2');
  await page.screenshot({ path: ss('cart-quantity') });
  await page.click('[data-testid="qty-decrease-p1"]');
  await expect(page.locator('[data-testid="qty-p1"]')).toHaveText('1');
});

test('empty search results show a helpful empty state', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/search**', route => route.fulfill({ json: { items: [], total: 0, page: 1, pageSize: 12 } }));
  await page.goto('/');
  await expect(page.locator('[data-testid="home-empty"]')).toBeVisible();
  await page.screenshot({ path: ss('home-empty-state') });

  await page.goto('/search');
  await expect(page.locator('[data-testid="search-empty"]')).toBeVisible();
  await page.screenshot({ path: ss('search-empty-state') });
});

test('skip link is focusable and moves focus to the main content', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.waitForSelector('[data-testid="home-page"]');
  await page.keyboard.press('Tab');
  await expect(page.locator('[data-testid="skip-link"]')).toBeFocused();
  await page.screenshot({ path: ss('skip-link-focus') });
  await page.keyboard.press('Enter');
  await expect(page.locator('#main-content')).toBeFocused();
});

test('persona menu can be operated with the keyboard and closes on Escape', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  await page.click('[data-testid="persona-switcher-btn"]');
  await expect(page.locator('[data-testid="persona-dropdown"]')).toBeVisible();
  await expect(page.locator('[data-testid="persona-switcher-btn"]')).toHaveAttribute('aria-expanded', 'true');
  await page.locator('[data-testid="persona-option-u2"]').focus();
  await expect(page.locator('[data-testid="persona-option-u2"]')).toBeFocused();
  await page.screenshot({ path: ss('persona-menu-keyboard') });
  await page.keyboard.press('Escape');
  await expect(page.locator('[data-testid="persona-dropdown"]')).toHaveCount(0);
});

test('search filters apply when pressing Enter', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/search');
  await page.fill('[data-testid="search-category"]', 'Jewelry');
  await page.press('[data-testid="search-category"]', 'Enter');
  await expect(page).toHaveURL(/category=Jewelry/);
  await page.screenshot({ path: ss('search-enter-filter') });
});

test('failed search page requests clear the previous page results', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(url => url.pathname === '/api/search', route => {
    const url = new URL(route.request().url());
    if (url.searchParams.get('page') === '2') {
      return route.fulfill({ status: 503, json: { error: 'Search unavailable.' } });
    }
    return route.fulfill({ json: { items: PRODUCTS, total: 24, page: 1, pageSize: 12 } });
  });

  await page.goto('/search');
  await expect(page.locator('[data-testid^="product-card-"]')).toHaveCount(2);
  await page.click('[data-testid="search-next"]');
  await expect(page).toHaveURL(/page=2/);
  await expect(page.locator('[data-testid="search-loading"]')).toHaveCount(0);
  await expect(page.locator('[data-testid^="product-card-"]')).toHaveCount(0);
  await expect(page.locator('[data-testid="search-total"]')).toHaveCount(0);
  await page.screenshot({ path: ss('search-failed-page-cleared') });
});

test('header shows cart and unread notification counts', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/cart/**/items', route => route.fulfill({
    json: { cart: { ...CART, items: [{ ...CART.items[0], quantity: 2 }], subtotal: CART.subtotal * 2 }, recommendations: [] },
  }));
  await page.goto('/');
  await expect(page.locator('[data-testid="nav-cart-badge"]')).toHaveText('1');
  await expect(page.locator('[data-testid="nav-notifications-badge"]')).toHaveText('2');
  await expect(page.locator('[data-testid="nav-cart"]')).toHaveAccessibleDescription('Items in cart: 1');
  await page.click('[data-testid="add-to-cart-p1"]');
  await expect(page.locator('[data-testid="nav-cart-badge"]')).toHaveText('2');
  await page.getByTestId('mini-cart-close').click();
  await expect(page.getByTestId('mini-cart')).toBeHidden();
  await page.screenshot({ path: ss('header-badges') });
});

test('customer can cancel an order after confirming', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto(`/orders/${ORDER.id}`);
  const cancelBtn = page.locator('[data-testid="cancel-order-btn"]');
  await cancelBtn.click();
  await expect(page.locator('[data-testid="cancel-order-keep"]')).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(page.locator('[data-testid="cancel-order-confirm-panel"]')).toHaveCount(0);
  await expect(cancelBtn).toBeFocused();

  await cancelBtn.click();
  await page.screenshot({ path: ss('order-cancel-confirm') });
  const cancelRequest = page.waitForRequest(r => r.url().endsWith(`/api/orders/${ORDER.id}/cancel`) && r.method() === 'POST');
  await page.click('[data-testid="cancel-order-confirm"]');
  await cancelRequest;
  await expect(page.locator('[data-testid="order-status-badge"]')).toHaveText('Cancelled');
  await expect(page.locator('[data-testid="order-cancel-notice"]')).toBeVisible();
  await expect(cancelBtn).toHaveCount(0);
  await page.screenshot({ path: ss('order-cancelled') });
});

test('order cancel shows why the service refused it', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let shipped = false;
  await page.route(`**/api/orders/${ORDER.id}`, route => route.fulfill({ json: { ...ORDER, status: shipped ? 'Shipped' : 'Paid' } }));
  await page.route('**/api/orders/*/cancel', route => {
    shipped = true;
    route.fulfill({ status: 409, json: { error: 'Shipped orders cannot be cancelled.' } });
  });
  await page.goto(`/orders/${ORDER.id}`);
  await page.click('[data-testid="cancel-order-btn"]');
  await page.click('[data-testid="cancel-order-confirm"]');
  await expect(page.locator('[data-testid="order-cancel-error"]')).toHaveText('Shipped orders cannot be cancelled.');
  // The page re-reads the order, which has shipped in the meantime.
  await expect(page.locator('[data-testid="order-status-badge"]')).toHaveText('Shipped');
  await expect(page.locator('[data-testid="cancel-order-btn"]')).toHaveCount(0);
  await page.screenshot({ path: ss('order-cancel-refused') });
});

test('checkout shows why an order could not be placed', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/orders', route => route.fulfill({
    status: 409,
    json: { error: "'Silk Saree' is out of stock.", productId: 'p1', available: 0 },
  }));
  await page.goto('/checkout');
  await page.fill('[data-testid="checkout-address"]', '123 Main St, Mumbai');
  await page.click('[data-testid="place-order-btn"]');
  await expect(page.locator('[data-testid="checkout-error"]')).toHaveText("'Silk Saree' is out of stock.");
  await expect(page.locator('[data-testid="checkout-address-step"]')).toBeVisible();
  await page.screenshot({ path: ss('checkout-out-of-stock') });
});

test('search results can be paged and filters return to the first page', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route(/\/api\/search(\?|$)/, route => {
    const requested = Number(new URL(route.request().url()).searchParams.get('page') ?? '1');
    route.fulfill({ json: { items: PRODUCTS, total: 30, page: requested, pageSize: 12 } });
  });
  await page.goto('/search');
  await expect(page.locator('[data-testid="search-page-indicator"]')).toHaveText('Page 1 of 3');
  await expect(page.locator('[data-testid="search-prev"]')).toBeDisabled();

  const secondPage = page.waitForRequest(r => {
    const url = new URL(r.url());
    return url.pathname === '/api/search' && url.searchParams.get('page') === '2' && url.searchParams.get('pageSize') === '12';
  });
  await page.click('[data-testid="search-next"]');
  await secondPage;
  await expect(page).toHaveURL(/page=2/);
  await expect(page.locator('[data-testid="search-page-indicator"]')).toHaveText('Page 2 of 3');
  await expect(page.locator('[data-testid="search-prev"]')).toBeEnabled();
  await page.screenshot({ path: ss('search-pagination') });

  await page.fill('[data-testid="search-category"]', 'Jewelry');
  await page.press('[data-testid="search-category"]', 'Enter');
  await expect(page).toHaveURL(/category=Jewelry/);
  await expect(page).not.toHaveURL(/page=/);
  await expect(page.locator('[data-testid="search-page-indicator"]')).toHaveText('Page 1 of 3');
});

test('search suggestions can be chosen with the keyboard', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/search');
  const input = page.locator('[data-testid="search-q"]');
  await input.fill('Si');
  await expect(page.locator('[data-testid="search-q-suggestions"]')).toBeVisible();
  await expect(input).toHaveAttribute('aria-expanded', 'true');
  await input.press('ArrowDown');
  await expect(page.locator('[data-testid="search-q-suggestion-0"]')).toHaveAttribute('aria-selected', 'true');
  await page.screenshot({ path: ss('search-suggestions') });
  await input.press('Enter');
  await expect(page).toHaveURL(/q=Silk/);
  await expect(input).toHaveValue('Silk');
  await expect(page.locator('[data-testid="search-q-suggestions"]')).toBeHidden();
});

test('fulfillment shows why an advance was refused and hides it for cancelled shipments', async ({ page }) => {
  await mockAllApis(page);
  await injectFulfillmentPersona(page);
  const cancelledId = 'ord-002-0000-0000-0000';
  await page.route('**/api/fulfillment/shipments', route => route.fulfill({
    json: [SHIPMENTS[0], { ...SHIPMENTS[0], orderId: cancelledId, status: 'Cancelled', trackingNumber: 'BD456' }],
  }));
  await page.route('**/api/fulfillment/shipments/**/advance', route => route.fulfill({
    status: 409,
    json: { error: 'This order was cancelled and must not be shipped.' },
  }));
  await page.goto('/fulfillment');
  await expect(page.locator(`[data-testid="shipment-status-${cancelledId}"]`)).toHaveText('Cancelled');
  await expect(page.locator(`[data-testid="advance-${cancelledId}"]`)).toHaveCount(0);
  await page.click(`[data-testid="advance-${ORDER.id}"]`);
  await expect(page.locator('[data-testid="fulfillment-error"]')).toHaveText('This order was cancelled and must not be shipped.');
  await page.screenshot({ path: ss('fulfillment-advance-refused') });
});

test('profile page shows the user and groups their sections by persona', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let releaseAdmin!: () => void;
  let releaseFulfillment!: () => void;
  const adminPending = new Promise<void>(resolve => { releaseAdmin = resolve; });
  const fulfillmentPending = new Promise<void>(resolve => { releaseFulfillment = resolve; });
  await page.route(/\/api\/users\/(u1|u3|u4)$/, async route => {
    const user = USERS.find(u => route.request().url().endsWith(`/${u.id}`))!;
    if (user.id === 'u3') await adminPending;
    if (user.id === 'u4') await fulfillmentPending;
    await route.fulfill({ json: user });
  });
  await page.goto('/');
  await expect(page.getByTestId('nav-profile')).toHaveAccessibleName('My Profile');
  await expectNavOnOneLine(page);
  await page.getByTestId('nav-profile').click();
  await expect(page).toHaveURL(/\/profile$/);
  await expect(page.getByTestId('profile-name')).toHaveText('Alice Kumar');
  await expect(page.getByTestId('profile-persona')).toHaveText('Customer');
  await expect(page.getByTestId('profile-email')).toHaveText('alice@test.com');
  await expect(page.getByTestId('profile-since')).toContainText('Member since');
  for (const group of ['shopping', 'orders', 'account']) await expect(page.getByTestId(`profile-group-${group}`)).toBeVisible();
  for (const group of ['selling', 'operations', 'admin']) await expect(page.getByTestId(`profile-group-${group}`)).toHaveCount(0);
  await expect(page.getByTestId('profile-link-cart-count')).toHaveText('1');
  await expect(page.getByTestId('profile-link-notifications-count')).toBeVisible();
  await page.screenshot({ path: ss('profile-customer'), animations: 'disabled' });

  await page.getByTestId('profile-link-addresses').click();
  await expect(page).toHaveURL(/\/addresses$/);
  await expect(page.getByTestId('addresses-page')).toBeVisible();

  await page.goto('/profile');
  await expect(page.getByTestId('profile-email')).toHaveText('alice@test.com');
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId('persona-option-u3').click();
  await expect(page.getByTestId('profile-name')).toHaveText('Charlie Admin');
  await expect(page.getByTestId('profile-email')).toHaveCount(0);
  releaseAdmin();
  await expect(page.getByTestId('profile-email')).toHaveText('charlie@test.com');
  for (const group of ['shopping', 'orders', 'account', 'selling', 'operations', 'admin']) await expect(page.getByTestId(`profile-group-${group}`)).toBeVisible();
  await expect(page.getByTestId('profile-link-users-setup')).toHaveAttribute('href', '/setup/users');

  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId('persona-option-u4').click();
  await expect(page.getByTestId('profile-persona')).toHaveText('Fulfillment agent');
  await expect(page.getByTestId('profile-email')).toHaveCount(0);
  releaseFulfillment();
  await expect(page.getByTestId('profile-email')).toHaveText('dave@test.com');
  await expect(page.getByTestId('profile-group-operations')).toBeVisible();
  await expect(page.getByTestId('profile-group-shopping')).toHaveCount(0);
  await expect(page.getByTestId('profile-link-billing')).toHaveCount(0);
});

test('profile wraps long details on mobile', async ({ page }, testInfo) => {
  const name = 'N'.repeat(100);
  const email = `${'a'.repeat(60)}@example.com`;
  await mockAllApis(page);
  await injectPersona(page, { id: 'u1', name, persona: 'Customer' });
  await page.route('**/api/users/u1', route => route.fulfill({ json: { ...USERS[0], name, email } }));
  await page.setViewportSize({ width: 320, height: 844 });
  await page.goto('/profile');
  await expect(page.getByTestId('profile-name')).toHaveText(name);
  await expect(page.getByTestId('profile-email')).toHaveText(email);
  for (const width of [320, 390]) {
    await page.setViewportSize({ width, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    for (const id of ['profile-name', 'profile-email']) {
      expect(await page.getByTestId(id).evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
    }
  }
  await page.screenshot({ path: testInfo.outputPath('profile-mobile.png'), animations: 'disabled' });
});
