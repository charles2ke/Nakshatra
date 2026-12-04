import { useEffect, useState } from 'react';
import { getForYou } from '../api/client';
import type { Product } from '../api/client';
import { useRecentlyViewedIds } from './useRecentlyViewed';

/**
 * "Inspired by your browsing history": in-stock products related to the ones the shopper opened recently
 * in this browser. Empty until the shopper has viewed something.
 */
export function useForYou(userId: string | undefined) {
  const viewed = useRecentlyViewedIds(userId);
  const [loaded, setLoaded] = useState<{ userId: string | undefined; viewed: string[]; products: Product[] }>({ userId: undefined, viewed: [], products: [] });

  useEffect(() => {
    if (viewed.length === 0) return;
    let current = true;
    getForYou(viewed)
      .then(products => { if (current) setLoaded({ userId, viewed, products }); })
      .catch(() => {});
    return () => { current = false; };
  }, [userId, viewed]);

  return loaded.userId === userId && loaded.viewed === viewed ? loaded.products : [];
}
