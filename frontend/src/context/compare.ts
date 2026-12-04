import { createContext, useContext } from 'react';
import type { Product } from '../api/client';

/** More columns than this stop fitting side by side on a laptop screen. */
export const MAX_COMPARE = 4;

export type CompareItem = Pick<Product, 'id' | 'name' | 'imageUrl'>;

export interface CompareValue {
  items: CompareItem[];
  isComparing: (productId: string) => boolean;
  /** Adds the product, or takes it off the list if it is already there. Does nothing when the list is full. */
  toggle: (product: CompareItem) => void;
  remove: (productId: string) => void;
  clear: () => void;
}

export const CompareContext = createContext<CompareValue>({
  items: [],
  isComparing: () => false,
  toggle: () => {},
  remove: () => {},
  clear: () => {},
});

export const useCompare = () => useContext(CompareContext);
