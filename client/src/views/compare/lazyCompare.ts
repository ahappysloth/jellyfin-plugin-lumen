import { loadStyles } from '../../util/loadStyles';

type CompareModule = typeof import('./CompareDialog');

let loading: Promise<CompareModule> | null = null;

/**
 * "Compare with original" is a file of its own (./CompareDialog.tsx) with its stylesheet, loaded as an administrator
 * picks it: only the item menu imports this. A failed load is asked for again next time.
 */
export function loadCompare(): Promise<CompareModule> {
  loading ??= Promise.all([import('./CompareDialog'), loadStyles('lumen-compare.css')]).then(
    ([module]) => module,
    (error: unknown) => {
      loading = null;
      throw error;
    },
  );
  return loading;
}
