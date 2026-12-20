import type { ClientConfig } from '../../api/types';
import { isBackKey, replaceWith } from '../../compat/jellyfin';
import { parseRoute } from '../../takeover/routes';
import { OPEN_POPUP } from '../../components/useAutoFocus';
import { rememberFocus } from './homeStore';

const CARD = '.lmn-card, .lmn-genre';

/** Keep a place in each strip. Let popups handle their own controls. */
export function tvNavigation(config: ClientConfig): () => void {
  const positions = new WeakMap<Element, ReturnType<typeof rememberFocus>>();
  let returnTo: ReturnType<typeof rememberFocus> | undefined;
  let switchTab = 0;
  const cancelSwitch = (): void => window.clearTimeout(switchTab);
  const activate = (): void => {
    window.clearTimeout(switchTab);
    document.querySelector('[data-tv-browsing]')?.removeAttribute('data-tv-browsing');
  };
  let frame = 0;
  let restoreTab = 0;
  // Smooth-scroll the page independently of the row. A horizontal step must not restart vertical motion.
  const reveal = (target: HTMLElement, vertical: boolean): void => {
    const reduced = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches;
    const row = target.closest('.lmn-row__scroller');
    const rect = target.getBoundingClientRect();
    if (row) {
      const offset = Math.min(0, rect.left - 24) || Math.max(0, rect.right + 24 - innerWidth);
      if (offset) row.scrollBy({ left: offset, behavior: reduced ? 'auto' : 'smooth' });
    }
    if (!vertical) return;
    cancelAnimationFrame(frame);
    const start = window.scrollY;
    if (!target.closest('.lmn-row')) return; // The hero scrolls to the top on focus.
    const top = start + rect.top + (rect.height - innerHeight) / 2;
    if (reduced) return window.scrollTo(0, top);
    const since = performance.now();
    const move = (now: number): void => {
      if (!target.isConnected || document.querySelector(OPEN_POPUP)) return;
      const remaining = Math.max(0, 1 - Math.max(0, now - since) / 220);
      window.scrollTo(0, top + (start - top) * remaining ** 3);
      if (remaining) frame = requestAnimationFrame(move);
    };
    frame = requestAnimationFrame(move);
  };
  const preview = (next: HTMLAnchorElement): void => {
    const menu = next.closest('.lmn-nav__pill');
    if (!menu) return;
    menu.setAttribute('data-tv-browsing', '');
    // Keep this on the history entry. Opening details unmounts Nav before Back restores the tab.
    replaceWith(
      next.hash,
      window,
      parseRoute(next.hash).kind === 'home' ? null : { idx: null, lmnPreview: next.hash },
    );
    // jellyfin-web restores the previous tab's focus during popstate. Keep the new selection
    // unless the user has moved on or a dialog has taken the remote.
    restoreTab = requestAnimationFrame(() => {
      if (next.isConnected && menu.contains(document.activeElement)) next.focus({ preventScroll: true });
    });
  };
  const onKey = (event: KeyboardEvent): void => {
    cancelAnimationFrame(restoreTab);
    const from = event.target;
    if (
      !(from instanceof HTMLElement) ||
      event.defaultPrevented ||
      event.altKey ||
      event.ctrlKey ||
      event.metaKey ||
      from.closest(OPEN_POPUP) ||
      document.querySelector('.dialogContainer .dialog.opened')
    )
      return;
    const key = event.key;
    if (isBackKey(event) && document.querySelector(OPEN_POPUP)) return;
    const home = document.querySelector<HTMLElement>('.lmn-home');
    const menu = from.closest('.lmn-nav__pill');
    const tab = !!menu && from.matches('.lmn-nav__item');
    let target: HTMLElement | null | undefined;
    if (tab) {
      if (key === 'ArrowLeft' || key === 'ArrowRight') {
        const items = Array.from(menu.querySelectorAll<HTMLElement>('.lmn-nav__item'));
        const next = items[items.indexOf(from) + (key === 'ArrowLeft' ? -1 : 1)];
        event.preventDefault();
        event.stopPropagation();
        if (!next) return;
        window.clearTimeout(switchTab);
        next.focus({ preventScroll: true });
        // Don't fetch every library passed while holding Right. Search and Account still need OK.
        if (!(next instanceof HTMLAnchorElement) || next.hasAttribute('aria-current')) return;
        const route = parseRoute(next.hash);
        if (
          !(route.kind === 'home'
            ? config.HomeTakeover
            : (route.kind === 'favorites' || route.kind === 'library') && config.LibraryTakeover)
        )
          return;
        // Coming back to the same tab later must not revive an abandoned preview.
        next.addEventListener('blur', cancelSwitch, { once: true });
        const hash = location.hash;
        switchTab = window.setTimeout(() => {
          if (document.activeElement !== next || location.hash !== hash) return;
          preview(next);
        }, 300);
        return;
      }
      window.clearTimeout(switchTab);
    }
    // A preview replaces Home in history. Never follow the entry before it into sign-in.
    if (
      !home &&
      isBackKey(event) &&
      window.history.state?.lmnPreview === location.hash &&
      config.HomeTakeover
    ) {
      event.preventDefault();
      event.stopPropagation();
      const first = document.querySelector<HTMLAnchorElement>('.lmn-nav__pill .lmn-nav__item');
      if (first) {
        first.focus({ preventScroll: true });
        preview(first);
      }
      return;
    }
    if (!home) return;
    if (isBackKey(event)) {
      if (home.contains(from)) returnTo = rememberFocus(from);
      target = document.querySelector<HTMLElement>('.lmn-nav__pill .lmn-nav__item');
    } else if (tab && key === 'ArrowDown') {
      target = returnTo?.() ?? home.querySelector<HTMLElement>('.lmn-autofocus, .lmn-row__scroller a');
    } else if (home.contains(from)) {
      const row = from.closest('.lmn-row');
      const hero = from.closest('.lmn-hero');
      if (
        (key === 'ArrowUp' && hero) ||
        (key === 'ArrowLeft' && (from.matches('.lmn-autofocus') || row?.querySelector(CARD) === from))
      ) {
        returnTo = rememberFocus(from);
        target = document.querySelector<HTMLElement>('.lmn-nav__pill .lmn-nav__item');
      } else if (row && from.matches(CARD) && (key === 'ArrowLeft' || key === 'ArrowRight')) {
        const cards = Array.from(row.querySelectorAll<HTMLElement>(CARD));
        target = cards[cards.indexOf(from) + (key === 'ArrowLeft' ? -1 : 1)];
      } else if ((key === 'ArrowDown' || key === 'ArrowUp') && (hero || (row && from.matches(CARD)))) {
        if (row) positions.set(row, rememberFocus(from));
        const adjacent =
          key === 'ArrowDown' ? (row ?? hero)?.nextElementSibling : row?.previousElementSibling;
        // A chart's heading and its Request buttons are stops of their own.
        if (
          adjacent?.matches('.lmn-row') &&
          !row?.querySelector('.lmn-row__link, [data-request-key]') &&
          !adjacent.querySelector('.lmn-row__link, [data-request-key]')
        ) {
          target = positions.get(adjacent)?.() ?? adjacent.querySelector<HTMLElement>(CARD);
        } else if (
          adjacent?.matches('.lmn-hero') &&
          !row?.querySelector('.lmn-row__link, [data-request-key]')
        ) {
          target = adjacent.querySelector<HTMLElement>('.lmn-autofocus');
        }
      }
    }
    if (!target || !target.getClientRects().length) return;
    event.preventDefault();
    event.stopPropagation();
    target.focus({ preventScroll: true });
    if (home.contains(target)) reveal(target, tab || key === 'ArrowUp' || key === 'ArrowDown');
  };
  document.addEventListener('click', activate, true);
  document.addEventListener('keydown', onKey, true);
  return () => {
    window.clearTimeout(switchTab);
    cancelAnimationFrame(restoreTab);
    cancelAnimationFrame(frame);
    document.removeEventListener('click', activate, true);
    document.removeEventListener('keydown', onKey, true);
  };
}
