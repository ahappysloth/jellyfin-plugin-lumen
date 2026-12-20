import { OPEN_POPUP } from '../../components/useAutoFocus';

const CARD = '.lmn-card, .lmn-genre';

/** Keep a place in each strip. Let the hero pager and popups handle their own controls. */
export function tvNavigation(home: HTMLElement): () => void {
  const positions = new WeakMap<Element, HTMLElement>();
  let returnTo: HTMLElement | undefined;
  const onKey = (event: KeyboardEvent): void => {
    const from = event.target;
    if (
      !(from instanceof HTMLElement) ||
      event.defaultPrevented ||
      event.altKey ||
      event.ctrlKey ||
      event.metaKey ||
      from.closest(OPEN_POPUP)
    )
      return;
    const key = event.key;
    let target: HTMLElement | null | undefined;
    if (from.matches('.lmn-nav__item') && key === 'ArrowDown') {
      target =
        returnTo?.isConnected && !returnTo.closest('[aria-hidden="true"]')
          ? returnTo
          : home.querySelector<HTMLElement>('.lmn-autofocus, .lmn-row__scroller a');
    } else if (home.contains(from)) {
      const row = from.closest('.lmn-row');
      const hero = from.closest('.lmn-hero');
      if (
        (key === 'ArrowUp' && hero) ||
        (key === 'ArrowLeft' && (from.matches('.lmn-autofocus') || row?.querySelector(CARD) === from))
      ) {
        returnTo = from;
        target = document.querySelector<HTMLElement>('.lmn-nav__pill .lmn-nav__item');
      } else if (row && from.matches(CARD) && (key === 'ArrowLeft' || key === 'ArrowRight')) {
        const cards = Array.from(row.querySelectorAll<HTMLElement>(CARD));
        target = cards[cards.indexOf(from) + (key === 'ArrowLeft' ? -1 : 1)];
      } else if ((key === 'ArrowDown' || key === 'ArrowUp') && (hero || (row && from.matches(CARD)))) {
        if (row) positions.set(row, from);
        const adjacent =
          key === 'ArrowDown' ? (row ?? hero)?.nextElementSibling : row?.previousElementSibling;
        // A chart's heading and its Request buttons are stops of their own.
        if (
          adjacent?.matches('.lmn-row') &&
          !row?.querySelector('.lmn-row__link, [data-request-key]') &&
          !adjacent.querySelector('.lmn-row__link, [data-request-key]')
        ) {
          const last = positions.get(adjacent);
          target = last?.isConnected ? last : adjacent.querySelector<HTMLElement>(CARD);
        } else if (adjacent?.matches('.lmn-hero')) {
          target = adjacent.querySelector<HTMLElement>('.lmn-autofocus');
        }
      }
    }
    if (!target || !target.getClientRects().length) return;
    event.preventDefault();
    event.stopPropagation();
    target.focus({ preventScroll: true });
    const behavior = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth';
    if (target.closest('.lmn-hero')) window.scrollTo({ top: 0, behavior });
    else if (home.contains(target)) target.scrollIntoView({ block: 'center', inline: 'nearest', behavior });
  };
  document.addEventListener('keydown', onKey, true);
  return () => document.removeEventListener('keydown', onKey, true);
}
