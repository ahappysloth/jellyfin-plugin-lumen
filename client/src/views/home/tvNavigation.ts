import { isBackKey } from '../../compat/jellyfin';
import { OPEN_POPUP } from '../../components/useAutoFocus';
import { rememberFocus } from './homeStore';

const CARD = '.lmn-card, .lmn-genre';
const MENU = '.lmn-nav__pill .lmn-nav__item';

// Let the WebView animate both axes. Jellyfin's focus manager would otherwise start a second
// animation after focus(), even with preventScroll. Only claim rows we actually navigate.
function reveal(target: HTMLElement, vertical: boolean): void {
  const row = target.closest('.lmn-row');
  if (!row) return;
  const behavior = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth';
  const scroller = target.closest('.lmn-row__scroller');
  const section = vertical ? row.getBoundingClientRect() : null;
  const menuHeight = 80;
  const control =
    section && section.height > innerHeight - menuHeight ? target.getBoundingClientRect() : null;
  if (scroller) {
    // Include the rank. A zero step cancels a pending glide if the viewer quickly reverses.
    const rect = (target.closest('.lmn-top10') ?? target).getBoundingClientRect();
    const offset = Math.min(0, rect.left - 24) || Math.max(0, rect.right + 24 - innerWidth);
    scroller.scrollTo({ left: scroller.scrollLeft + offset, behavior });
    if (!scroller.hasAttribute('data-scroll-mode-x')) scroller.setAttribute('data-scroll-mode-x', 'custom');
  }
  if (!row.hasAttribute('data-scroll-mode-y')) {
    row.setAttribute('data-scroll-mode-x', 'custom');
    row.setAttribute('data-scroll-mode-y', 'custom');
  }
  if (section) {
    // Center the entire strip, including its heading and Request buttons, below the fixed menu.
    const top = section.top - Math.max(menuHeight, (innerHeight - section.height + menuHeight) / 2);
    // A short WebView may have room for the poster or its Request action, but not both.
    window.scrollBy({ top: control ? Math.max(top, control.bottom + 8 - innerHeight) : top, behavior });
  }
}

/** Keep a place in each strip. Let popups handle their own controls. */
export function tvNavigation(): () => void {
  const positions = new WeakMap<Element, ReturnType<typeof rememberFocus>>();
  let returnTo: ReturnType<typeof rememberFocus> | undefined;
  const cardIn = (row: Element) => positions.get(row)?.() ?? row.querySelector<HTMLElement>(CARD);
  const onKey = (event: KeyboardEvent): void => {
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
    const back = isBackKey(event);
    const horizontal = key === 'ArrowLeft' || key === 'ArrowRight';
    const down = key === 'ArrowDown';
    if (!back && !horizontal && !down && key !== 'ArrowUp') return;
    if (back && document.querySelector(OPEN_POPUP)) return;
    const tab = from.matches(MENU);
    if (tab && horizontal) {
      const items = Array.from(document.querySelectorAll<HTMLElement>(MENU));
      event.preventDefault();
      event.stopPropagation();
      items[items.indexOf(from) + (key === 'ArrowLeft' ? -1 : 1)]?.focus({ preventScroll: true });
      return;
    }
    const home = document.querySelector('.lmn-home');
    let target: HTMLElement | null | undefined;
    if (!home) {
      if (tab && down) target = document.querySelector('.lmn-search__input');
      else if (from.matches('.lmn-search__input') && key === 'ArrowUp')
        target = document.querySelector(MENU + '[aria-current]');
      if (!target) return;
      event.preventDefault();
      event.stopPropagation();
      target.focus();
      return;
    }
    const row = from.closest('.lmn-row');
    const hero = from.closest('.lmn-hero');
    if (back || (hero && (key === 'ArrowUp' || (key === 'ArrowLeft' && from.matches('.lmn-autofocus'))))) {
      if (home.contains(from)) returnTo = rememberFocus(from);
      target = document.querySelector(MENU);
    } else if (tab && down) {
      target = returnTo?.() ?? home.querySelector<HTMLElement>('.lmn-autofocus, ' + CARD);
    } else if (row && horizontal) {
      const cards = Array.from(row.querySelectorAll<HTMLElement>(CARD));
      const current = from.closest('.lmn-top10')?.querySelector<HTMLElement>(CARD) ?? from;
      const index = cards.indexOf(current);
      if (key === 'ArrowLeft' && index <= 0) {
        returnTo = rememberFocus(from);
        target = document.querySelector(MENU);
      } else target = cards[index + (key === 'ArrowLeft' ? -1 : 1)] ?? from;
    } else if (!horizontal && (hero || row)) {
      const heading = from.matches('.lmn-row__link');
      const request = from.matches('[data-request-key]');
      const poster = from.closest('.lmn-top10');
      if (row && from.matches(CARD)) positions.set(row, rememberFocus(from));
      if (down && heading && row) target = cardIn(row);
      else if (down && !request) target = poster?.querySelector('[data-request-key]');
      else if (!down && request) target = poster?.querySelector(CARD);
      else if (!down && !heading) target = row?.querySelector('.lmn-row__link');

      if (!target) {
        const adjacent = down ? (row ?? hero)?.nextElementSibling : row?.previousElementSibling;
        if (adjacent?.matches('.lmn-row')) target = cardIn(adjacent);
        else if (adjacent?.matches('.lmn-hero')) target = adjacent.querySelector('.lmn-autofocus');
        else if (!down) {
          returnTo = rememberFocus(from);
          target = document.querySelector(MENU);
        }
      }
    }
    if (!target || !target.getClientRects().length) return;
    event.preventDefault();
    event.stopPropagation();
    if (target === from) return;
    if (home.contains(target))
      reveal(target, !horizontal || from.matches('[data-request-key], .lmn-row__link'));
    target.focus({ preventScroll: true });
  };
  document.addEventListener('keydown', onKey, true);
  return () => document.removeEventListener('keydown', onKey, true);
}
