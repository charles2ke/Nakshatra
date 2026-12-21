import { Link } from 'react-router-dom';
import { useLocale } from '../i18n/LocaleContext';
import type { Product } from '../api/client';
import PriceTag from './PriceTag';
import StarRating from './StarRating';
import StockNotice from './StockNotice';
import CompareToggle from './CompareToggle';
import placeholder from '../product-placeholder.svg';

interface Props {
  product: Product;
  onAddToCart?: (p: Product) => void;
  /** Offers a "Quick view" button that opens the product without leaving the page. */
  onQuickView?: (p: Product) => void;
  /** Offers a "Compare" checkbox that adds the product to the comparison list. */
  showCompare?: boolean;
}

export default function ProductCard({ product, onAddToCart, onQuickView, showCompare }: Props) {
  const { t } = useLocale();
  const reviewCount = product.reviewCount ?? 0;
  return (
    <div className="product-card" data-testid={`product-card-${product.id}`}>
      <Link to={`/product/${product.id}`}>
        <img src={product.imageUrl || placeholder} alt={product.name} className={product.imageUrl ? 'product-img' : 'product-img is-placeholder'} />
        <div className="product-name">{product.name}</div>
        {reviewCount > 0 && <StarRating rating={product.averageRating ?? 0} count={reviewCount} testId={`card-rating-${product.id}`} />}
        <PriceTag product={product} testId={`card-price-${product.id}`} />
        <div className="product-category">{product.category}</div>
        <StockNotice stock={product.stock} onlyWhenLow testId={`card-stock-${product.id}`} />
      </Link>
      {(onQuickView || showCompare) && (
        <div className="card-actions">
          {onQuickView && (
            <button
              type="button"
              className="btn-quick-view"
              data-testid={`quick-view-${product.id}`}
              aria-haspopup="dialog"
              aria-label={t('quickView.openFor', { name: product.name })}
              onClick={() => onQuickView(product)}
            >
              {t('quickView.open')}
            </button>
          )}
          {showCompare && <CompareToggle product={product} />}
        </div>
      )}
      {onAddToCart && (
        <button className="btn-add-cart" data-testid={`add-to-cart-${product.id}`} onClick={() => onAddToCart(product)} disabled={product.stock <= 0}>
          {t('product.addToCart')}
        </button>
      )}
    </div>
  );
}
