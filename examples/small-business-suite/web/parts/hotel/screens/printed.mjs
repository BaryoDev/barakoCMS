import { useEffect, useMemo, useState } from '../../../shell/kit.mjs';
import { storage } from '../../../shell/storage.mjs';

const KEEP_DAYS = 120;
const prefix = 'printed:';

function prune() {
  for (const key of storage.keys(prefix)) if (Date.now() - (storage.get(key)?.at ?? 0) > KEEP_DAYS * 86400000) storage.remove(key);
}

/**
 * The word COPY for a paper that this device already printed. paper is null for a list, which is never a copy, or { id, stamp }: whose
 * paper it is, and what is on it. A bill with a new charge is a new paper; the same bill again is a copy.
 */
export function useCopyMark(ctx, name, paper) {
  const key = paper && `${prefix}${ctx.tenant.id}:${name}:${paper.id}`;
  const stamp = paper && JSON.stringify(paper.stamp);
  const before = useMemo(() => Boolean(key) && storage.get(key)?.stamp === stamp, [key, stamp]);
  const [again, setAgain] = useState(null);
  useEffect(() => {
    if (!key) return undefined;
    const printed = () => { prune(); storage.set(key, { at: Date.now(), stamp }); setAgain(stamp); };
    window.addEventListener('afterprint', printed);
    return () => window.removeEventListener('afterprint', printed);
  }, [key, stamp]);
  return before || (again !== null && again === stamp) ? 'COPY' : '';
}

export const withCopy = (number, mark) => [number, mark].filter(Boolean).join('  ') || undefined;
