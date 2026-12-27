import { useEffect, useRef } from 'preact/hooks';
import type { AdminApi, LumenConfig, Option } from './adminApi';
import { libraryKey } from './configModel';
import { Card } from './controls';
import { optimizeSettings, POLL_MS, usePolled } from './OptimizeSettings';
import { formatBytes, formatFiles } from './storageFormat';

/**
 * Storage's pointer to the Optimize tab: whether the optimizer is on, and about what it would do as it is saved now
 * (what the server goes by, not an unsaved choice on the other tab). It only reads; every control is on Optimize.
 */
export function OptimizeSummary({
  api,
  saved,
  libraries = [],
  librariesFailed = false,
  active = true,
  onOpen,
  pollMs = POLL_MS,
}: {
  api: AdminApi;
  /** The configuration as last saved. */
  saved: LumenConfig;
  /** The server's libraries: a chosen one that's no longer among them isn't counted. */
  libraries?: Option[];
  /** The libraries couldn't be loaded, so nothing is known of which still exist. */
  librariesFailed?: boolean;
  /** Its tab is the open one. Hidden, it asks nothing; shown again, it asks afresh. */
  active?: boolean;
  /** Opens the Optimize tab. */
  onOpen: () => void;
  pollMs?: number;
}) {
  const settings = optimizeSettings(saved);
  const rootRef = useRef<HTMLDivElement>(null);
  const chosen = settings.libraries.join(',');
  const { hd, uhd } = settings.limits;
  const asked = `${settings.codec}|${settings.quality}|${hd}|${uhd}|${chosen}`;
  const preview = usePolled(
    rootRef,
    async () => ({
      ...(await api.getOptimizePreview(
        settings.codec,
        settings.libraries,
        settings.quality,
        settings.limits,
      )),
      asked,
    }),
    (p) => active && p.State === 'Computing',
    asked,
    pollMs,
  );
  // A run on the Optimize tab changes what's left to do, and nothing here hears of it: coming back asks again (and
  // tries again after a request that failed).
  const wasActive = useRef(active);
  useEffect(() => {
    if (active && !wasActive.current) preview.reload();
    wasActive.current = active;
  }, [active]);

  // Only an answer for the format, quality, data rates and libraries saved now is shown: the last one may still be for other ones.
  const current = preview.value?.asked === asked ? preview.value : null;
  const total = current?.State === 'Ready' ? (current.Preview?.Candidates ?? null) : null;
  // Ready without numbers is a scan that was stopped (Jellyfin shutting down): nothing more is coming by itself.
  const waiting = !preview.failed && (!current || current.State === 'Computing');
  const copies = settings.location === 'folder';
  const here = librariesFailed
    ? settings.libraries.length
    : settings.libraries.filter((key) => libraries.some((l) => libraryKey(l.id) === key)).length;
  const state = !settings.enabled
    ? 'The optimizer is off.'
    : settings.libraries.length === 0
      ? 'The optimizer is on with no library turned on, so nothing is optimized.'
      : here === 0
        ? 'The optimizer is on, but no library turned on for it is in Jellyfin any more, so nothing is optimized.'
        : settings.location === ''
          ? 'The optimizer is on, but the saved choice of where optimized files go isn’t one Lumen knows, so nothing is optimized.'
          : `The optimizer is on for ${here} ${here === 1 ? 'library' : 'libraries'}.`;

  return (
    <Card
      title="Optimize"
      intro="Re-encodes the videos that would be much smaller. The estimate, the settings and the results are on the Optimize tab."
    >
      <div ref={rootRef} class="lmna-optimize-summary" aria-busy={waiting ? 'true' : undefined}>
        <div aria-live="polite">
          {total && total.Files > 0 && (
            <p class="lmna-storage__total">
              <strong>About {formatBytes(Math.max(0, total.Size - total.EstimatedSize))}</strong>{' '}
              <span class="lmna-storage__files">
                {copies ? 'smaller' : 'to save'} from {formatFiles(total.Files)}
                {settings.libraries.length > 0 ? ' in the libraries turned on' : ''}
              </span>
            </p>
          )}
          {total && total.Files === 0 && (
            <p class="lmna-empty">
              Nothing to optimize right now
              {settings.libraries.length > 0 ? ' in the libraries turned on' : ''}.
            </p>
          )}
          {waiting && <p class="lmna-storage__when">Working out what could be saved…</p>}
        </div>
        <p class="lmna-storage__when">
          {state}
          {copies
            ? ' Optimized files go in another folder, so your library keeps its files and no space is freed until you switch to the new ones yourself.'
            : ''}
        </p>
        <button type="button" class="lmna-btn" onClick={onOpen}>
          Open Optimize
        </button>
      </div>
    </Card>
  );
}
