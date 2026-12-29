import { useEffect, useState } from 'preact/hooks';
import type { CatalogTitle } from '../../api/types';
import { Icon } from '../../components/icons';
import type { ViewContext } from '../context';
import { setCatalogState } from './catalog';
import { RequestDialog, afterRequest } from './RequestDialog';
import { titleStrings } from './titleStrings';

/**
 * "Request more seasons" on a library show's own page (lazyTitle.tsx's LazyMoreSeasons), while there are any left to ask
 * for. A show that's partly in the library opens there from everywhere, not on its catalog page.
 */
export function MoreSeasons({ tmdbId, ctx }: { tmdbId: number; ctx: ViewContext }) {
  const [title, setTitle] = useState<CatalogTitle | null>(null);
  const [asking, setAsking] = useState(false);
  useEffect(() => {
    setTitle(null);
    setAsking(false);
    let cancelled = false;
    ctx.api.getCatalogTitle('tv', tmdbId).then(
      (t) => !cancelled && setTitle(t),
      () => undefined, // the show's page is whole without it
    );
    return () => {
      cancelled = true;
    };
  }, [tmdbId]);

  // Without a library id Seerr hasn't seen the show here (its library is off there, or not scanned yet), and would have
  // someone ask for seasons this page already plays.
  if (!title?.JellyfinItemId) return null;
  return (
    <>
      {title.CanRequest && (
        <button
          type="button"
          class="lmn-button lmn-button--secondary"
          // A phone shows only its icon (buttons.css).
          aria-label={titleStrings.requestMore}
          onClick={() => setAsking(true)}
        >
          <Icon name="plus" />
          <span class="lmn-button__label">{titleStrings.requestMore}</span>
        </button>
      )}
      {asking && (
        <RequestDialog
          title={title}
          ctx={ctx}
          onClose={() => setAsking(false)}
          onRequested={(result, seasons) => {
            const updated = afterRequest(title, result, seasons);
            setCatalogState(updated.Key, updated.State);
            setTitle(updated);
          }}
        />
      )}
    </>
  );
}
