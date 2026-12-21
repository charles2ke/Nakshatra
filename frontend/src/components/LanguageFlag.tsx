import type { ReactNode } from 'react';
import type { Locale } from '../i18n/LocaleContext';

// Flags are drawn as SVG rather than emoji, which Windows shows as two letters ("GB") instead of a flag.
// Each language uses the flag of the country it is best known from; the menu still lists the language name.

function star(cx: number, cy: number, r: number): string {
  return Array.from({ length: 10 }, (_, i) => {
    const radius = i % 2 ? r * 0.38 : r;
    const angle = -Math.PI / 2 + (i * Math.PI) / 5;
    return `${(cx + radius * Math.cos(angle)).toFixed(2)},${(cy + radius * Math.sin(angle)).toFixed(2)}`;
  }).join(' ');
}

const vertical = (a: string, b: string, c: string) => (
  <><rect width="10" height="20" fill={a} /><rect x="10" width="10" height="20" fill={b} /><rect x="20" width="10" height="20" fill={c} /></>
);
const horizontal = (a: string, b: string, c: string, middle = 20 / 3) => {
  const edge = (20 - middle) / 2;
  return <><rect width="30" height={edge} fill={a} /><rect y={edge} width="30" height={middle} fill={b} /><rect y={edge + middle} width="30" height={edge} fill={c} /></>;
};

const FLAGS: Record<Locale, ReactNode> = {
  bn: <><rect width="30" height="20" fill="#006a4e" /><circle cx="13.5" cy="10" r="6" fill="#f42a41" /></>,
  de: horizontal('#000', '#dd0000', '#ffce00'),
  en: (
    <svg viewBox="0 0 60 30" width="30" height="20" preserveAspectRatio="xMidYMid slice">
      <rect width="60" height="30" fill="#012169" />
      <path d="M0,0 L60,30 M60,0 L0,30" stroke="#fff" strokeWidth="6" />
      <path d="M0,0 L60,30 M60,0 L0,30" stroke="#c8102e" strokeWidth="2" />
      <path d="M30,0 V30 M0,15 H60" stroke="#fff" strokeWidth="10" />
      <path d="M30,0 V30 M0,15 H60" stroke="#c8102e" strokeWidth="6" />
    </svg>
  ),
  es: horizontal('#aa151b', '#f1bf00', '#aa151b', 10),
  fr: vertical('#002395', '#fff', '#ed2939'),
  ga: vertical('#169b62', '#fff', '#ff883e'),
  hi: (
    <>
      {horizontal('#ff9933', '#fff', '#138808')}
      <circle cx="15" cy="10" r="2.6" fill="none" stroke="#000080" strokeWidth="0.6" />
      <circle cx="15" cy="10" r="0.6" fill="#000080" />
    </>
  ),
  it: vertical('#009246', '#fff', '#ce2b37'),
  zh: (
    <>
      <rect width="30" height="20" fill="#de2910" />
      <polygon points={star(5, 5, 3)} fill="#ffde00" />
      {[[10, 2], [12, 4], [12, 7], [10, 9]].map(([x, y]) => <polygon key={`${x}-${y}`} points={star(x, y, 1)} fill="#ffde00" />)}
    </>
  ),
};

/** The flag shown for a language. It is decorative: the control around it names the language. */
export default function LanguageFlag({ locale }: { locale: Locale }) {
  return (
    <svg className="lang-flag" viewBox="0 0 30 20" width="24" height="16" aria-hidden="true" focusable="false" data-testid={`lang-flag-${locale}`}>
      {FLAGS[locale]}
    </svg>
  );
}
