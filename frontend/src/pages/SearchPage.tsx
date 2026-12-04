import { useState, useEffect, useRef } from 'react';
import type { FormEvent } from 'react';
import { useSearchParams } from 'react-router-dom';
import { searchProducts, addToCart, getCategories } from '../api/client';
import type { SearchResult, Product, SearchSort } from '../api/client';
import ProductCard from '../components/ProductCard';
import QuickViewDialog from '../components/QuickViewDialog';
import SuggestInput from '../components/SuggestInput';
import { usePersona } from '../context/PersonaContext';
import { useBadges } from '../context/BadgeContext';
import { useMiniCart } from '../context/miniCart';
import { useLocale } from '../i18n/LocaleContext';
import { useToast } from '../hooks/useToast';

const PAGE_SIZE = 12;
const FILTERS = ['q', 'category', 'minPrice', 'maxPrice', 'minRating', 'inStock', 'deals', 'sort'] as const;
const SORTS: SearchSort[] = ['price-asc', 'price-desc', 'rating', 'newest'];
const RATINGS = ['4', '3', '2', '1'];
type ChipKey = 'category' | 'minPrice' | 'maxPrice' | 'minRating' | 'inStock' | 'deals';

/** A text box's value while the shopper types; it follows the URL whenever that changes (back/forward, a removed chip). */
function useUrlDraft(value: string) {
  const [draft, setDraft] = useState(value);
  const [draftFor, setDraftFor] = useState(value);
  if (draftFor !== value) {
    setDraftFor(value);
    setDraft(value);
  }
  return [draft, setDraft] as const;
}

export default function SearchPage() {
  const { currentUser } = usePersona();
  const { syncCart } = useBadges();
  const { showAddedToCart } = useMiniCart();
  const { t, formatNumber } = useLocale();
  const { toast, showToast } = useToast();
  const [searchParams, setSearchParams] = useSearchParams();

  const q = searchParams.get('q') || '';
  const category = searchParams.get('category') || '';
  const minPrice = searchParams.get('minPrice') || '';
  const maxPrice = searchParams.get('maxPrice') || '';
  // Unknown values are ignored rather than sent on, since the service rejects an unknown sort.
  const minRating = RATINGS.find(r => r === searchParams.get('minRating')) ?? '';
  const sort = SORTS.find(s => s === searchParams.get('sort')) ?? '';
  const inStock = searchParams.get('inStock') === 'true';
  const deals = searchParams.get('deals') === 'true';
  const page = Math.max(1, Math.floor(Number(searchParams.get('page'))) || 1);
  const searchKey = `${q}|${category}|${minPrice}|${maxPrice}|${minRating}|${inStock}|${deals}|${sort}|${page}`;

  // Results remember which search they answer; until the current one arrives the page is loading.
  const [loaded, setLoaded] = useState<{ key: string; result: SearchResult | null }>({ key: '', result: null });
  const loading = loaded.key !== searchKey;
  const result = loaded.result;

  const [keywords, setKeywords] = useUrlDraft(q);
  const [categoryDraft, setCategoryDraft] = useUrlDraft(category);
  const [minPriceDraft, setMinPriceDraft] = useUrlDraft(minPrice);
  const [maxPriceDraft, setMaxPriceDraft] = useUrlDraft(maxPrice);
  const [quickView, setQuickView] = useState<Product | null>(null);
  const chipList = useRef<HTMLDivElement>(null);
  // Which chip was removed, so focus can move to its neighbour once the page has updated.
  const removedChip = useRef<number | null>(null);

  const [categories, setCategories] = useState<string[]>([]);
  useEffect(() => {
    let current = true;
    getCategories().then(c => { if (current) setCategories(c); }).catch(() => {});
    return () => { current = false; };
  }, []);

  useEffect(() => {
    let current = true;
    searchProducts({
      q: q || undefined,
      category: category || undefined,
      minPrice: minPrice ? Number(minPrice) : undefined,
      maxPrice: maxPrice ? Number(maxPrice) : undefined,
      minRating: minRating ? Number(minRating) : undefined,
      inStock: inStock || undefined,
      deals: deals || undefined,
      sort: sort || undefined,
      page,
      pageSize: PAGE_SIZE,
    })
      .then(r => { if (current) setLoaded({ key: searchKey, result: r }); })
      .catch(() => { if (current) setLoaded({ key: searchKey, result: null }); });
    return () => { current = false; };
  }, [q, category, minPrice, maxPrice, minRating, inStock, deals, sort, page, searchKey]);

  useEffect(() => {
    const index = removedChip.current;
    if (index === null) return;
    removedChip.current = null;
    const chips = chipList.current?.querySelectorAll<HTMLButtonElement>('.filter-chip');
    const next = chips?.length ? chips[Math.min(index, chips.length - 1)] : null;
    (next ?? document.getElementById('search-keywords'))?.focus();
  }, [searchKey]);

  function navigate(next: URLSearchParams) {
    if (next.toString() !== searchParams.toString()) setSearchParams(next);
  }

  // Changing a filter starts again from the first page.
  function setParam(key: string, val: string) {
    const p = new URLSearchParams(searchParams);
    if (val.trim()) p.set(key, val.trim()); else p.delete(key);
    if (p.get(key) !== searchParams.get(key)) p.delete('page');
    navigate(p);
  }

  function applyFilters(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    const p = new URLSearchParams();
    for (const key of FILTERS) {
      const val = String(form.get(key) ?? '').trim();
      if (val) p.set(key, val);
    }
    navigate(p);
  }

  // Clearing the filters keeps what was searched for and how it is sorted.
  function clearFilters() {
    const p = new URLSearchParams();
    if (q) p.set('q', q);
    if (sort) p.set('sort', sort);
    navigate(p);
    removedChip.current = 0;
  }

  function goToPage(next: number) {
    const p = new URLSearchParams(searchParams);
    if (next > 1) p.set('page', String(next)); else p.delete('page');
    navigate(p);
    window.scrollTo({ top: 0 });
  }

  async function handleAddToCart(p: Product) {
    if (!currentUser) return;
    try {
      const res = await addToCart(currentUser.id, p.id, 1);
      syncCart(res.cart);
      showAddedToCart(res.cart, [p.id]);
    } catch { showToast(t('home.addToCartFailed')); }
  }

  const totalPages = result ? Math.max(1, Math.ceil(result.total / (result.pageSize || PAGE_SIZE))) : 1;
  // Older services answer without facets; the page then simply shows no counts.
  const facets = result?.facets;
  const withCount = (label: string, count: number | undefined) =>
    count === undefined ? label : t('search.withCount', { label, count: formatNumber(count) });
  const priceLabel = (value: string) => (Number.isFinite(Number(value)) ? formatNumber(Number(value)) : value);
  const chips: { key: ChipKey; label: string }[] = [
    ...(category ? [{ key: 'category' as const, label: t('search.chip.category', { value: category }) }] : []),
    ...(minPrice ? [{ key: 'minPrice' as const, label: t('search.chip.minPrice', { value: priceLabel(minPrice) }) }] : []),
    ...(maxPrice ? [{ key: 'maxPrice' as const, label: t('search.chip.maxPrice', { value: priceLabel(maxPrice) }) }] : []),
    ...(minRating ? [{ key: 'minRating' as const, label: t('search.ratingAndUp', { stars: formatNumber(Number(minRating)) }) }] : []),
    ...(inStock ? [{ key: 'inStock' as const, label: t('search.inStockOnly') }] : []),
    ...(deals ? [{ key: 'deals' as const, label: t('search.dealsOnly') }] : []),
  ];

  function removeChip(key: ChipKey, index: number) {
    removedChip.current = index;
    setParam(key, '');
  }

  return (
    <div data-testid="search-page">
      <h1>{deals ? t('search.dealsTitle') : t('search.title')}</h1>
      <form className="search-filters" data-testid="search-filters" role="search" onSubmit={applyFilters}>
        <SuggestInput
          testId="search-q"
          name="q"
          aria-label={t('search.keywords')}
          placeholder={t('search.keywords')}
          value={keywords}
          onChange={setKeywords}
          onSelect={s => { setKeywords(s); setParam('q', s); }}
          onBlur={e => setParam('q', e.target.value)}
          id="search-keywords"
        />
        <input data-testid="search-category" name="category" list="search-category-options" aria-label={t('search.category')} placeholder={t('search.category')} value={categoryDraft} onChange={e => setCategoryDraft(e.target.value)} onBlur={e => setParam('category', e.target.value)} />
        <datalist id="search-category-options" data-testid="search-category-options">
          {categories.map(c => <option key={c} value={c} />)}
        </datalist>
        <input data-testid="search-min-price" name="minPrice" aria-label={t('search.minPrice')} placeholder={t('search.minPrice')} type="number" value={minPriceDraft} onChange={e => setMinPriceDraft(e.target.value)} onBlur={e => setParam('minPrice', e.target.value)} />
        <input data-testid="search-max-price" name="maxPrice" aria-label={t('search.maxPrice')} placeholder={t('search.maxPrice')} type="number" value={maxPriceDraft} onChange={e => setMaxPriceDraft(e.target.value)} onBlur={e => setParam('maxPrice', e.target.value)} />
        <button type="submit" data-testid="search-apply-btn">{t('search.apply')}</button>
        <div className="search-refinements">
          <label>
            {t('search.sortBy')}
            <select data-testid="search-sort" name="sort" value={sort} onChange={e => setParam('sort', e.target.value)}>
              <option value="">{t('search.sort.relevance')}</option>
              <option value="price-asc">{t('search.sort.priceAsc')}</option>
              <option value="price-desc">{t('search.sort.priceDesc')}</option>
              <option value="rating">{t('search.sort.rating')}</option>
              <option value="newest">{t('search.sort.newest')}</option>
            </select>
          </label>
          <label>
            {t('search.customerRating')}
            <select data-testid="search-min-rating" name="minRating" value={minRating} onChange={e => setParam('minRating', e.target.value)}>
              <option value="">{t('search.anyRating')}</option>
              {RATINGS.map(r => (
                <option key={r} value={r}>
                  {withCount(t('search.ratingAndUp', { stars: formatNumber(Number(r)) }), facets?.ratings.find(f => String(f.value) === r)?.count)}
                </option>
              ))}
            </select>
          </label>
          <label className="checkbox-label">
            <input type="checkbox" data-testid="search-in-stock" name="inStock" value="true" checked={inStock} onChange={e => setParam('inStock', e.target.checked ? 'true' : '')} />
            {withCount(t('search.inStockOnly'), facets?.inStock)}
          </label>
          <label className="checkbox-label">
            <input type="checkbox" data-testid="search-deals" name="deals" value="true" checked={deals} onChange={e => setParam('deals', e.target.checked ? 'true' : '')} />
            {withCount(t('search.dealsOnly'), facets?.deals)}
          </label>
        </div>
      </form>
      {facets && facets.categories.length > 0 && (
        <div className="facet-group" role="group" aria-labelledby="facet-category-title" data-testid="facet-categories">
          <span id="facet-category-title" className="facet-title">{t('search.category')}</span>
          {facets.categories.map(f => {
            const active = category.toLowerCase() === f.value.toLowerCase();
            return (
              <button
                key={f.value}
                type="button"
                className={active ? 'facet-option active' : 'facet-option'}
                data-testid={`facet-category-${f.value}`}
                aria-pressed={active}
                onClick={() => setParam('category', active ? '' : f.value)}
              >
                {f.value} <span className="facet-count">({formatNumber(f.count)})</span>
              </button>
            );
          })}
        </div>
      )}
      {chips.length > 0 && (
        <div className="filter-chips" ref={chipList} role="group" aria-label={t('search.activeFilters')} data-testid="filter-chips">
          {chips.map((chip, index) => (
            <button
              key={chip.key}
              type="button"
              className="filter-chip"
              data-testid={`filter-chip-${chip.key}`}
              aria-label={t('search.removeFilter', { filter: chip.label })}
              onClick={() => removeChip(chip.key, index)}
            >
              {chip.label} <span aria-hidden="true">✕</span>
            </button>
          ))}
          <button type="button" className="btn-link" data-testid="filter-clear-all" onClick={clearFilters}>{t('search.clearFilters')}</button>
        </div>
      )}
      <div className="toast-region" role="status" aria-live="polite">
        {toast && <div className="toast" data-testid="cart-toast">{toast}</div>}
      </div>
      {loading && (
        <div className="skeleton-grid" data-testid="search-loading" role="status" aria-label={t('home.loading')}>
          {Array.from({ length: 8 }, (_, i) => <div key={i} className="skeleton-card" />)}
        </div>
      )}
      {!loading && result && result.items.length === 0 && (
        <div className="empty-state" data-testid="search-empty">{t('search.noResults')}</div>
      )}
      <div data-testid="search-results" className="product-grid">
        {!loading && result?.items.map(p => (
          <ProductCard key={p.id} product={p} onAddToCart={currentUser ? handleAddToCart : undefined} onQuickView={setQuickView} showCompare />
        ))}
      </div>
      {result && <div data-testid="search-total">{t('search.total')}: {formatNumber(result.total)}</div>}
      {result && (totalPages > 1 || page > 1) && (
        <nav className="pagination" aria-label={t('search.pages')} data-testid="search-pagination">
          <button type="button" data-testid="search-prev" disabled={loading || page <= 1} onClick={() => goToPage(page - 1)}>
            {t('search.prev')}
          </button>
          <span data-testid="search-page-indicator">
            {t('search.pageOf', { page: formatNumber(page), total: formatNumber(totalPages) })}
          </span>
          <button type="button" data-testid="search-next" disabled={loading || page >= totalPages} onClick={() => goToPage(page + 1)}>
            {t('search.next')}
          </button>
        </nav>
      )}
      <QuickViewDialog product={quickView} onClose={() => setQuickView(null)} />
    </div>
  );
}
