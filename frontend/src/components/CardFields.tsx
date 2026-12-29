import type { CardDetails } from '../api/client';
import { useLocale } from '../i18n/LocaleContext';

const FIELDS = [
  { key: 'cardNumber', testId: 'card-number', labelKey: 'checkout.card.number' },
  { key: 'cardHolder', testId: 'card-holder', labelKey: 'checkout.card.holder' },
  { key: 'expiry', testId: 'card-expiry', labelKey: 'checkout.card.expiry' },
  { key: 'cvv', testId: 'card-cvv', labelKey: 'checkout.card.cvv' },
] as const;

export default function CardFields({ card, onChange }: { card: CardDetails; onChange: (card: CardDetails) => void }) {
  const { t } = useLocale();
  return (
    <div data-testid="card-fields" className="card-fields">
      {FIELDS.map(({ key, testId, labelKey }) => (
        <input
          key={key}
          data-testid={testId}
          aria-label={t(labelKey)}
          placeholder={t(labelKey)}
          value={card[key] ?? ''}
          onChange={e => onChange({ ...card, [key]: e.target.value })}
        />
      ))}
    </div>
  );
}
