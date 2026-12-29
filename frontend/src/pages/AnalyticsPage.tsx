import { useEffect, useState } from 'react';
import { errorMessage, getAnalyticsReport, getVendors } from '../api/client';
import type { AnalyticsReport, CurrencySales, Vendor } from '../api/client';
import { usePersona } from '../context/PersonaContext';
import { useLocale } from '../i18n/LocaleContext';

const DAY = 86_400_000;
const PERIODS = [7, 30, 90];
/** Days are UTC, like the ones in the report. */
const daysAgo = (days: number) => new Date(Date.now() - days * DAY).toISOString().slice(0, 10);

export default function AnalyticsPage() {
  const { currentUser } = usePersona();
  const { t, formatNumber, formatCurrency } = useLocale();
  const [vendors, setVendors] = useState<Vendor[] | null>(null);
  const [vendorId, setVendorId] = useState<string | null>(null);
  const [days, setDays] = useState(30);
  // Remembers which filters it answers, so a slow reply never overwrites a newer one.
  const [loaded, setLoaded] = useState<{ key: string; report: AnalyticsReport | null; error: string } | null>(null);

  useEffect(() => {
    let current = true;
    getVendors().then(v => { if (current) setVendors(v); }).catch(() => { if (current) setVendors([]); });
    return () => { current = false; };
  }, []);

  // Users are not tied to a vendor yet, so a vendor starts on the first one and can switch; only admins see all at once.
  const isAdmin = currentUser?.persona === 'Admin';
  const selected = vendorId ?? (isAdmin ? '' : vendors?.[0]?.id ?? '');
  const ready = !!currentUser && vendors !== null && (isAdmin || !!selected);
  const key = ready ? `${selected}|${days}` : '';

  useEffect(() => {
    if (!key) return;
    let current = true;
    const [vendor, period] = key.split('|');
    getAnalyticsReport({ vendorId: vendor || undefined, from: daysAgo(Number(period) - 1), to: daysAgo(0) })
      .then(report => { if (current) setLoaded({ key, report, error: '' }); })
      .catch(e => { if (current) setLoaded({ key, report: null, error: errorMessage(e) }); });
    return () => { current = false; };
  }, [key]);

  if (!currentUser) return <div>{t('cart.noUser')}</div>;

  const report = loaded?.key === key ? loaded.report : null;
  const error = loaded?.key === key ? loaded.error : '';
  const percent = (fraction: number) => `${formatNumber(Number((fraction * 100).toFixed(1)))}%`;

  return (
    <div data-testid="analytics-page">
      <h1>{t('analytics.title')}</h1>
      <div className="setup-form">
        <select data-testid="analytics-vendor" aria-label={t('analytics.vendor')} value={selected} onChange={e => setVendorId(e.target.value)}>
          {isAdmin && <option value="">{t('analytics.allVendors')}</option>}
          {(vendors ?? []).map(v => <option key={v.id} value={v.id}>{v.name}</option>)}
        </select>
        <select data-testid="analytics-period" aria-label={t('analytics.period')} value={days} onChange={e => setDays(Number(e.target.value))}>
          {PERIODS.map(n => <option key={n} value={n}>{t('analytics.lastDays', { count: formatNumber(n) })}</option>)}
        </select>
      </div>
      {error && <div className="error" role="alert" data-testid="analytics-error">{error}</div>}
      {ready && !report && !error && <div>{t('orderDetail.loading')}</div>}
      {report && (
        <>
          <dl className="stat-grid">
            {[
              ['orders', formatNumber(report.paidOrders), t('analytics.ordersNote', { count: formatNumber(report.orders) })],
              ['conversion', percent(report.conversionRate), t('analytics.conversionNote', { buyers: formatNumber(report.buyers), shoppers: formatNumber(report.shoppers) })],
              ['returns', percent(report.returnRate), t('analytics.returnsNote', { returned: formatNumber(report.returnedOrders), delivered: formatNumber(report.deliveredOrders) })],
            ].map(([name, value, detail]) => (
              <div key={name} className="stat">
                <dt>{t(`analytics.${name}`)}</dt>
                <dd><strong data-testid={`analytics-${name}`}>{value}</strong><span className="choice-note">{detail}</span></dd>
              </div>
            ))}
          </dl>

          <h2>{t('analytics.sales')}</h2>
          <p className="choice-note">{t('analytics.salesNote')}</p>
          {report.sales.length === 0 && <div className="empty-state" data-testid="analytics-empty">{t('analytics.empty')}</div>}
          {report.sales.map(s => <SalesCard key={s.currency} sales={s} />)}

          {report.topProducts.length > 0 && (
            <>
              <h2>{t('analytics.topProducts')}</h2>
              <div className="table-scroll">
                <table className="cart-table" data-testid="analytics-top-products">
                  <thead><tr><th>{t('cart.col.product')}</th><th>{t('analytics.units')}</th><th>{t('analytics.sales')}</th></tr></thead>
                  <tbody>
                    {report.topProducts.map(p => (
                      <tr key={`${p.productId}-${p.currency}`}><td>{p.name}</td><td>{formatNumber(p.units)}</td><td>{formatCurrency(p.amount, p.currency)}</td></tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}
        </>
      )}
    </div>
  );
}

function SalesCard({ sales }: { sales: CurrencySales }) {
  const { t, formatCurrency, formatDay } = useLocale();
  const highest = Math.max(...sales.daily.map(d => d.amount), 0);
  return (
    <div className="invoice-card" data-testid={`analytics-sales-${sales.currency}`}>
      <dl className="summary-lines">
        <dt>{t('analytics.gross')}</dt><dd>{formatCurrency(sales.gross, sales.currency)}</dd>
        <dt>{t('analytics.refunded')}</dt><dd>−{formatCurrency(sales.refunded, sales.currency)}</dd>
        <dt className="summary-total">{t('analytics.net')}</dt><dd className="summary-total" data-testid={`analytics-net-${sales.currency}`}>{formatCurrency(sales.net, sales.currency)}</dd>
        <dt>{t('analytics.average')}</dt><dd>{formatCurrency(sales.averageOrderValue, sales.currency)}</dd>
      </dl>
      <div className="daily-chart" role="img" aria-label={t('analytics.chart', { currency: sales.currency })}>
        {sales.daily.map(d => (
          <span
            key={d.date}
            className="daily-bar"
            title={`${formatDay(d.date)}: ${formatCurrency(d.amount, sales.currency)}`}
            style={{ height: `${highest ? Math.max(2, d.amount / highest * 100) : 2}%` }}
          />
        ))}
      </div>
    </div>
  );
}
