import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import type { BaseItem, CatalogItem, HomeResponse, HomeRow, RequestStatus } from '../../api/types';
import { detailsHash } from '../../compat/jellyfin';
import { ErrorBoundary } from '../../components/ErrorBoundary';
import { showToast } from '../../components/Toast';
import { useAutoFocus } from '../../components/useAutoFocus';
import { startPlayback } from '../../playback/startPlayback';
import { useStartingButton } from '../../playback/starting';
import { VIEW_TIMEOUT_MS, withTimeout } from '../../util/withTimeout';
import { strings } from '../../strings';
import type { ViewContext } from '../context';
import { cardMenuHandler, infoHash } from '../cardMenu';
import { catalogHash, loadRequestStatus, useCatalogImageToken } from '../catalog/catalog';
import { LazyQuickRequest } from '../catalog/lazyTitle';
import { Hero } from './Hero';
import {
  clearCachedHome,
  fetchHome,
  getSelection,
  isEmptyHome,
  rememberFocus,
  rememberSelection,
  restoreScrollTop,
  setCachedHome,
  usableCachedHome,
} from './homeStore';
import { withLocalChanges } from '../itemChanges';
import { liftVeil } from '../../veil/veil';
import { Row } from './Row';
import { isTop10Row } from './Top10Item';
import { chartsHash } from '../../takeover/routes';

export function HomeView({ ctx }: { ctx: ViewContext }) {
  const [home, setHome] = useState<HomeResponse | null>(() => usableCachedHome(ctx.userId) ?? null);
  const hasCatalog = !!home?.Rows.some((row) => row.Entries?.some((entry) => entry.Catalog));
  const catalogImageToken = useCatalogImageToken(ctx, hasCatalog);
  // What the user may request decides whether Top 10 cards offer Request (the status is loaded once per user anyway).
  const [requests, setRequests] = useState<RequestStatus | null>(null);
  useEffect(() => {
    if (!hasCatalog) return undefined;
    let cancelled = false;
    void loadRequestStatus(ctx).then((status) => !cancelled && setRequests(status));
    return () => {
      cancelled = true;
    };
  }, [ctx.userId, hasCatalog]);
  const canRequest = (item: CatalogItem): boolean =>
    !!requests?.Enabled && (item.MediaType === 'movie' ? requests.CanRequestMovies : requests.CanRequestTv);
  const [requesting, setRequesting] = useState<CatalogItem | null>(null);
  const closeRequest = (): void => {
    const key = requesting?.Key;
    setRequesting(null);
    // Back to the card's Request button, or to the card if the request took it away.
    const root = rootRef.current;
    if (!key || !root) return;
    const back =
      root.querySelector<HTMLElement>(`[data-request-key="${key}"]`) ??
      root.querySelector<HTMLElement>(
        `.lmn-row--top10 [data-catalog-key="${key}"], .lmn-row--trakt [data-catalog-key="${key}"]`,
      );
    window.setTimeout(() => {
      if (!document.activeElement || document.activeElement === document.body)
        back?.focus({ preventScroll: true });
    });
  };
  const rootRef = useRef<HTMLDivElement>(null);
  const focusedRow = useRef<ReturnType<typeof rememberFocus> | null>(null);
  useLayoutEffect(() => {
    const saved = focusedRow.current;
    focusedRow.current = null;
    if (saved && document.activeElement === document.body)
      (saved() ?? rootRef.current?.querySelector<HTMLElement>('.lmn-card, .lmn-autofocus'))?.focus();
  }, [home]);
  const previous = getSelection(ctx.userId);
  useAutoFocus(rootRef, home !== null, ctx.layout, previous?.itemId, previous?.rowId);
  // Restore on the first render (cached home) and once more when fresh data lands, then leave scrolling to the user.
  const restores = useRef(0);
  useLayoutEffect(() => {
    if (!home || !previous || !rootRef.current || restores.current >= 2) return;
    // A fresh response must not pull the page back down after the viewer moved to the hero.
    if (ctx.layout === 'tv' && restores.current && document.activeElement?.closest('.lmn-hero')) return;
    restores.current += 1;
    window.scrollTo({ top: restoreScrollTop(rootRef.current, previous, window.scrollY) });
  }, [home]);

  useEffect(() => {
    if (home) liftVeil();
  }, [home !== null]);

  // Fetched again after a title is edited from its card's "More actions…".
  const [version, setVersion] = useState(0);
  useEffect(() => {
    let cancelled = false;
    withTimeout(fetchHome(ctx.api), VIEW_TIMEOUT_MS)
      .then((fresh) => {
        if (cancelled) return;
        // The server's home can lag a delete or an edit made here by up to 30 s (itemChanges.ts).
        const shown = withLocalChanges(ctx.userId, fresh);
        if (isEmptyHome(shown)) {
          clearCachedHome(ctx.userId);
          ctx.onFallback();
        } else {
          setCachedHome(ctx.userId, shown);
          // A completed episode can disappear while the remote is on its cached card.
          const active = document.activeElement;
          if (
            ctx.layout === 'tv' &&
            active instanceof HTMLElement &&
            active.closest('.lmn-row') &&
            rootRef.current?.contains(active)
          )
            focusedRow.current = rememberFocus(active);
          setHome(shown);
        }
      })
      .catch(() => {
        if (!cancelled && version === 0 && !usableCachedHome(ctx.userId)) ctx.onFallback();
      });
    return () => {
      cancelled = true;
    };
  }, [ctx.api, ctx.userId, version]);

  const open = (item: BaseItem): void => ctx.navigate(detailsHash(item.Id, item.ServerId));
  // The hero's Play shows "Starting…" while jellyfin-web opens the player (Lumen hides jellyfin-web's spinner).
  const [startingId, runStarting] = useStartingButton<string>();
  const play = (item: BaseItem, refresh = false): void => {
    if (startingId) return;
    runStarting(item.Id, () =>
      startPlayback(ctx, item, refresh ? () => !!rootRef.current : undefined)
        .then(
          (played) =>
            played || (rootRef.current && ctx.client.getCurrentUserId() === ctx.userId && open(item)),
        )
        .catch(() => {
          if (rootRef.current && ctx.client.getCurrentUserId() === ctx.userId)
            showToast(strings.playbackFailed);
        }),
    );
  };
  const onMenu = cardMenuHandler(ctx, {
    onDeleted: () => setHome((current) => current && withLocalChanges(ctx.userId, current)),
    onChanged: () => setVersion((v) => v + 1),
  });
  /** Notes the card being opened (by its `attribute`) and where it is, so Back returns to it. */
  const remember = (row: HomeRow, attribute: 'data-item-id' | 'data-catalog-key', id: string): void => {
    const card = rootRef.current?.querySelector(`[data-row-id="${row.Id}"] [${attribute}="${id}"]`);
    rememberSelection(ctx.userId, {
      itemId: id,
      rowId: row.Id,
      scrollY: window.scrollY,
      top: card?.getBoundingClientRect().top,
    });
  };
  const select = (item: BaseItem, row: HomeRow): void => {
    remember(row, 'data-item-id', item.Id);
    if (ctx.layout === 'tv' && row.Type === 'ContinueWatching') return play(item, true);
    ctx.navigate(infoHash(item));
  };
  // A title not on the server (a Top 10, Trakt or catalog row's): remembered like any card. Unremembered, Back from its
  // page came back to the top of home, or to whichever library card was opened last.
  const selectCatalog = (item: CatalogItem, row: HomeRow): void => {
    remember(row, 'data-catalog-key', item.Key);
    ctx.navigate(catalogHash(item));
  };

  if (!home) return <div class="lmn-home lmn-home--loading" aria-busy="true" />;

  return (
    <div ref={rootRef} class={`lmn-home${home.Hero.length === 0 ? ' lmn-home--no-hero' : ''}`}>
      <h1 class="lmn-visually-hidden">{strings.home}</h1>
      {home.Hero.length > 0 && (
        <ErrorBoundary fallback={null}>
          <Hero
            items={home.Hero}
            client={ctx.client}
            config={ctx.config}
            badges={home.Badges}
            onPlay={play}
            onInfo={open}
            startingId={startingId}
          />
        </ErrorBoundary>
      )}
      {home.Rows.map((row) => (
        <ErrorBoundary key={row.Id} fallback={null}>
          <Row
            row={row}
            client={ctx.client}
            catalogImageToken={catalogImageToken}
            badges={home.Badges}
            onSelect={select}
            onMenu={onMenu}
            onSelectCatalog={selectCatalog}
            canRequest={canRequest}
            onRequest={setRequesting}
            // With a Trakt key, a Top 10 row's title opens its Top chart (This week, where the row comes from); not
            // while the row is Seerr's trending list instead, Trakt having none to give yet.
            seeAll={
              ctx.config.Charts && isTop10Row(row) && row.Source !== 'Seerr'
                ? chartsHash(row.Type === 'Top10Shows' ? 'shows' : 'movies')
                : undefined
            }
          />
        </ErrorBoundary>
      ))}
      {requesting && <LazyQuickRequest item={requesting} ctx={ctx} onClose={closeRequest} />}
    </div>
  );
}
