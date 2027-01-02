import { expect, test } from '@playwright/test';
import { injectCustomerPersona, mockAllApis } from './helpers';

test('recovers a lost purchase response after reload without another charge', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [] }));
  const requests: Record<string, unknown>[] = [];
  await page.route('**/api/gift-cards', route => {
    const body = route.request().postDataJSON() as Record<string, unknown>;
    requests.push(body);
    if (!body.recoverOnly) return route.abort();
    return route.fulfill({ status: 201, json: { code: 'NKGC-ABCD-EFGH-JKLM-NPQR', card: {} } });
  });

  await page.goto('/gift-cards');
  await page.getByTestId('gift-card-method').selectOption('UPI');
  await page.getByTestId('gift-card-buy').click();
  await expect(page.getByTestId('gift-card-error')).toBeVisible();
  const storage = await page.evaluate(() => JSON.stringify(localStorage));
  expect(storage).not.toContain('NKGC-');
  expect(storage).not.toContain('cardNumber');
  expect(storage).not.toContain('cvv');

  await page.reload();
  await expect(page.getByTestId('gift-card-new-code')).toHaveText('NKGC-ABCD-EFGH-JKLM-NPQR');
  expect(requests.length).toBeGreaterThanOrEqual(2);
  expect(requests.filter(r => !r.recoverOnly)).toHaveLength(1);
  for (const recovery of requests.slice(1)) {
    expect(recovery.purchaseKey).toBe(requests[0].purchaseKey);
    expect(recovery.recoverOnly).toBe(true);
  }
  await page.getByRole('button', { name: 'I saved the code' }).click();
  expect(await page.evaluate(() => Object.keys(localStorage).some(k => k.startsWith('nakshatra.gift-purchase.')))).toBe(false);
});

test('concurrent tabs preserve each purchase when one code is acknowledged', async ({ page, context }) => {
  const second = await context.newPage();
  const requests: Record<string, unknown>[] = [];
  for (const tab of [page, second]) {
    await mockAllApis(tab);
    await injectCustomerPersona(tab);
    await tab.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [] }));
    await tab.route('**/api/gift-cards', route => {
      const body = route.request().postDataJSON() as Record<string, unknown>;
      requests.push(body);
      if (body.amount === 50 && !body.recoverOnly) return route.abort();
      return route.fulfill({ status: 201, json: { code: body.amount === 50 ? 'SECOND-CODE' : 'FIRST-CODE', card: {} } });
    });
    await tab.goto('/gift-cards');
    await tab.getByTestId('gift-card-method').selectOption('UPI');
  }

  await page.getByTestId('gift-card-buy').click();
  await expect(page.getByTestId('gift-card-new-code')).toHaveText('FIRST-CODE');
  await second.getByTestId('gift-card-amount').fill('50');
  await second.getByTestId('gift-card-buy').click();
  await expect(second.getByTestId('gift-card-error')).toBeVisible();
  const firstKey = requests[0].purchaseKey;
  const secondKey = requests[1].purchaseKey;
  expect(firstKey).not.toBe(secondKey);

  await page.getByRole('button', { name: 'I saved the code' }).click();
  await second.reload();
  await expect(second.getByTestId('gift-card-new-code')).toHaveText('SECOND-CODE');
  expect(requests.filter(r => r.recoverOnly).map(r => r.purchaseKey)).toContain(secondKey);
  expect(requests.filter(r => !r.recoverOnly)).toHaveLength(2);
  await second.getByRole('button', { name: 'I saved the code' }).click();
  expect(await second.evaluate(() => Object.keys(localStorage).filter(k => k.startsWith('nakshatra.gift-purchase.')))).toEqual([]);
});

test('recovers all retained purchases including the legacy single record', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [] }));
  const recovered: string[] = [];
  await page.route('**/api/gift-cards', route => {
    const body = route.request().postDataJSON() as { purchaseKey: string; recoverOnly?: boolean };
    expect(body.recoverOnly).toBe(true);
    recovered.push(body.purchaseKey);
    return route.fulfill({ status: 201, json: { code: body.purchaseKey, card: {} } });
  });
  await page.goto('/gift-cards');
  const keys = ['a'.repeat(64), 'b'.repeat(64), 'c'.repeat(64)];
  await page.evaluate(keys => {
    const prefix = 'nakshatra.gift-purchase.u1';
    const purchase = (purchaseKey: string) => JSON.stringify({ userId: 'u1', amount: 25, currency: 'USD', method: 'UPI', purchaseKey });
    localStorage.setItem(prefix, purchase(keys[0]));
    localStorage.setItem(`${prefix}.${keys[1]}`, purchase(keys[1]));
    localStorage.setItem(`${prefix}.${keys[2]}`, purchase(keys[2]));
  }, keys);

  await page.reload();
  for (let i = 0; i < keys.length; i++) {
    await expect(page.getByTestId('gift-card-new-code')).toBeVisible();
    await page.getByRole('button', { name: 'I saved the code' }).click();
  }
  expect([...new Set(recovered)].sort()).toEqual(keys);
  expect(await page.evaluate(() => Object.keys(localStorage).filter(k => k.startsWith('nakshatra.gift-purchase.')))).toEqual([]);
});

for (const legacyReplaced of [false, true]) {
  test(`acknowledging a retried legacy purchase ${legacyReplaced ? 'preserves a different legacy purchase' : 'removes both copies'}`, async ({ page }) => {
    await mockAllApis(page);
    await injectCustomerPersona(page);
    await page.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [] }));
    const requests: { purchaseKey: string; recoverOnly?: boolean }[] = [];
    await page.route('**/api/gift-cards', route => {
      const body = route.request().postDataJSON() as { purchaseKey: string; recoverOnly?: boolean };
      requests.push(body);
      if (body.recoverOnly) return route.fulfill({ status: 409, json: { error: 'Purchase needs a payment retry.' } });
      return route.fulfill({ status: 201, json: { code: 'LEGACY-CODE', card: {} } });
    });
    await page.goto('/gift-cards');
    const legacyKey = 'a'.repeat(64);
    const otherKey = 'b'.repeat(64);
    await page.evaluate(key => {
      localStorage.setItem('nakshatra.gift-purchase.u1', JSON.stringify({ userId: 'u1', amount: 25, currency: 'USD', method: 'UPI', purchaseKey: key }));
    }, legacyKey);
    await page.reload();
    await expect(page.getByTestId('gift-card-buy')).toBeEnabled();
    await page.getByTestId('gift-card-buy').click();
    await expect(page.getByTestId('gift-card-new-code')).toHaveText('LEGACY-CODE');
    expect(requests.filter(r => !r.recoverOnly).map(r => r.purchaseKey)).toEqual([legacyKey]);
    const records = await page.evaluate(key => ({
      legacy: localStorage.getItem('nakshatra.gift-purchase.u1'),
      keyed: localStorage.getItem(`nakshatra.gift-purchase.u1.${key}`),
    }), legacyKey);
    expect(records.legacy).not.toBeNull();
    expect(records.keyed).toBe(records.legacy);

    if (legacyReplaced) {
      await page.evaluate(key => {
        localStorage.setItem('nakshatra.gift-purchase.u1', JSON.stringify({ userId: 'u1', amount: 50, currency: 'USD', method: 'UPI', purchaseKey: key }));
      }, otherKey);
    }
    await page.getByRole('button', { name: 'I saved the code' }).click();
    const remaining = await page.evaluate(key => ({
      legacy: localStorage.getItem('nakshatra.gift-purchase.u1'),
      keyed: localStorage.getItem(`nakshatra.gift-purchase.u1.${key}`),
    }), legacyKey);
    expect(remaining.keyed).toBeNull();
    if (legacyReplaced) expect(JSON.parse(remaining.legacy!).purchaseKey).toBe(otherKey);
    else expect(remaining.legacy).toBeNull();
  });
}

test('another purchase can be recovered while the first needs reconciliation', async ({ page }) => {
  await mockAllApis(page);
  await injectCustomerPersona(page);
  await page.route('**/api/gift-cards/user/**', route => route.fulfill({ json: [] }));
  await page.route('**/api/gift-cards', route => {
    const body = route.request().postDataJSON() as { purchaseKey: string; recoverOnly?: boolean };
    expect(body.recoverOnly).toBe(true);
    if (body.purchaseKey.startsWith('a')) return route.fulfill({ status: 409, json: { error: 'Contact support.' } });
    return route.fulfill({ status: 201, json: { code: 'SECOND-CODE', card: {} } });
  });
  await page.goto('/gift-cards');
  await page.evaluate(() => {
    const prefix = 'nakshatra.gift-purchase.u1';
    const purchase = (purchaseKey: string) => JSON.stringify({ userId: 'u1', amount: 25, currency: 'USD', method: 'UPI', purchaseKey });
    localStorage.setItem(prefix, purchase('a'.repeat(64)));
    localStorage.setItem(`${prefix}.${'b'.repeat(64)}`, purchase('b'.repeat(64)));
  });
  await page.reload();
  await expect(page.getByTestId('gift-card-buy')).toBeEnabled();
  await page.getByRole('button', { name: 'Review another pending purchase' }).click();
  await expect(page.getByTestId('gift-card-new-code')).toHaveText('SECOND-CODE');
  await page.getByRole('button', { name: 'I saved the code' }).click();
  await expect(page.getByTestId('gift-card-buy')).toBeEnabled();
  expect(await page.evaluate(() => localStorage.getItem('nakshatra.gift-purchase.u1'))).not.toBeNull();
});

test('demo gift cards remain spendable without storing their codes', async ({ page }) => {
  await page.goto('http://localhost:5174/');
  await page.getByTestId('persona-switcher-btn').click();
  await page.getByTestId('persona-option-user-customer').click();
  await page.goto('http://localhost:5174/gift-cards');
  await page.getByTestId('gift-card-method').selectOption('UPI');
  await page.getByTestId('gift-card-buy').click();
  const code = (await page.getByTestId('gift-card-new-code').textContent())!;
  expect(code).toMatch(/^NKGC(-[2-9A-Z]{4}){4}$/);
  expect(await page.evaluate(() => JSON.stringify(localStorage))).not.toContain(code);

  await page.reload();
  await expect(page.getByTestId('gift-card-new-code')).toHaveText(code);
  await page.goto('http://localhost:5174/checkout?buyNow=prod-case&qty=1');
  await page.getByTestId('place-order-btn').click();
  await page.getByTestId('gift-card-input').fill(code);
  await page.getByTestId('gift-card-apply').click();
  await expect(page.getByTestId('gift-card-due')).toHaveText('$5.55');
  await page.getByTestId('payment-method').selectOption('UPI');
  await page.getByTestId('pay-btn').click();
  await expect(page.getByTestId('order-status-badge')).toContainText('Paid');
  expect(await page.evaluate(() => JSON.stringify(localStorage))).not.toContain(code);
});
