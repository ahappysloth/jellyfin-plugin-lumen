import type { RefObject } from 'preact';
import { useEffect, useRef } from 'preact/hooks';
import type { Layout } from '../compat/jellyfin';

const SAFE_ID = /^[\w-]+$/;
const PRIMARY = '.lmn-autofocus';
/**
 * Open menus, lists and dialogs: ContextMenu, a Dropdown's list, the request dialog, ConfirmDialog. Focus in one of them
 * is left there (here, and by a toast's button: components/Toast.tsx).
 */
export const OPEN_POPUP = '[role="menu"], [role="listbox"], [role="dialog"], [role="alertdialog"]';
/** And a toast's button, which has the remote while the toast is up: a page that finishes loading under it mustn't take it back. */
const POPUP = `${OPEN_POPUP}, .lmn-toast-host`;

/**
 * TV layout: D-pad users need a focused element, pointer users don't. Focus goes to the previously selected item
 * (a library card by item id, or a catalog card by key) if present, else the view's primary action (.lmn-autofocus), else its first button or card. jellyfin-web's own focus
 * manager then handles the arrow keys inside #lmn-root.
 *
 * Other layouts: only a restored selection (Back to a page) is focused, without scrolling (the view has scrolled back
 * to it), so the next Tab carries on from there; a new page focuses its heading instead (usePageChange).
 *
 * A primary action can render after the data it needs (a series' Play waits for its episodes). Until the user moves
 * focus themselves, the first button stands in and focus moves on to the primary action once it appears.
 */
export function useAutoFocus(
  ref: RefObject<HTMLElement | null>,
  ready: boolean,
  layout: Layout,
  preferredItemId?: string,
  /** The row it was selected in (home shows a title in several rows). */
  preferredRowId?: string,
): void {
  // The stand-in focused while the primary action wasn't rendered yet; null once there's nothing left to do.
  const standIn = useRef<HTMLElement | null>(null);

  useEffect(() => {
    standIn.current = null;
    const root = ref.current;
    if (!ready || !root) return;
    // A library card by its item id, or a catalog card (Seerr's, not on the server) by its key ("movie-603").
    const card =
      preferredItemId && SAFE_ID.test(preferredItemId)
        ? `[data-item-id="${preferredItemId}"], [data-catalog-key="${preferredItemId}"]`
        : null;
    // Row ids aren't selector-safe ("<guid>:0"): compared, not put in a selector.
    const row = [...root.querySelectorAll('[data-row-id]')].find(
      (r) => r.getAttribute('data-row-id') === preferredRowId,
    );
    const preferred = card
      ? ((row ?? root).querySelector<HTMLElement>(card) ?? root.querySelector<HTMLElement>(card))
      : null;
    if (layout !== 'tv') return preferred?.focus({ preventScroll: true });
    // The user is in a menu or dialog (the account menu, opened from the nav while home was loading): taking focus
    // would close it under them.
    if (
      document.activeElement?.closest(POPUP) ||
      document.activeElement?.matches('[data-tv-browsing] .lmn-nav__item')
    )
      return;
    const primary = root.querySelector<HTMLElement>(PRIMARY);
    const target = preferred ?? primary ?? root.querySelector<HTMLElement>('button, .lmn-card');
    // The hero's Play button is near the bottom of the viewport. Centering it crops the trailer.
    if (target?.closest('.lmn-hero, .lmn-details__topbar')) target.focus({ preventScroll: true });
    else target?.focus();
    if (preferred || primary || !target) return;

    standIn.current = target;
    // Any later focus change is the user's (or another view's) choice, and a pointer (a Magic Remote's) or wheel means
    // the user is already on their way: the primary action no longer takes over.
    const events = ['focusin', 'pointerdown', 'wheel'] as const;
    const settle = (): void => {
      standIn.current = null;
      events.forEach((type) => document.removeEventListener(type, settle, true));
    };
    events.forEach((type) => document.addEventListener(type, settle, { capture: true, passive: true }));
    return settle;
  }, [ready, layout, preferredItemId, preferredRowId]);

  useEffect(() => {
    const waiting = standIn.current;
    if (!waiting) return;
    const active = document.activeElement;
    // Focus still on the stand-in, or dropped to the body because the stand-in went away.
    if (active !== waiting && active !== document.body && active !== null) return;
    const primary = ref.current?.querySelector<HTMLElement>(PRIMARY);
    if (!primary) return;
    standIn.current = null;
    // The user may have scrolled on while it loaded; the page stays where they are.
    primary.focus({ preventScroll: true });
  });
}
