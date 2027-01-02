/** Demo mode's copy of the order service's `CurrencyConverter` and `TaxCalculator`, with the same illustrative rates. */
import type { TaxLine } from './client';

/** Units per US dollar. */
export const RATES: Record<string, number> = { AUD: 1.52, CAD: 1.37, CNY: 7.15, EUR: 0.92, GBP: 0.78, INR: 84, JPY: 150, USD: 1 };

export const decimalsOf = (currency: string) =>
  (['BIF', 'CLP', 'DJF', 'GNF', 'JPY', 'KMF', 'KRW', 'MGA', 'PYG', 'RWF', 'UGX', 'VND', 'VUV', 'XAF', 'XOF', 'XPF']
    .includes(currency.toUpperCase()) ? 0 : 2);

/** Rounds halves away from zero; the small nudge undoes binary fractions such as 1.005 being stored as 1.00499…. */
export const roundTo = (n: number, decimals: number) =>
  Math.sign(n) * Math.round(Math.abs(n) * 10 ** decimals + 1e-7) / 10 ** decimals;

/**
 * The money rules of one checkout: fees and coupon amounts are plain numbers for an order whose lines already
 * share its currency, and US dollars to convert once a line had to be converted.
 */
export interface Money { currency: string; decimals: number; fromBase: (amount: number) => number }

export const unconverted = (currency: string): Money => {
  const decimals = decimalsOf(currency);
  return { currency, decimals, fromBase: amount => roundTo(amount, decimals) };
};
export function moneyFor(currency: string): Money {
  const decimals = decimalsOf(currency);
  return { currency, decimals, fromBase: amount => roundTo(amount * RATES[currency], decimals) };
}

/** Parses "CODE percent CODE percent …" into fractions. */
const table = (source: string) => {
  const parts = source.split(' ');
  return Object.fromEntries(parts.filter((_, i) => i % 2 === 0).map((code, i) => [code, Number(parts[i * 2 + 1]) / 100])) as Record<string, number>;
};
/** Parses "CODE Name|…" into a lookup from the lower-case name to the code. */
const names = (source: string) => new Map(source.split('|').map(entry => {
  const space = entry.indexOf(' ');
  return [entry.slice(space + 1).toLowerCase(), entry.slice(0, space)] as const;
}));

const DEFAULT_RATE = 0.08;
const US_STATES = table(
  'AL 4 AK 0 AZ 5.6 AR 6.5 CA 7.25 CO 2.9 CT 6.35 DC 6 DE 0 FL 6 GA 4 HI 4 ID 6 IL 6.25 IN 7 IA 6 KS 6.5 KY 6 LA 5 ME 5.5 MD 6 '
  + 'MA 6.25 MI 6 MN 6.875 MS 7 MO 4.225 MT 0 NE 5.5 NV 6.85 NH 0 NJ 6.625 NM 4.875 NY 4 NC 4.75 ND 5 OH 5.75 OK 4.5 OR 0 PA 6 '
  + 'RI 7 SC 6 SD 4.2 TN 7 TX 6.25 UT 6.1 VT 6 VA 5.3 WA 6.5 WV 6 WI 5 WY 4');
const VAT = table(
  'AT 20 BE 21 BG 20 HR 25 CY 19 CZ 21 DK 25 EE 24 FI 25.5 FR 20 DE 19 GR 24 HU 27 IE 23 IT 22 LV 21 LT 21 LU 17 MT 18 NL 21 '
  + 'PL 23 PT 23 RO 21 SK 23 SI 22 ES 21 SE 25 GB 20');
const CANADA_HST = table('ON 13 NB 15 NL 15 NS 14 PE 15');
const CANADA_PST = table('BC 7 MB 7 QC 9.975 SK 6');
const INDIA_SELLER_STATE = 'KA';

const COUNTRIES = names(
  'US USA|US U.S.|US U.S.A.|US United States|US United States of America|GB UK|GB United Kingdom|GB Great Britain|GB England|GB Scotland|GB Wales|'
  + 'IN India|CA Canada|AT Austria|BE Belgium|BG Bulgaria|HR Croatia|CY Cyprus|CZ Czechia|CZ Czech Republic|DK Denmark|EE Estonia|FI Finland|'
  + 'FR France|DE Germany|DE Deutschland|GR Greece|HU Hungary|IE Ireland|IT Italy|LV Latvia|LT Lithuania|LU Luxembourg|MT Malta|NL Netherlands|'
  + 'PL Poland|PT Portugal|RO Romania|SK Slovakia|SI Slovenia|ES Spain|SE Sweden');
const REGIONS: Record<string, Map<string, string>> = {
  US: names(
    'AL Alabama|AK Alaska|AZ Arizona|AR Arkansas|CA California|CO Colorado|CT Connecticut|DC District of Columbia|DE Delaware|FL Florida|GA Georgia|'
    + 'HI Hawaii|ID Idaho|IL Illinois|IN Indiana|IA Iowa|KS Kansas|KY Kentucky|LA Louisiana|ME Maine|MD Maryland|MA Massachusetts|MI Michigan|'
    + 'MN Minnesota|MS Mississippi|MO Missouri|MT Montana|NE Nebraska|NV Nevada|NH New Hampshire|NJ New Jersey|NM New Mexico|NY New York|'
    + 'NC North Carolina|ND North Dakota|OH Ohio|OK Oklahoma|OR Oregon|PA Pennsylvania|RI Rhode Island|SC South Carolina|SD South Dakota|'
    + 'TN Tennessee|TX Texas|UT Utah|VT Vermont|VA Virginia|WA Washington|WV West Virginia|WI Wisconsin|WY Wyoming'),
  CA: names(
    'ON Ontario|NB New Brunswick|NL Newfoundland and Labrador|NS Nova Scotia|PE Prince Edward Island|BC British Columbia|MB Manitoba|QC Quebec|'
    + 'SK Saskatchewan|AB Alberta'),
  IN: names('KA Karnataka|MH Maharashtra|DL Delhi|TN Tamil Nadu|TS Telangana|GJ Gujarat|WB West Bengal|UP Uttar Pradesh|KL Kerala'),
};

const normalizeCountry = (country?: string) => {
  const value = country?.trim() ?? '';
  return COUNTRIES.get(value.toLowerCase()) ?? (/^[a-z]{2}$/i.test(value) ? value.toUpperCase() : '');
};
const normalizeRegion = (country: string, region?: string) => {
  const value = region?.trim() ?? '';
  return REGIONS[country]?.get(value.toLowerCase()) ?? (/^[a-z]{2,3}$/i.test(value) ? value.toUpperCase() : '');
};

/** Taxes on top of the prices; `services` is delivery and gift wrap, which the US leaves untaxed here. */
export function taxesFor(country: string | undefined, region: string | undefined, goods: number, services: number, decimals: number) {
  const taxCountry = normalizeCountry(country);
  const taxRegion = normalizeRegion(taxCountry, region);
  const everything = roundTo(goods + services, 2);
  const line = (name: string, jurisdiction: string, rate: number, taxable: number): TaxLine =>
    ({ name, jurisdiction, rate, taxableAmount: taxable, amount: roundTo(taxable * rate, decimals) });
  const place = taxRegion ? `${taxCountry}-${taxRegion}` : taxCountry;

  let taxLines: TaxLine[];
  if (taxCountry === 'US') {
    taxLines = [line('Sales tax', place, US_STATES[taxRegion] ?? DEFAULT_RATE, goods)];
  } else if (taxCountry === 'IN') {
    taxLines = taxRegion === INDIA_SELLER_STATE
      ? [line('CGST', 'IN', 0.09, everything), line('SGST', place, 0.09, everything)]
      : [line('IGST', 'IN', 0.18, everything)];
  } else if (taxCountry === 'CA' && taxRegion in CANADA_HST) {
    taxLines = [line('HST', place, CANADA_HST[taxRegion], everything)];
  } else if (taxCountry === 'CA') {
    taxLines = [line('GST', 'CA', 0.05, everything)];
    if (taxRegion in CANADA_PST) taxLines.push(line(taxRegion === 'QC' ? 'QST' : 'PST', place, CANADA_PST[taxRegion], everything));
  } else if (taxCountry in VAT) {
    taxLines = [line('VAT', taxCountry, VAT[taxCountry], everything)];
  } else {
    // Destinations without a rate keep the default instead of silently charging no tax.
    return { taxLines: [line('Tax', '', DEFAULT_RATE, goods)], taxCountry: '', taxRegion: '' };
  }
  return { taxLines, taxCountry, taxRegion };
}
