import { useEffect, useLayoutEffect, useState } from 'preact/hooks';
import { registerSessionCache } from '../util/sessionCaches';
import type { BaseItem } from '../api/types';
import {
  FAVORITES_HASH,
  getServerName,
  HOME_HASH,
  isBackKey,
  libraryHash,
  PREFERENCES_HASH,
  replaceWith,
  SEARCH_HASH,
} from '../compat/jellyfin';
import { openContextMenu } from '../components/ContextMenu';
import { Icon, type IconName } from '../components/icons';
import { OPEN_POPUP } from '../components/useAutoFocus';
import { LumenMark } from '../components/LumenMark';
import { strings } from '../strings';
import { rememberVeilName } from '../veil/veil';
import { useSyncPlayState } from './syncplay/syncPlayState';
import { AccountMenu } from './account/AccountMenu';
import type { ViewContext } from './context';

const MAX_LIBRARIES = 4;
const LIBRARY_ICONS: Record<string, IconName> = { movies: 'film', tvshows: 'tv', music: 'music' };

/** Which pill item is current: 'home', 'favorites', 'search', 'profile', or a library's id; null for none. */
export type NavActive = string | null;

interface NavData {
  serverName: string | null;
  libraries: BaseItem[];
  /** When it was loaded (Date.now()). */
  loadedAt: number;
}

/** Per-user cache, so navigating home again doesn't refetch or flash an empty nav. */
const cache = new Map<string, NavData>();
/** Libraries rarely change: a nav loaded this recently isn't fetched again when another page shows it. */
const NAV_FRESH_MS = 5 * 60_000;
registerSessionCache(() => cache.clear());

async function loadNavData(ctx: ViewContext): Promise<NavData> {
  const [serverName, views] = await Promise.all([
    getServerName(ctx.client),
    ctx.api.getUserViews().catch(() => null),
  ]);
  const previous = cache.get(ctx.userId);
  return {
    // A failed request keeps what was there, and isn't fresh, so the next page asks again.
    serverName: serverName ?? previous?.serverName ?? null,
    libraries: views ? views.Items.slice(0, MAX_LIBRARIES) : (previous?.libraries ?? []),
    loadedAt: views ? Date.now() : 0,
  };
}

/**
 * Lumen's floating header on its own pages: the server name on the left, and centred, a pill with Home, the user's
 * libraries, Favorites, search and the account menu. jellyfin-web's app bar is hidden while it shows (see lumen.css).
 *
 * Phones get a tab bar instead, whose Me tab opens the profile page: it lists everything the account menu does, as a
 * full page that suits a touch screen better than a menu hanging from the top corner.
 */
export function Nav({ ctx, active = 'home' }: { ctx: ViewContext; active?: NavActive }) {
  const [data, setData] = useState<NavData | null>(() => cache.get(ctx.userId) ?? null);
  const syncPlay = useSyncPlayState(ctx);

  // Returning from details can reveal a cached library immediately. Register Back before paint,
  // so a second press cannot reach the login entry while the TV handler is loading.
  useLayoutEffect(() => {
    if (ctx.layout !== 'tv') return;
    let live = true;
    let stop: (() => void) | undefined;
    // Back must stay in Lumen even while the navigation chunk is pending or offline.
    const fallback = (event: KeyboardEvent): void => {
      if (
        !isBackKey(event) ||
        event.defaultPrevented ||
        document.querySelector(OPEN_POPUP + ', .dialogContainer .dialog.opened')
      )
        return;
      const home = document.querySelector('.lmn-home');
      if (!home && !(ctx.config.HomeTakeover && window.history.state?.lmnPreview === location.hash)) return;
      event.preventDefault();
      event.stopPropagation();
      const first = document.querySelector<HTMLElement>('.lmn-nav__pill .lmn-nav__item');
      first?.focus({ preventScroll: true });
      if (!home) {
        first?.closest('.lmn-nav__pill')?.setAttribute('data-tv-browsing', '');
        replaceWith(HOME_HASH);
      }
    };
    document.addEventListener('keydown', fallback, true);
    void import('./home/tvNavigation')
      .then(({ tvNavigation }) => {
        if (live) stop = tvNavigation(ctx.config);
        document.removeEventListener('keydown', fallback, true);
      })
      .catch(() => undefined);
    return () => {
      live = false;
      document.removeEventListener('keydown', fallback, true);
      stop?.();
    };
  }, [ctx.layout, ctx.config]);

  // While the nav shows, phones get the tab bar: lumen.css pads pages and lifts jellyfin-web's now-playing bar.
  useEffect(() => {
    if (ctx.layout === 'tv') return undefined;
    document.documentElement.classList.add('lmn-has-tabbar');
    return () => document.documentElement.classList.remove('lmn-has-tabbar');
  }, [ctx.layout]);

  useEffect(() => {
    const cached = cache.get(ctx.userId);
    if (cached && Date.now() - cached.loadedAt < NAV_FRESH_MS) {
      setData(cached);
      return;
    }
    let cancelled = false;
    loadNavData(ctx)
      .then((fresh) => {
        cache.set(ctx.userId, fresh);
        if (fresh.serverName) rememberVeilName(fresh.serverName);
        if (!cancelled) setData(fresh);
      })
      .catch(() => undefined);
    return () => {
      cancelled = true;
    };
  }, [ctx.userId]);

  const Brand = ctx.layout === 'tv' ? 'div' : 'a';
  const libraries = data?.libraries ?? [];
  const fits = libraries.length <= MAX_TAB_LIBRARIES;
  const libraryTabs = fits ? libraries : libraries.slice(0, MAX_TAB_LIBRARIES - 1);
  const overflow = fits ? [] : libraries.slice(MAX_TAB_LIBRARIES - 1);

  return (
    <header class="lmn-nav">
      <Brand class="lmn-nav__brand" href={ctx.layout === 'tv' ? undefined : HOME_HASH}>
        <LumenMark class="lmn-nav__mark" />
        <span class="lmn-nav__name">{data?.serverName ?? 'Lumen'}</span>
      </Brand>
      <nav class="lmn-nav__pill focuscontainer-right" aria-label={strings.mainNav}>
        <NavItem href={HOME_HASH} icon="home" label={strings.home} current={active === 'home'} />
        {data?.libraries.map((view) => (
          <NavItem
            key={view.Id}
            href={libraryHash(view)}
            icon={LIBRARY_ICONS[view.CollectionType ?? ''] ?? 'folder'}
            label={view.Name}
            current={active === view.Id}
          />
        ))}
        <NavItem
          href={FAVORITES_HASH}
          icon="heart"
          label={strings.favorites}
          current={active === 'favorites'}
        />
        <span class="lmn-nav__divider" aria-hidden="true" />
        <a
          class={`lmn-nav__item lmn-nav__item--icon${active === 'search' ? ' is-active' : ''}`}
          href={SEARCH_HASH}
          aria-label={strings.search}
          aria-current={active === 'search' ? 'page' : undefined}
        >
          <Icon name="search" size={20} />
        </a>
        <AccountMenu ctx={ctx} syncPlay={syncPlay} current={active === 'profile'} />
      </nav>
      {/* Phones: search sits alone at the top right; the destinations move to the tab bar below. */}
      <a
        class={`lmn-nav__search${active === 'search' ? ' is-active' : ''}`}
        href={SEARCH_HASH}
        aria-label={strings.search}
        aria-current={active === 'search' ? 'page' : undefined}
      >
        <Icon name="search" size={22} />
      </a>
      <nav class="lmn-tabbar" aria-label={strings.tabs}>
        <Tab href={HOME_HASH} icon="home" label={strings.home} current={active === 'home'} />
        {libraryTabs.map((view) => (
          <Tab
            key={view.Id}
            href={libraryHash(view)}
            icon={LIBRARY_ICONS[view.CollectionType ?? ''] ?? 'folder'}
            label={view.Name}
            current={active === view.Id}
          />
        ))}
        {overflow.length > 0 && (
          <button
            type="button"
            class={`lmn-tab${overflow.some((v) => v.Id === active) ? ' is-active' : ''}`}
            aria-haspopup="menu"
            onClick={(e) => {
              const rect = e.currentTarget.getBoundingClientRect();
              openContextMenu({
                x: rect.left,
                y: rect.top - 8,
                returnFocus: e.currentTarget,
                label: strings.moreLibraries,
                entries: overflow.map((view) => ({
                  label: view.Name,
                  icon: LIBRARY_ICONS[view.CollectionType ?? ''] ?? 'folder',
                  onSelect: () => ctx.navigate(libraryHash(view)),
                })),
              });
            }}
          >
            <Icon name="folder" size={24} />
            <span class="lmn-tab__label">{strings.more}</span>
          </button>
        )}
        <Tab href={FAVORITES_HASH} icon="heart" label={strings.favorites} current={active === 'favorites'} />
        <Tab href={PREFERENCES_HASH} icon="user" label={strings.me} current={active === 'profile'} />
      </nav>
    </header>
  );
}

/** Home, two library slots, Favorites and Me: five tabs at most fit a phone. With more libraries, the second slot
 * becomes "More", a menu of the rest. */
const MAX_TAB_LIBRARIES = 2;

function Tab({
  href,
  icon,
  label,
  current,
}: {
  href: string;
  icon: IconName;
  label: string;
  current: boolean;
}) {
  return (
    <a
      class={`lmn-tab${current ? ' is-active' : ''}`}
      href={href}
      aria-current={current ? 'page' : undefined}
    >
      <Icon name={icon} size={24} />
      <span class="lmn-tab__label">{label}</span>
    </a>
  );
}

function NavItem({
  href,
  icon,
  label,
  current,
}: {
  href: string;
  icon: IconName;
  label: string;
  current: boolean;
}) {
  return (
    <a
      class={`lmn-nav__item${current ? ' is-active' : ''}`}
      href={href}
      aria-current={current ? 'page' : undefined}
      aria-label={label}
      title={label}
    >
      <Icon name={icon} size={20} />
      <span class="lmn-nav__label" aria-hidden="true">
        {label}
      </span>
    </a>
  );
}
