import { Fragment } from 'react';
import type { TaxLine } from '../api/client';
import { useLocale } from '../i18n/LocaleContext';

/** The taxes behind an order's tax total, as rows of a `summary-lines` list. The default rate needs no breakdown. */
export default function TaxLines({ taxLines, currency, testId }: { taxLines?: TaxLine[]; currency: string; testId: string }) {
  const { t, formatCurrency, formatNumber } = useLocale();
  return (taxLines ?? []).filter(line => line.jurisdiction).map(line => (
    <Fragment key={`${line.name}-${line.jurisdiction}`}>
      <dt className="tax-line">
        {t('tax.line', { name: line.name, rate: formatNumber(Number((line.rate * 100).toFixed(3))), place: line.jurisdiction })}
      </dt>
      <dd className="tax-line" data-testid={`${testId}-${line.name.toLowerCase().replace(/\s+/g, '-')}`}>{formatCurrency(line.amount, currency)}</dd>
    </Fragment>
  ));
}
