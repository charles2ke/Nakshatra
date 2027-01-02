import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { ADDRESSES, CART, REVIEWS, injectCustomerPersona, mockAllApis } from './helpers';

function gate() {
  let release!: () => void;
  const wait = new Promise<void>(resolve => { release = resolve; });
  return { wait, release };
}

async function switchTo(page: Page, id: string) {
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId(`persona-option-${id}`).click();
}

test('a stale subscription mutation reload cannot hide the new persona subscriptions', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = gate();
  const reloadStarted = gate();
  let changed = false;
  const subscription = {
    id: 's1', userId: 'u1', productId: 'p1', productName: 'First shopper', quantity: 1, interval: 'Monthly', status: 'Active',
    discountPercent: 5, shippingAddress: 'x', nextBillingAt: '2024-07-01T10:00:00Z', createdAt: '2024-06-01T10:00:00Z',
    pendingOrderId: '', lastOrderId: '', lastError: '',
  };
  await page.route('**/api/subscriptions/user/u1', async route => {
    if (changed) {
      reloadStarted.release();
      await pending.wait;
    }
    await route.fulfill({ json: [subscription] });
  });
  await page.route('**/api/subscriptions/user/u3', route => route.fulfill({
    json: [{ ...subscription, id: 's3', userId: 'u3', productName: 'Second shopper' }],
  }));
  await page.route('**/api/subscriptions/s1/pause', route => {
    changed = true;
    return route.fulfill({ json: { ...subscription, status: 'Paused' } });
  });
  await page.goto('/subscriptions');
  await page.getByTestId('subscription-pause-s1').click();
  await reloadStarted.wait;
  await switchTo(page, 'u3');
  await expect(page.getByTestId('subscription-s3')).toBeVisible();
  const response = page.waitForResponse(r => r.url().endsWith('/api/subscriptions/user/u1'));
  pending.release();
  await (await response).finished();
  await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 0)));
  await expect(page.getByTestId('subscription-s3')).toBeVisible();
  await expect(page.getByTestId('subscriptions-empty')).toHaveCount(0);
});

test('a previous shopper submission cannot reload their review view', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = gate();
  const submitted = gate();
  let oldLoads = 0;
  await page.route(/\/api\/products\/p1\/reviews(\?.*)?$/, async route => {
    if (route.request().method() === 'POST') {
      submitted.release();
      await pending.wait;
      return route.fulfill({ json: REVIEWS[0] });
    }
    const viewer = new URL(route.request().url()).searchParams.get('userId');
    if (viewer === 'u1') oldLoads++;
    return route.fulfill({ json: REVIEWS.map(r => ({ ...r, votedHelpful: viewer === 'u2' && r.id === 'r2' })) });
  });
  await page.goto('/product/p1');
  await expect(page.getByTestId('review-helpful-r2')).toBeVisible();
  await page.getByTestId('review-title').fill('Review from A');
  await page.getByTestId('review-submit').click();
  await submitted.wait;
  await switchTo(page, 'u2');
  await expect(page.getByTestId('review-helpful-thanks-r2')).toBeVisible();
  const oldLoadsBeforeCompletion = oldLoads;
  const response = page.waitForResponse(r => r.request().method() === 'POST' && r.url().includes('/reviews'));
  pending.release();
  await (await response).finished();
  await expect(page.getByTestId('review-submit')).toBeEnabled();
  expect(oldLoads).toBe(oldLoadsBeforeCompletion);
  await expect(page.getByTestId('review-helpful-thanks-r2')).toBeVisible();
});

test('a delayed review refresh cannot undo a helpful vote', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = gate();
  const refreshStarted = gate();
  let loads = 0;
  let submitted = false;
  let voted = false;
  await page.route(/\/api\/products\/p1\/reviews(\?.*)?$/, async route => {
    if (route.request().method() === 'POST') {
      submitted = true;
      return route.fulfill({ json: REVIEWS[0] });
    }
    const snapshot = REVIEWS.map(r => ({ ...r, votedHelpful: voted && r.id === 'r2', helpfulCount: r.helpfulCount + (voted && r.id === 'r2' ? 1 : 0) }));
    loads++;
    if (submitted && !voted) {
      refreshStarted.release();
      await pending.wait;
    }
    return route.fulfill({ json: snapshot });
  });
  await page.route('**/api/products/p1/reviews/r2/helpful', route => {
    voted = true;
    return route.fulfill({ json: { ...REVIEWS[1], helpfulCount: REVIEWS[1].helpfulCount + 1, votedHelpful: true } });
  });
  await page.goto('/product/p1');
  await expect(page.getByTestId('review-helpful-r2')).toBeVisible();
  await page.getByTestId('review-title').fill('New review');
  await page.getByTestId('review-submit').click();
  await refreshStarted.wait;
  const loadsBeforeVote = loads;
  const fresh = page.waitForResponse(r => r.request().method() === 'GET' && r.url().includes('/reviews'));
  await page.getByTestId('review-helpful-r2').click();
  await (await fresh).finished();
  await expect(page.getByTestId('review-helpful-thanks-r2')).toBeVisible();
  await expect.poll(() => loads).toBe(loadsBeforeVote + 1);
  const stale = page.waitForResponse(r => r.request().method() === 'GET' && r.url().includes('/reviews'));
  pending.release();
  await (await stale).finished();
  await expect(page.getByTestId('review-helpful-count-r2')).toHaveText('4 people found this helpful');
  await expect(page.getByTestId('review-helpful-thanks-r2')).toBeVisible();
  await expect(page.getByTestId('review-helpful-r2')).toHaveCount(0);
});

test('a failed post-vote refresh preserves the committed vote', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  let voted = false;
  await page.route(/\/api\/products\/p1\/reviews(\?.*)?$/, route =>
    voted ? route.fulfill({ status: 503 }) : route.fulfill({ json: REVIEWS }));
  await page.route('**/api/products/p1/reviews/r2/helpful', route => {
    voted = true;
    return route.fulfill({ json: { ...REVIEWS[1], helpfulCount: 4, votedHelpful: true } });
  });
  await page.goto('/product/p1');
  await expect(page.getByTestId('review-helpful-r2')).toBeVisible();
  const refresh = page.waitForResponse(r => r.request().method() === 'GET' && r.url().includes('/reviews') && r.status() === 503);
  await page.getByTestId('review-helpful-r2').click();
  await (await refresh).finished();
  await expect(page.getByTestId('review-helpful-thanks-r2')).toBeVisible();
  await expect(page.getByTestId('review-helpful-count-r2')).toHaveText('4 people found this helpful');
});

/** Starts moving or removing wish-list item p2; removal goes through its confirmation. */
async function startWishListChange(page: Page, kind: 'move' | 'remove') {
  if (kind === 'move') {
    await page.getByTestId('wishlist-move-to-cart-p2').click();
    return;
  }
  await page.getByTestId('wishlist-remove-p2').click();
  await page.getByTestId('wishlist-remove-p2-confirm').click();
}

test('address form and pending mutation are isolated by user', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = gate();
  await page.route('**/api/users/*/addresses', route =>
    route.fulfill({ json: route.request().url().includes('/u1/') ? ADDRESSES : [] }));
  await page.route('**/api/users/u1/addresses/addr-1', async route => {
    await pending.wait;
    await route.fulfill({ json: ADDRESSES[0] });
  });
  await page.goto('/addresses');
  await page.getByTestId('address-edit-addr-1').click();
  await page.getByTestId('address-city').fill('Private draft');
  await page.getByTestId('address-submit').click();
  await switchTo(page, 'u3');
  await expect(page.getByTestId('addresses-empty')).toBeVisible();
  await expect(page.getByTestId('address-form')).toHaveCount(0);
  await page.getByTestId('address-add').click();
  await expect(page.getByTestId('address-city')).toHaveValue('');
  pending.release();
  await expect(page.getByTestId('address-form')).toBeVisible();
  await expect(page.getByTestId('addresses-toast')).toHaveCount(0);
  await expect(page.getByTestId('address-submit')).toBeEnabled();
  await switchTo(page, 'u1');
  await expect(page.getByTestId('address-form')).toHaveCount(0);
  await expect(page.getByTestId('address-addr-1')).toBeVisible();
});

test('cart mutations block all conflicting controls until the whole cart response arrives', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  const pending = gate();
  const cart = { ...CART, items: [...CART.items, { productId: 'p2', name: 'Gold Necklace', price: 15000, quantity: 1, currency: 'INR' }],
    subtotal: 17999, savedForLater: [{ productId: 'p3', name: 'Diya', price: 999, quantity: 1, currency: 'INR' }] };
  await page.route('**/api/cart/u1', route => route.fulfill({ json: cart }));
  await page.route('**/api/cart/u1/items/p1', async route => {
    await pending.wait;
    await route.fulfill({ json: { ...cart, items: [{ ...cart.items[0], quantity: 2 }, cart.items[1]], subtotal: 20998 } });
  });
  await page.route('**/api/cart/u1/items/p2', route =>
    route.fulfill({ json: { ...cart, items: [{ ...cart.items[0], quantity: 2 }], subtotal: 5998 } }));
  await page.goto('/cart');
  await page.getByTestId('qty-increase-p1').click();
  for (const id of ['qty-increase-p1', 'qty-increase-p2', 'remove-p1', 'remove-p2', 'save-for-later-p1',
    'save-for-later-p2', 'move-to-cart-p3', 'remove-saved-p3', 'checkout-btn']) {
    await expect(page.getByTestId(id)).toBeDisabled();
  }
  await page.screenshot({ path: 'e2e/screenshots/cart-mutation-pending.png', fullPage: true });
  pending.release();
  await expect(page.getByTestId('qty-p1')).toHaveText('2');
  await expect(page.getByTestId('nav-cart-badge')).toHaveText('3');
  await expect(page.getByTestId('remove-p2')).toBeEnabled();
  await page.getByTestId('remove-p2').click();
  await expect(page.getByTestId('cart-item-p2')).toHaveCount(0);
  await expect(page.getByTestId('qty-p1')).toHaveText('2');
  await expect(page.getByTestId('nav-cart-badge')).toHaveText('2');
});

for (const kind of ['move', 'remove'] as const) {
  for (const fails of [false, true]) {
    test(`stale wishlist ${kind} ${fails ? 'failure' : 'success'} cannot affect the new persona`, async ({ page }) => {
      await mockAllApis(page);
      await injectCustomerPersona(page);
      const old = gate();
      const current = gate();
      const oldDone = gate();
      const endpoint = kind === 'move' ? 'move-to-cart' : '';
      await page.route(`**/api/wishlist/*/items/p2${endpoint ? `/${endpoint}` : ''}`, async route => {
        const isOld = route.request().url().includes('/u1/');
        await (isOld ? old.wait : current.wait);
        const list = { id: isOld ? 'u1' : 'u3', userId: isOld ? 'u1' : 'u3', items: [] };
        await route.fulfill(fails && isOld ? { status: 500, json: { error: 'Old failure' } } :
          { json: kind === 'move' ? { wishList: list, cart: { ...CART, items: [...CART.items, CART.items[0]] } } : list });
        if (isOld) oldDone.release();
      });
      await page.goto('/wishlist');
      await startWishListChange(page, kind);
      await switchTo(page, 'u3');
      await expect(page.getByTestId('wishlist-item-p2')).toBeVisible();
      await expect(page.getByTestId('nav-cart-badge')).toHaveText('1');
      await startWishListChange(page, kind);
      await expect(page.getByTestId('wishlist-remove-p2')).toBeDisabled();
      const oldResponse = page.waitForResponse(response => response.url().includes('/api/wishlist/u1/items/p2'));
      old.release();
      await oldDone.wait;
      await (await oldResponse).finished();
      await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 0)));
      await expect(page.getByTestId('wishlist-item-p2')).toBeVisible();
      await expect(page.getByTestId('wishlist-toast')).toHaveCount(0);
      await expect(page.getByTestId('nav-cart-badge')).toHaveText('1');
      await expect(page.getByTestId('wishlist-remove-p2')).toBeDisabled();
      current.release();
      await expect(page.getByTestId('wishlist-empty')).toBeVisible();
      await expect(page.getByTestId('wishlist-toast')).toBeVisible();
    });
  }
}
