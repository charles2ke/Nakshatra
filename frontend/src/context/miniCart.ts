import { createContext, useContext } from 'react';
import type { Cart } from '../api/client';

export interface MiniCartValue {
  /** Slides out the mini-cart showing `cart`, with the lines for `addedIds` marked as just added. */
  showAddedToCart: (cart: Cart, addedIds: string[], returnFocus?: HTMLElement) => void;
}

export const MiniCartContext = createContext<MiniCartValue>({ showAddedToCart: () => {} });

export const useMiniCart = () => useContext(MiniCartContext);
