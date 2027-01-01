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
