import { useNavigate } from 'react-router-dom';
import { MAX_COMPARE, useCompare } from '../context/compare';
import { useLocale } from '../i18n/LocaleContext';

/** Pinned to the bottom of the page while products are picked for comparison. */
export default function CompareTray() {
  const { t, formatNumber } = useLocale();
  const { items, remove, clear } = useCompare();
  const navigate = useNavigate();
  const ready = items.length >= 2;

  return (
    <section className="compare-tray" data-testid="compare-tray" aria-labelledby="compare-tray-title">
      <h2 id="compare-tray-title" className="compare-tray-title">
        {t('compare.trayTitle', { count: formatNumber(items.length), max: formatNumber(MAX_COMPARE) })}
      </h2>
      <ul className="compare-tray-items">
        {items.map(item => (
          <li key={item.id} className="compare-tray-item" data-testid={`compare-tray-item-${item.id}`}>
            <span className="compare-tray-name">{item.name}</span>
            <button
              type="button"
              className="compare-tray-remove"
              data-testid={`compare-tray-remove-${item.id}`}
              aria-label={t('compare.removeItem', { name: item.name })}
              onClick={() => remove(item.id)}
            >✕</button>
          </li>
        ))}
      </ul>
      <div className="compare-tray-actions">
        {!ready && <span id="compare-tray-hint" className="compare-tray-hint" data-testid="compare-tray-hint">{t('compare.pickMore')}</span>}
        <button
          type="button"
          className="btn-primary"
          data-testid="compare-tray-go"
          disabled={!ready}
          aria-describedby={ready ? undefined : 'compare-tray-hint'}
          onClick={() => navigate('/compare')}
        >{t('compare.go')}</button>
        <button type="button" className="btn-link" data-testid="compare-tray-clear" onClick={clear}>{t('compare.clear')}</button>
      </div>
    </section>
  );
}
