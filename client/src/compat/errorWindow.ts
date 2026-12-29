/**
 * jellyfin-web's "Playback Error" window. Its playback manager shows it for more than it reports: a start the server
 * refused, a stream with no address and a missing player come with no event (playbackmanager.js
 * showPlaybackInfoErrorMessage, 12.1–12.4). Every one of them is worded by globalize.translate, the error's key and then
 * the window's title, so that's where it can be told which error it is, whatever the language. Its "Are you still
 * watching?" is worded there too. The words themselves aren't looked at.
 */
import { ERROR_WINDOW } from './registry';
import { webPluginDeps } from './webPlugin';

type Translate = (this: unknown, ...args: unknown[]) => unknown;

let heard: { onError(key: string): void; onQuestion(): void } | null = null;
const watched = new WeakSet<object>();

/** Tells `next` of each window from now on, in place of who was told before; null for nobody. */
export function watchErrorWindow(next: typeof heard): void {
  heard = next;
  try {
    const globalize = webPluginDeps(window)?.globalize as { translate?: Translate } | undefined;
    const translate = globalize?.translate;
    if (!next || !globalize || typeof translate !== 'function' || watched.has(globalize)) return;
    let before: unknown;
    globalize.translate = function (this: unknown, ...args: unknown[]): unknown {
      const [key] = args;
      try {
        if (key === ERROR_WINDOW.title && typeof before === 'string') heard?.onError(before);
        if (key === ERROR_WINDOW.question) heard?.onQuestion();
      } catch {
        // The text is what jellyfin-web is here for.
      }
      before = key;
      return translate.apply(this, args);
    };
    watched.add(globalize);
  } catch {
    // jellyfin-web has changed: its error windows go unseen.
  }
}
