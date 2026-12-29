import type { GiftCardBalance } from '../api/client';
import { useLocale } from '../i18n/LocaleContext';

/** Everything that was put on or taken off a gift card, with the balance after each entry. */
export default function GiftCardLedger({ card, testId }: { card: GiftCardBalance; testId: string }) {
  const { t, formatCurrency, formatDate } = useLocale();
  return (
    <div className="table-scroll">
      <table className="cart-table" data-testid={testId}>
        <thead>
          <tr><th>{t('giftCards.entry.date')}</th><th>{t('giftCards.entry.kind')}</th><th>{t('giftCards.entry.amount')}</th><th>{t('giftCards.entry.balance')}</th></tr>
        </thead>
        <tbody>
          {card.entries.map((entry, i) => (
            <tr key={i}>
              <td>{formatDate(entry.at)}</td>
              <td>{t(`giftCards.kind.${entry.kind}`)}{entry.orderId && ` (${entry.orderId.slice(0, 8)})`}</td>
              <td>{formatCurrency(entry.amount, card.currency)}</td>
              <td>{formatCurrency(entry.balanceAfter, card.currency)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
