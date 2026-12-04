import { useLocale } from '../i18n/LocaleContext';
import { useShippingPolicy } from '../hooks/useShippingPolicy';

interface Props { subtotal: number; currency: string; testId: string; }

/**
 * How close the cart is to free standard shipping. Coupons are applied at checkout, so this measures the
 * subtotal before discounts. Shows nothing until the shipping policy has loaded.
 */
export default function FreeShippingProgress({ subtotal, currency, testId }: Props) {
  const { t, formatCurrency } = useLocale();
  const policy = useShippingPolicy();
  if (!policy) return null;

  const threshold = policy.freeShippingThreshold;
  const remaining = Math.max(0, threshold - subtotal);
  const qualified = remaining <= 0;
  const percent = qualified ? 100 : Math.max(0, Math.min(99, Math.floor((subtotal / threshold) * 100)));
  const labelId = `${testId}-label`;

  return (
    <div className={qualified ? 'free-shipping qualified' : 'free-shipping'} data-testid={testId}>
      <p id={labelId} className="free-shipping-text" data-testid={`${testId}-text`}>
        {qualified
          ? t('checkout.freeShippingQualified')
          : t('checkout.freeShippingAddMore', { amount: formatCurrency(remaining, currency) })}
      </p>
      <div className="free-shipping-track" role="progressbar" aria-labelledby={labelId} aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent}>
        <span className="free-shipping-fill" style={{ width: `${percent}%` }} />
      </div>
    </div>
  );
}
