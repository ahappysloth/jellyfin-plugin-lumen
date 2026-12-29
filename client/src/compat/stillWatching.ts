/**
 * jellyfin-web's "Are you still watching?" (plugins/stillWatching, 12.x), which a user can set to ask after so many
 * episodes or so much time. It counts the episodes since playback began or it last asked, and nothing the person does
 * takes any off: it asks right after they start the next episode themselves. It has a reset of its own, for when they
 * answer, and Lumen calls that for whatever they do in the player. So it asks once nobody has touched anything for the
 * time chosen. A plugin without that reset is left as it is.
 */
import { STILL_WATCHING, STOCK_SELECTORS } from './registry';
import { webPluginSlot } from './webPlugin';

/**
 * `command` is jellyfin-web's own event (scripts/inputManager.js), also for another device's remote control. Not its
 * `unknown`: that one also comes with a message the server shows, which needs nobody here.
 */
const ACTIVITY = ['pointerdown', 'pointermove', 'click', 'wheel', 'keydown', 'command'];
/** What jellyfin-web takes for a move of the mouse: less can be a nudge, and a page that changes under it sends 0. */
const MOVED_PX = 10;
/** And within this time: a mouse on a desk nobody sits at drifts as far over an hour. */
const MOVED_MS = 1000;

/** A question, with a Cancel button (Stop here): a message the server shows is the same box with one button. */
const QUESTION = `${STOCK_SELECTORS.confirmDialog.selector} ${STOCK_SELECTORS.cancelButton.selector}`;

interface Plugins {
  ofType?(type: string): ({ id?: string; resetSession?(): void } | null)[];
}

function restart(win: Window): void {
  try {
    const plugins = webPluginSlot(win)?.pluginManager as Plugins | undefined;
    const plugin = plugins?.ofType?.(STILL_WATCHING.type).find((p) => p?.id === STILL_WATCHING.id);
    plugin?.[STILL_WATCHING.reset]?.();
  } catch {
    // jellyfin-web has changed: it asks as it does by itself
  }
}

/** Counts what the person does as watching, until the returned function is called. */
export function countActivity(win: Window = window): () => void {
  let from: { x: number; y: number; at: number } | null = null;
  const onActivity = (e: Event): void => {
    if (e.type === 'command' && (e as CustomEvent<{ command?: string } | null>).detail?.command === 'unknown')
      return;
    if (e.type === 'pointermove') {
      const { screenX: x, screenY: y } = e as PointerEvent;
      const at = Date.now();
      const recent = from && at - from.at < MOVED_MS ? from : null;
      const moved = recent && (Math.abs(x - recent.x) >= MOVED_PX || Math.abs(y - recent.y) >= MOVED_PX);
      if (!recent || moved) from = { x, y, at };
      if (!moved) return;
    }
    // While it asks, only its buttons answer it. The episode can end behind the question, and jellyfin-web then goes to
    // the next one again: counted as watching, a move of the mouse would let that one start unasked.
    if (win.document.querySelector(QUESTION)) return;
    restart(win);
  };
  // Capturing, on window: before anything that keeps an event to itself, and before what a press starts.
  ACTIVITY.forEach((type) => win.addEventListener(type, onActivity, { capture: true, passive: true }));
  return () => ACTIVITY.forEach((type) => win.removeEventListener(type, onActivity, true));
}
