import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';
import path from 'path';
import type { Product } from '../src/api/client';
import {
  mockAllApis, mockWishList, injectCustomerPersona, pricedCart,
  CATALOG, DEAL_PRODUCT, NOTIFICATIONS, PRODUCTS, WISHLIST_ITEMS,
} from './helpers';
import type { CartLine } from './helpers';

const ss = (name: string) => path.join('e2e', 'screenshots', `${name}.png`);

// Dates are shown on some screenshots, so render them in one time zone wherever the suite runs.
test.use({ timezoneId: 'UTC' });

/** The next request for exactly this API path, e.g. `apiCall(page, 'POST', '/api/cart/u1/items')`. */
const apiCall = (page: Page, method: string, pathname: string) =>
  page.waitForRequest(r => r.method() === method && new URL(r.url()).pathname === pathname);

/** Each catalog fixture by its id; other product routes keep their usual mocks. */
const mockCatalogProducts = (page: Page) =>
  page.route(url => /^\/api\/products\/[^/]+$/.test(url.pathname), route => {
    const product = CATALOG.find(p => new URL(route.request().url()).pathname === `/api/products/${p.id}`);
    if (!product || route.request().method() !== 'GET') return route.fallback();
    return route.fulfill({ json: product });
  });

/**
 * Searches `catalog` like the search service: every filter applies to the results, and each facet counts what
 * matches all the other filters. Keywords are passed through but not matched.
 */
const mockCatalogSearch = (page: Page, catalog: Product[] = CATALOG) =>
  page.route(url => url.pathname === '/api/search', route => {
    const params = new URL(route.request().url()).searchParams;
    const filters: Record<string, (p: Product) => boolean> = {};
    const category = params.get('category');
    if (category) filters.category = p => p.category.toLowerCase() === category.toLowerCase();
    const minPrice = params.get('minPrice');
    if (minPrice) filters.minPrice = p => p.price >= Number(minPrice);
    const maxPrice = params.get('maxPrice');
    if (maxPrice) filters.maxPrice = p => p.price <= Number(maxPrice);
    const minRating = params.get('minRating');
    if (minRating) filters.minRating = p => (p.averageRating ?? 0) >= Number(minRating);
    if (params.get('inStock') === 'true') filters.inStock = p => p.stock > 0;
    if (params.get('deals') === 'true') filters.deals = p => (p.listPrice ?? 0) > p.price;
    const matching = (except = '') => catalog.filter(p => Object.entries(filters).every(([key, keep]) => key === except || keep(p)));

    const categories = new Map<string, { value: string; count: number }>();
    for (const p of matching('category')) {
      const entry = categories.get(p.category.toLowerCase()) ?? { value: p.category, count: 0 };
      categories.set(p.category.toLowerCase(), { ...entry, count: entry.count + 1 });
    }
    const facets = {
      categories: [...categories.values()].sort((a, b) => b.count - a.count || a.value.localeCompare(b.value)),
      ratings: [4, 3, 2, 1].map(value => ({ value, count: matching('minRating').filter(p => (p.averageRating ?? 0) >= value).length })),
      inStock: matching('inStock').filter(p => p.stock > 0).length,
      deals: matching('deals').filter(p => (p.listPrice ?? 0) > p.price).length,
    };
    const items = matching();
    return route.fulfill({ json: { items, total: items.length, page: 1, pageSize: 12, facets } });
  });

/** u1's cart as adding, bulk adding and quantity changes leave it, priced from the catalog fixtures. */
async function mockLiveCart(page: Page, initial: CartLine[] = []) {
  let lines = [...initial];
  const cart = () => pricedCart(lines);
  await page.route(url => url.pathname === '/api/cart/u1', route => route.fulfill({ json: cart() }));
  await page.route('**/api/cart/u1/items/*', route => {
    const productId = new URL(route.request().url()).pathname.split('/').pop();
    const quantity = route.request().method() === 'PUT' ? (route.request().postDataJSON() as CartLine).quantity : 0;
    lines = cart().items
      .map(item => ({ productId: item.productId, quantity: item.productId === productId ? quantity : item.quantity }))
      .filter(line => line.quantity > 0);
    return route.fulfill({ json: cart() });
  });
  await page.route('**/api/cart/u1/items', route => {
    lines.push(route.request().postDataJSON() as CartLine);
    return route.fulfill({ json: { cart: cart(), recommendations: [] } });
  });
  await page.route('**/api/cart/u1/items/bulk', route => {
    lines.push(...(route.request().postDataJSON() as { items: CartLine[] }).items);
    return route.fulfill({ json: cart() });
  });
}

/** Products bought with p1: the necklace and the deal diya set. */
const mockAlsoPurchased = (page: Page, products: Product[] = [PRODUCTS[1], DEAL_PRODUCT]) =>
  page.route('**/api/recommendations/also-purchased/**', route => route.fulfill({ json: products }));

/** Fails listing every element whose text is below WCAG AA contrast. */
async function expectReadable(page: Page) {
  const { violations } = await new AxeBuilder({ page }).withRules(['color-contrast']).analyze();
  expect(violations.flatMap(v => v.nodes.map(n => `${n.target.join(' ')}: ${n.failureSummary}`))).toEqual([]);
}

test('adding to cart opens the mini-cart with progress toward free shipping', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockCatalogSearch(page);
  await mockLiveCart(page);
  await page.goto('/');

  await page.getByTestId('add-to-cart-p3').click();
  const drawer = page.getByRole('dialog', { name: 'Added to cart' });
  await expect(drawer).toBeVisible();
  await expect(page.getByTestId('mini-cart-count')).toHaveText('1 item in your cart');
  await expect(page.getByTestId('mini-cart-item-p3')).toContainText('Brass Diya Set');
  await expect(page.getByTestId('mini-cart-item-p3')).toContainText('Just added');
  await expect(page.getByTestId('mini-cart-subtotal')).toContainText('₹999.00');
  const progress = drawer.getByRole('progressbar');
  await expect(progress).toHaveAccessibleName('Add ₹1,501.00 more for FREE standard shipping.');
  await expect(progress).toHaveAttribute('aria-valuenow', '39');
  await expect(page.getByTestId('nav-cart-badge')).toHaveText('1');
  await page.screenshot({ path: ss('mini-cart-free-shipping-progress'), animations: 'disabled' });

  // Escape closes it and hands focus back to the button that added the item.
  await page.keyboard.press('Escape');
  await expect(drawer).toBeHidden();
  await expect(page.getByTestId('add-to-cart-p3')).toBeFocused();

  await page.getByTestId('add-to-cart-p1').click();
  await expect(page.getByTestId('mini-cart-count')).toHaveText('2 items in your cart');
  await expect(page.getByTestId('mini-cart-item-p1')).toContainText('Just added');
  await expect(page.getByTestId('mini-cart-item-p3')).not.toContainText('Just added');
  await expect(page.getByTestId('mini-cart-subtotal')).toContainText('₹3,998.00');
  await expect(progress).toHaveAccessibleName('Your order qualifies for FREE standard shipping.');
  await expect(progress).toHaveAttribute('aria-valuenow', '100');
  await expect(page.getByTestId('mini-cart-checkout')).toHaveAttribute('href', '/checkout');
  await page.screenshot({ path: ss('mini-cart-free-shipping-qualified'), animations: 'disabled' });

  // A click on the backdrop, left of the drawer, closes it too.
  await page.mouse.click(40, 360);
  await expect(drawer).toBeHidden();

  await page.getByTestId('add-to-cart-p2').click();
  await expect(page.getByTestId('mini-cart-count')).toHaveText('3 items in your cart');
  await page.getByTestId('mini-cart-continue').click();
  await expect(drawer).toBeHidden();
  await expect(page.getByTestId('add-to-cart-p2')).toBeFocused();

  // Leaving the page from the drawer closes it.
  await page.getByTestId('add-to-cart-p2').click();
  await page.getByTestId('mini-cart-view-cart').click();
  await expect(page).toHaveURL(/\/cart$/);
  await expect(drawer).toBeHidden();
  await expect(page.getByTestId('qty-p2')).toHaveText('2');
});

test('cart page shows how far the cart is from free shipping', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockLiveCart(page, [{ productId: 'p3', quantity: 1 }]);
  await page.goto('/cart');

  const progress = page.getByTestId('cart-free-shipping').getByRole('progressbar');
  await expect(progress).toHaveAccessibleName('Add ₹1,501.00 more for FREE standard shipping.');
  await expect(progress).toHaveAttribute('aria-valuenow', '39');
  await page.screenshot({ path: ss('cart-free-shipping-progress'), fullPage: true });

  await page.getByTestId('qty-increase-p3').click();
  await expect(progress).toHaveAccessibleName('Add ₹502.00 more for FREE standard shipping.');
  await page.getByTestId('qty-increase-p3').click();
  await expect(page.getByTestId('cart-free-shipping-text')).toHaveText('Your order qualifies for FREE standard shipping.');
  await expect(progress).toHaveAttribute('aria-valuenow', '100');
});

test('quick view adds a product to the cart without leaving the list', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');

  const opener = page.getByTestId('quick-view-p1');
  await expect(opener).toHaveAccessibleName('Quick view: Silk Saree');
  await opener.click();
  const dialog = page.getByRole('dialog', { name: 'Silk Saree' });
  await expect(dialog).toBeVisible();
  await expect(page.getByTestId('quick-view-rating')).toContainText('2 ratings');
  await expect(page.getByTestId('quick-view-price')).toContainText('₹2,999.00');
  await expect(page.getByTestId('quick-view-stock')).toHaveText('In stock');
  await expect(page.getByTestId('quick-view-desc')).toHaveText('Beautiful silk saree');
  await page.screenshot({ path: ss('quick-view'), animations: 'disabled' });

  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(opener).toBeFocused();
  // Opening a product in quick view counts as viewing it.
  expect(await page.evaluate(() => localStorage.getItem('nakshatra_recent_u1'))).toBe('["p1"]');

  await opener.click();
  await page.getByTestId('quick-view-qty').selectOption('2');
  const added = apiCall(page, 'POST', '/api/cart/u1/items');
  await page.getByTestId('quick-view-add').click();
  expect((await added).postDataJSON()).toEqual({ productId: 'p1', quantity: 2 });
  await expect(dialog).toBeHidden();
  await expect(page.getByRole('dialog', { name: 'Added to cart' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(opener).toBeFocused();

  await opener.click();
  await page.getByTestId('quick-view-details').click();
  await expect(page).toHaveURL(/\/product\/p1$/);
  await expect(dialog).toBeHidden();
  await expect(page.getByTestId('product-name')).toHaveText('Silk Saree');
});

test('shoppers compare picked products side by side', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockCatalogSearch(page);
  await mockCatalogProducts(page);
  await mockLiveCart(page);
  await page.goto('/search');

  await page.getByTestId('compare-toggle-p1').check();
  const tray = page.getByRole('region', { name: 'Compare (1 of 4)' });
  await expect(tray).toBeVisible();
  const go = page.getByTestId('compare-tray-go');
  await expect(go).toBeDisabled();
  await expect(go).toHaveAccessibleDescription('Pick at least 2 products to compare.');

  await page.getByTestId('compare-toggle-p3').check();
  await expect(page.getByTestId('compare-tray')).toHaveAccessibleName('Compare (2 of 4)');
  await expect(page.getByTestId('compare-tray-item-p3')).toContainText('Brass Diya Set');
  await expect(page.getByTestId('compare-tray-hint')).toHaveCount(0);
  await page.screenshot({ path: ss('compare-tray'), fullPage: true });

  await go.click();
  await expect(page).toHaveURL(/\/compare$/);
  await expect(page.getByTestId('compare-tray')).toHaveCount(0);
  await expect(page.getByTestId('compare-col-p1')).toContainText('Silk Saree');
  await expect(page.getByTestId('compare-col-p3')).toContainText('Brass Diya Set');
  await expect(page.getByTestId('compare-lowest-p3')).toHaveText('Lowest price');
  await expect(page.getByTestId('compare-lowest-p1')).toHaveCount(0);
  await expect(page.getByTestId('compare-top-rated-p3')).toHaveText('Top rated');
  await expect(page.getByTestId('compare-top-rated-p1')).toHaveCount(0);
  await expect(page.getByTestId('compare-category-p1')).toHaveText('Clothing');
  await expect(page.getByTestId('compare-stock-p3')).toHaveText('Only 3 left in stock – order soon.');
  await expect(page.getByTestId('compare-add-p3')).toHaveAccessibleDescription('Brass Diya Set');
  await page.screenshot({ path: ss('compare-page'), fullPage: true, animations: 'disabled' });

  const added = apiCall(page, 'POST', '/api/cart/u1/items');
  await page.getByTestId('compare-add-p3').click();
  expect((await added).postDataJSON()).toEqual({ productId: 'p3', quantity: 1 });
  await expect(page.getByTestId('mini-cart-item-p3')).toContainText('Just added');
  await page.getByTestId('mini-cart-close').click();

  await page.getByTestId('compare-remove-p1').click();
  await expect(page.getByTestId('compare-col-p1')).toHaveCount(0);
  await expect(page.getByTestId('compare-need-more')).toBeVisible();
  await expect(page.getByTestId('compare-lowest-p3')).toHaveCount(0);

  // The list is kept in this browser.
  await page.reload();
  await expect(page.getByTestId('compare-col-p3')).toBeVisible();
  await page.getByTestId('compare-clear').click();
  await expect(page.getByTestId('compare-empty')).toBeVisible();
  await expect(page.getByTestId('compare-tray')).toHaveCount(0);
});

test('the comparison list holds up to four products', async ({ page }) => {
  const more = [5, 6].map(n => ({ ...PRODUCTS[0], id: `p${n}`, name: `Cotton Kurta ${n}` }));
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockCatalogSearch(page, [...CATALOG, ...more]);
  await page.goto('/search');

  for (const id of ['p1', 'p2', 'p3', 'p5']) await page.getByTestId(`compare-toggle-${id}`).check();
  await expect(page.getByTestId('compare-tray')).toHaveAccessibleName('Compare (4 of 4)');
  const fifth = page.getByTestId('compare-toggle-p6');
  await expect(fifth).toBeDisabled();
  await expect(page.locator('label', { has: fifth })).toHaveAttribute('title', 'You can compare up to 4 products.');

  await page.getByTestId('compare-tray-remove-p2').click();
  await expect(page.getByTestId('compare-toggle-p2')).not.toBeChecked();
  await expect(fifth).toBeEnabled();
  await page.getByTestId('compare-tray-clear').click();
  await expect(page.getByTestId('compare-tray')).toHaveCount(0);
  await expect(page.getByTestId('compare-toggle-p1')).not.toBeChecked();
});

test('frequently bought together adds the picked bundle in one step', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockAlsoPurchased(page);
  await mockLiveCart(page);
  await page.goto('/product/p1');

  const bundle = page.getByRole('region', { name: 'Frequently bought together' });
  await expect(bundle.getByTestId('fbt-item-p1')).toContainText('This item: Silk Saree');
  await expect(page.getByTestId('fbt-link-p2')).toHaveAttribute('href', '/product/p2');
  await expect(page.getByTestId('fbt-total')).toHaveText('Total price: ₹18,998.00');
  await expect(page.getByTestId('fbt-add')).toHaveText('Add all 3 to cart');
  await bundle.scrollIntoViewIfNeeded();
  await page.screenshot({ path: ss('frequently-bought-together') });

  await page.getByTestId('fbt-check-p2').uncheck();
  await expect(page.getByTestId('fbt-total')).toHaveText('Total price: ₹3,998.00');
  await expect(page.getByTestId('fbt-add')).toHaveText('Add 2 selected to cart');

  const bulk = apiCall(page, 'POST', '/api/cart/u1/items/bulk');
  await page.getByTestId('fbt-add').click();
  expect((await bulk).postDataJSON()).toEqual({ items: [{ productId: 'p1', quantity: 1 }, { productId: 'p3', quantity: 1 }] });
  await expect(page.getByTestId('mini-cart-count')).toHaveText('2 items in your cart');
  await expect(page.getByTestId('mini-cart-item-p1')).toContainText('Just added');
  await expect(page.getByTestId('mini-cart-item-p3')).toContainText('Just added');
  await expect(page.getByTestId('nav-cart-badge')).toHaveText('2');
});

test('frequently bought together leaves out what cannot be bought and explains a failed add', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockAlsoPurchased(page, [{ ...PRODUCTS[1], stock: 0 }, DEAL_PRODUCT]);
  await page.route('**/api/cart/u1/items/bulk', route => route.fulfill({
    status: 409, json: { error: "'Brass Diya Set' is out of stock.", productId: 'p3', available: 0 },
  }));
  await page.goto('/product/p1');

  await expect(page.getByTestId('fbt-item-p3')).toBeVisible();
  await expect(page.getByTestId('fbt-item-p2')).toHaveCount(0);
  await expect(page.getByTestId('fbt-add')).toHaveText('Add all 2 to cart');
  await page.getByTestId('fbt-add').click();
  await expect(page.getByTestId('product-toast')).toHaveText("'Brass Diya Set' is out of stock.");
  await expect(page.getByTestId('mini-cart')).toBeHidden();
  await expect(page.getByTestId('fbt-add')).toBeEnabled();
});

test('home suggests products inspired by the shopper\'s browsing history', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const forYouCalls: URL[] = [];
  page.on('request', r => {
    const url = new URL(r.url());
    if (url.pathname === '/api/recommendations/for-you') forYouCalls.push(url);
  });

  await page.goto('/');
  await expect(page.getByTestId('product-grid')).toBeVisible();
  await expect(page.getByTestId('for-you-strip')).toHaveCount(0);
  expect(forYouCalls).toHaveLength(0);

  await page.goto('/product/p1');
  await expect(page.getByTestId('product-name')).toHaveText('Silk Saree');
  await page.goto('/');
  const strip = page.getByTestId('for-you-strip');
  await expect(strip.getByRole('heading')).toHaveText('Inspired by your browsing history');
  await expect(strip.getByTestId('product-card-p2')).toBeVisible();
  await expect(strip.getByTestId('product-card-p3')).toBeVisible();
  await expect(strip.getByTestId('product-card-p1')).toHaveCount(0);
  // The dev server's StrictMode may ask twice; every ask is for what was viewed.
  expect(new Set(forYouCalls.map(url => url.searchParams.getAll('viewed').join(',')))).toEqual(new Set(['p1']));
  await strip.scrollIntoViewIfNeeded();
  await page.screenshot({ path: ss('home-for-you'), fullPage: true });
});

test('quick view refreshes for-you picks without leaving home and clearing history removes them', async ({ page, context }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/');
  const strip = page.getByTestId('for-you-strip');
  await expect(page.getByTestId('product-grid')).toBeVisible();
  await expect(strip).toHaveCount(0);

  await page.getByTestId('quick-view-p1').click();
  await page.getByTestId('quick-view-close').click();
  await expect(strip.getByTestId('product-card-p2')).toBeVisible();
  await expect(strip.getByTestId('product-card-p1')).toHaveCount(0);

  const refreshed = page.waitForRequest(r => {
    const url = new URL(r.url());
    return url.pathname === '/api/recommendations/for-you' && url.searchParams.getAll('viewed').join(',') === 'p2,p1';
  });
  await page.getByTestId('quick-view-p2').click();
  await refreshed;
  await page.getByTestId('quick-view-close').click();
  await expect(strip.getByTestId('product-card-p3')).toBeVisible();
  await expect(strip.getByTestId('product-card-p2')).toHaveCount(0);
  await expect(page).toHaveURL('/');
  await page.screenshot({ path: ss('home-for-you-refreshed'), fullPage: true });

  // Storage events from another tab also update the mounted home page.
  const otherTab = await context.newPage();
  await mockAllApis(otherTab);
  await mockCatalogProducts(otherTab);
  await otherTab.goto('/');
  await otherTab.evaluate(() => localStorage.removeItem('nakshatra_recent_u1'));
  await expect(strip).toHaveCount(0);
  await otherTab.close();
});

for (const source of ['compare', 'bundle'] as const) {
  test(`mini-cart restores keyboard focus after a delayed ${source} add loses focus`, async ({ page }) => {
    await mockAllApis(page);
    await injectCustomerPersona(page);
    await mockCatalogProducts(page);
    await mockAlsoPurchased(page);
    if (source === 'compare') {
      await page.addInitScript(product => localStorage.setItem('nakshatra_compare_u1', JSON.stringify([product])), PRODUCTS[0]);
    }
    await page.goto(source === 'compare' ? '/compare' : '/product/p1');
    const trigger = page.getByTestId(source === 'compare' ? 'compare-add-p1' : 'fbt-add');

    for (const close of ['escape', 'close', 'continue']) {
      let finish!: () => void;
      const pending = new Promise<void>(resolve => { finish = resolve; });
      const endpoint = source === 'compare' ? '/api/cart/u1/items' : '/api/cart/u1/items/bulk';
      await page.route(url => url.pathname === endpoint, async route => {
        await pending;
        const cart = pricedCart([{ productId: 'p1', quantity: 1 }]);
        await route.fulfill({ json: source === 'compare' ? { cart, recommendations: [] } : cart });
      });
      await trigger.focus();
      await page.keyboard.press('Enter');
      await expect(trigger).toBeDisabled();
      // Reproduce browsers moving focus to body when the focused button becomes disabled.
      await trigger.evaluate(button => button.blur());
      await expect(page.locator('body')).toBeFocused();
      finish();
      await expect(page.getByTestId('mini-cart')).toBeVisible();
      if (close === 'escape') {
        await page.screenshot({ path: ss(`mini-cart-${source}-focus`), animations: 'disabled' });
        await page.keyboard.press('Escape');
      } else {
        await page.getByTestId(`mini-cart-${close}`).click();
      }
      await expect(page.getByTestId('mini-cart')).toBeHidden();
      await expect(trigger).toBeFocused();
    }
  });
}

test('search facets show counts and active filters can be removed one at a time', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await mockCatalogSearch(page);
  await page.goto('/search?q=gift&sort=price-asc');

  const facets = page.getByRole('group', { name: 'Category' });
  await expect(facets.getByRole('button')).toHaveText(['Clothing (1)', 'Home (1)', 'Jewelry (1)']);
  await expect(page.getByTestId('search-min-rating').locator('option[value="4"]')).toHaveText('4★ & up (2)');
  await expect(page.locator('label', { has: page.getByTestId('search-in-stock') })).toHaveText('In stock only (3)');
  await expect(page.locator('label', { has: page.getByTestId('search-deals') })).toHaveText('Deals only (1)');

  await page.getByTestId('facet-category-Home').click();
  await expect(page).toHaveURL(/\/search\?q=gift&sort=price-asc&category=Home$/);
  await expect(page.getByTestId('facet-category-Home')).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('search-results').locator('[data-testid^="product-card-"]')).toHaveCount(1);
  await expect(page.getByTestId('search-category')).toHaveValue('Home');
  // Each count ignores its own filter, so the other categories stay on offer.
  await expect(facets.getByRole('button')).toHaveText(['Clothing (1)', 'Home (1)', 'Jewelry (1)']);
  await expect(page.locator('label', { has: page.getByTestId('search-in-stock') })).toHaveText('In stock only (1)');

  // The checkbox follows the URL, so it shows as ticked once the route updates.
  await page.getByTestId('search-deals').click();
  await expect(page.getByTestId('search-deals')).toBeChecked();
  await expect(page).toHaveURL(/\/search\?q=gift&sort=price-asc&category=Home&deals=true$/);
  await expect(facets.getByRole('button')).toHaveText(['Home (1)']);
  const chips = page.getByRole('group', { name: 'Active filters' });
  await expect(page.getByTestId('filter-chip-category')).toHaveAccessibleName('Remove filter Category: Home');
  await expect(page.getByTestId('filter-chip-deals')).toHaveAccessibleName('Remove filter Deals only');
  await page.screenshot({ path: ss('search-facets-filter-chips'), fullPage: true });

  // Removing a chip moves focus to the next one.
  await page.getByTestId('filter-chip-category').click();
  await expect(page).toHaveURL(/\/search\?q=gift&sort=price-asc&deals=true$/);
  await expect(page.getByTestId('filter-chip-category')).toHaveCount(0);
  await expect(page.getByTestId('filter-chip-deals')).toBeFocused();
  await expect(page.getByTestId('search-category')).toHaveValue('');

  await page.getByTestId('search-min-price').fill('500');
  await page.getByTestId('search-min-price').press('Enter');
  await expect(page.getByTestId('filter-chip-minPrice')).toHaveAccessibleName('Remove filter Min price: 500');
  await expect(chips.getByRole('button')).toHaveCount(3);

  // Clearing keeps the keywords and the sort order, and focus returns to the keywords.
  await page.getByTestId('filter-clear-all').click();
  await expect(page).toHaveURL(/\/search\?q=gift&sort=price-asc$/);
  await expect(chips).toHaveCount(0);
  await expect(page.getByTestId('search-q')).toBeFocused();
  await expect(page.getByTestId('search-min-price')).toHaveValue('');
});

test('wish list highlights price drops and explains price-drop alerts', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.goto('/wishlist');

  await expect(page.getByTestId('wishlist-price-drop-summary')).toHaveText('1 item on your Wish List has dropped in price.');
  await expect(page.getByTestId('wishlist-alerts-note')).toHaveText("We'll notify you when an item on your Wish List drops in price.");
  await page.screenshot({ path: ss('wishlist-price-drop-summary'), fullPage: true });

  await mockWishList(page, [WISHLIST_ITEMS[0], { ...WISHLIST_ITEMS[1], price: 3999, priceDropped: true }]);
  await page.reload();
  await expect(page.getByTestId('wishlist-price-drop-summary')).toHaveText('2 items on your Wish List have dropped in price.');
});

test('a price-drop notification links to the product', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const priceDrop = {
    id: 'n4', userId: 'u1', audience: '', title: 'Price drop', body: 'Gold Necklace from your wish list is now 15000.00 INR, down from 16500.00 INR.',
    reference: 'p2', topic: 'wishlist.price-dropped', channel: 'Email', severity: 'Info', read: false, createdAt: '2024-06-04T08:00:00Z',
  };
  await page.route(url => url.pathname === '/api/notifications', route => route.fulfill({
    json: { unreadCount: NOTIFICATIONS.unreadCount + 1, items: [priceDrop, ...NOTIFICATIONS.items] },
  }));
  await mockCatalogProducts(page);
  await page.goto('/notifications');

  await expect(page.getByTestId('notification-link-n4')).toHaveText('View product');
  await expect(page.getByTestId('notification-link-n1')).toHaveCount(0);
  await page.screenshot({ path: ss('notifications-price-drop-link'), fullPage: true });

  await page.getByTestId('notification-link-n4').click();
  await expect(page).toHaveURL(/\/product\/p2$/);
  await expect(page.getByTestId('product-name')).toHaveText('Gold Necklace');
});

test('dark mode follows the system until the shopper picks, and the pick is remembered', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto('/');

  const html = page.locator('html');
  const toggle = page.getByTestId('theme-toggle');
  await expect(toggle).toHaveAccessibleName('Dark mode');
  await expect(html).toHaveAttribute('data-theme', 'dark');
  await expect(toggle).toHaveAttribute('aria-pressed', 'true');

  await page.emulateMedia({ colorScheme: 'light' });
  await expect(html).toHaveAttribute('data-theme', 'light');
  await expect(toggle).toHaveAttribute('aria-pressed', 'false');

  await toggle.click();
  await expect(html).toHaveAttribute('data-theme', 'dark');
  expect(await page.evaluate(() => localStorage.getItem('nakshatra_theme'))).toBe('dark');
  await page.reload();
  await expect(html).toHaveAttribute('data-theme', 'dark');
  await expect(toggle).toHaveAttribute('aria-pressed', 'true');
  // Once picked, the system setting no longer changes it.
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.emulateMedia({ colorScheme: 'light' });
  await expect(html).toHaveAttribute('data-theme', 'dark');
  await page.screenshot({ path: ss('dark-mode-home'), fullPage: true });

  await toggle.click();
  await expect(html).toHaveAttribute('data-theme', 'light');
  await expect(toggle).toHaveAttribute('aria-pressed', 'false');
});

test('the theme is set before the app loads, so the page never flashes the wrong theme', async ({ page }) => {
  // Without the app bundle, only the inline script in index.html can set the theme.
  await page.route('**/src/main.tsx', route => route.abort());
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto('/');
  const html = page.locator('html');
  await expect(html).toHaveAttribute('data-theme', 'dark');
  await expect(page.getByTestId('theme-toggle')).toHaveCount(0);

  await page.evaluate(() => localStorage.setItem('nakshatra_theme', 'light'));
  await page.reload();
  await expect(html).toHaveAttribute('data-theme', 'light');
  await page.evaluate(() => localStorage.setItem('nakshatra_theme', 'sepia'));
  await page.reload();
  await expect(html).toHaveAttribute('data-theme', 'dark');
});

for (const theme of ['light', 'dark'] as const) {
  test(`the new shopping features have readable contrast in the ${theme} theme`, async ({ page }) => {
    test.setTimeout(90_000);
    await mockAllApis(page);
    await injectCustomerPersona(page);
    await mockCatalogSearch(page);
    await mockCatalogProducts(page);
    await mockAlsoPurchased(page);
    await mockLiveCart(page);
    await page.addInitScript(([key, value]) => {
      localStorage.setItem(key, value);
      localStorage.setItem('nakshatra_recent_u1', '["p1"]');
    }, ['nakshatra_theme', theme]);
    // Animations are skipped, so contrast is measured on the finished state of the drawer and dialog.
    await page.emulateMedia({ reducedMotion: 'reduce' });
    const shot = async (name: string) => { if (theme === 'dark') await page.screenshot({ path: ss(`dark-mode-${name}`), fullPage: true }); };

    await page.goto('/');
    await expect(page.getByTestId('for-you-strip')).toBeVisible();
    await expect(page.getByTestId('deals-strip')).toBeVisible();
    await expectReadable(page);
    await page.getByTestId('add-to-cart-p3').click();
    await expect(page.getByTestId('free-shipping-progress')).toBeVisible();
    await expectReadable(page);
    if (theme === 'dark') await page.screenshot({ path: ss('dark-mode-mini-cart') });
    await page.keyboard.press('Escape');

    await page.goto('/search?category=Home&deals=true');
    await page.getByTestId('compare-toggle-p3').check();
    await expect(page.getByTestId('filter-chips')).toBeVisible();
    await expectReadable(page);
    await shot('search');
    await page.getByTestId('quick-view-p3').click();
    await expect(page.getByTestId('quick-view-title')).toHaveText('Brass Diya Set');
    await expectReadable(page);
    if (theme === 'dark') await page.screenshot({ path: ss('dark-mode-quick-view') });
    await page.keyboard.press('Escape');

    await page.goto('/product/p1');
    await expect(page.getByTestId('fbt-section')).toBeVisible();
    await page.getByTestId('fbt-check-p2').uncheck();
    await expectReadable(page);
    if (theme === 'dark') {
      // A viewport shot keeps the fixed compare tray at the bottom edge, where shoppers see it.
      await page.getByTestId('fbt-section').evaluate(el => el.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: ss('dark-mode-product') });
    }

    await page.getByTestId('compare-toggle-p1').check();
    await page.goto('/compare');
    await expect(page.getByTestId('compare-lowest-p3')).toBeVisible();
    await expectReadable(page);
    await shot('compare');

    await page.goto('/cart');
    await expect(page.getByTestId('cart-free-shipping')).toBeVisible();
    await expectReadable(page);

    await page.goto('/wishlist');
    await expect(page.getByTestId('wishlist-price-drop-summary')).toBeVisible();
    await expectReadable(page);
    await shot('wishlist');
  });
}
