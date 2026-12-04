import { MAX_COMPARE, useCompare } from '../context/compare';
import type { CompareItem } from '../context/compare';
import { useLocale } from '../i18n/LocaleContext';

/** A "Compare" checkbox that adds the product to, or takes it off, the comparison list. */
export default function CompareToggle({ product }: { product: CompareItem }) {
  const { t, formatNumber } = useLocale();
  const { items, isComparing, toggle } = useCompare();
  const checked = isComparing(product.id);
  const full = !checked && items.length >= MAX_COMPARE;
  return (
    <label className={full ? 'compare-toggle is-disabled' : 'compare-toggle'} title={full ? t('compare.full', { max: formatNumber(MAX_COMPARE) }) : undefined}>
      <input
        type="checkbox"
        data-testid={`compare-toggle-${product.id}`}
        aria-label={t('compare.toggleFor', { name: product.name })}
        checked={checked}
        disabled={full}
        onChange={() => toggle(product)}
      />
      <span>{t('compare.toggle')}</span>
    </label>
  );
}
