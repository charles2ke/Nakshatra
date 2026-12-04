import { useCallback, useEffect, useMemo, useState } from 'react';
import type { ReactNode } from 'react';
import { usePersona } from '../context/PersonaContext';
import { CompareContext, MAX_COMPARE } from '../context/compare';
import type { CompareItem } from '../context/compare';

const storageKey = (userId: string | undefined) => `nakshatra_compare_${userId ?? 'guest'}`;

function readItems(userId: string | undefined): CompareItem[] {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(storageKey(userId)) ?? '[]');
    if (!Array.isArray(parsed)) return [];
    return parsed
      .filter((i): i is CompareItem => !!i && typeof i.id === 'string' && typeof i.name === 'string')
      .map(i => ({ id: i.id, name: i.name, imageUrl: typeof i.imageUrl === 'string' ? i.imageUrl : '' }))
      .slice(0, MAX_COMPARE);
  } catch { return []; }
}

/** The products picked for side-by-side comparison, kept per shopper in this browser. */
export default function CompareProvider({ children }: { children: ReactNode }) {
  const { currentUser } = usePersona();
  const userId = currentUser?.id;
  const [list, setList] = useState(() => ({ userId, items: readItems(userId) }));
  if (list.userId !== userId) setList({ userId, items: readItems(userId) });

  useEffect(() => {
    try { localStorage.setItem(storageKey(list.userId), JSON.stringify(list.items)); } catch { /* storage is full or disabled */ }
  }, [list]);

  const toggle = useCallback((product: CompareItem) => setList(prev => {
    if (prev.items.some(i => i.id === product.id)) return { ...prev, items: prev.items.filter(i => i.id !== product.id) };
    if (prev.items.length >= MAX_COMPARE) return prev;
    return { ...prev, items: [...prev.items, { id: product.id, name: product.name, imageUrl: product.imageUrl }] };
  }), []);
  const remove = useCallback((productId: string) => setList(prev => ({ ...prev, items: prev.items.filter(i => i.id !== productId) })), []);
  const clear = useCallback(() => setList(prev => ({ ...prev, items: [] })), []);

  const value = useMemo(() => ({
    items: list.items,
    isComparing: (productId: string) => list.items.some(i => i.id === productId),
    toggle,
    remove,
    clear,
  }), [list.items, toggle, remove, clear]);

  return <CompareContext.Provider value={value}>{children}</CompareContext.Provider>;
}
