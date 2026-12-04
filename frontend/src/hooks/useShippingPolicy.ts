import { useEffect, useState } from 'react';
import { getShippingPolicy } from '../api/client';
import type { ShippingPolicy } from '../api/client';

let pending: Promise<ShippingPolicy> | null = null;

// One request per page load, shared by every component; a failed request is retried by the next caller.
function loadPolicy() {
  if (!pending) {
    pending = getShippingPolicy().then(policy => {
      if (!Number.isFinite(policy?.freeShippingThreshold)) throw new Error('Unexpected shipping policy.');
      return policy;
    });
    pending.catch(() => { pending = null; });
  }
  return pending;
}

/** The order service's shipping policy, or null while it loads or when it cannot be read. */
export function useShippingPolicy() {
  const [policy, setPolicy] = useState<ShippingPolicy | null>(null);
  useEffect(() => {
    let current = true;
    loadPolicy().then(p => { if (current) setPolicy(p); }).catch(() => {});
    return () => { current = false; };
  }, []);
  return policy;
}
