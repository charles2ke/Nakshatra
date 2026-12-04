import { useEffect, useState } from 'react';
import { getForYou } from '../api/client';
import type { Product } from '../api/client';
import { readRecentlyViewedIds } from './useRecentlyViewed';

/**
 * "Inspired by your browsing history": in-stock products related to the ones the shopper opened recently
 * in this browser. Empty until the shopper has viewed something.
 */
export function useForYou(userId: string | undefined) {
  const [loaded, setLoaded] = useState<{ userId: string | undefined; products: Product[] }>({ userId: undefined, products: [] });

  useEffect(() => {
    const viewed = readRecentlyViewedIds(userId);
    if (viewed.length === 0) return;
    let current = true;
    getForYou(viewed)
      .then(products => { if (current) setLoaded({ userId, products }); })
      .catch(() => {});
    return () => { current = false; };
  }, [userId]);

  return loaded.userId === userId ? loaded.products : [];
}
