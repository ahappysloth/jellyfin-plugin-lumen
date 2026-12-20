import { useEffect, useRef } from 'preact/hooks';
import type { PlaybackManager } from '../../compat/playbackManager';
import type { ViewContext } from '../context';
import type { PlayerSnapshot } from './playerState';

/** Stream indexes vary between episodes. Only an explicit Off carries over, until a track is chosen. */
export function useTvSubtitles(
  ctx: ViewContext,
  snap: PlayerSnapshot | null,
  manager: PlaybackManager | null,
) {
  const item = snap?.item;
  const key =
    ctx.layout === 'tv' && item?.Type === 'Episode' && item.SeriesId && snap?.player.isLocalPlayer !== false
      ? `lumen:subtitles-off:${ctx.userId}:${item.SeriesId}`
      : null;
  const checked = useRef(false);
  useEffect(() => {
    checked.current = false;
  }, [key, item?.Id]);
  useEffect(() => {
    if (!key || !item?.Id || !snap || !manager || checked.current) return;
    // Tracks may arrive after playback starts. A switch can restart playback, so try only once.
    if (snap.subtitleIndex < 0 || !snap.subtitleTracks.length) return;
    checked.current = true;
    try {
      if (localStorage.getItem(key)) manager.setSubtitleStreamIndex(-1, snap.player);
    } catch {
      // WebView storage or track switching unavailable. Leave the manual control usable.
    }
  }, [key, item?.Id, snap?.subtitleIndex, snap?.subtitleTracks.length]);

  if (!key) return undefined;
  return (index: number) => {
    checked.current = true;
    try {
      if (index === -1) localStorage.setItem(key, '1');
      else localStorage.removeItem(key);
    } catch {
      // This choice will apply only to the current episode.
    }
  };
}

/** Own the remote before jellyfin-web can turn a focus move into a seek or a volume change. */
export function useTvControls(tv: boolean) {
  const tracks = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (!tv) return;
    let top: HTMLElement | null = null;
    const onKey = (event: KeyboardEvent): void => {
      const from = event.target;
      const key = event.key;
      if (
        !key.startsWith('Arrow') ||
        event.defaultPrevented ||
        event.altKey ||
        event.ctrlKey ||
        event.metaKey ||
        event.shiftKey ||
        !(from instanceof HTMLElement)
      )
        return;
      const osd = tracks.current?.closest('.lmn-osd');
      if (
        !osd ||
        osd.classList.contains('has-panel') ||
        document.querySelector('.dialogContainer .dialog.opened')
      )
        return;
      const header = from.closest('.lmn-player__top');
      const controls = from.closest('.lmn-player__controls');
      const seek = osd.querySelector<HTMLElement>('.lmn-seek:not(.is-disabled)');
      const play = osd.querySelector<HTMLElement>('.lmn-player__controls button');
      const up = key === 'ArrowUp';
      const horizontal = !up && key !== 'ArrowDown';
      let target: HTMLElement | null | undefined;
      if (
        from === document.body ||
        from.matches('video, .lmn-player__surface') ||
        ((header || controls || from === seek) && osd.classList.contains('is-idle'))
      ) {
        // A wake press must never act on a slider that kept focus while invisible.
        target = up ? tracks.current : horizontal && seek ? seek : play;
      } else if (horizontal) {
        if (from === seek || from.matches('input') || (!header && !controls)) return;
        const buttons = Array.from((header ?? controls)!.querySelectorAll<HTMLElement>('button:enabled'));
        target = buttons[buttons.indexOf(from) + (key === 'ArrowLeft' ? -1 : 1)];
      } else if (header) {
        top = from;
        if (!up) target = seek ?? play;
      } else if (from === seek || controls) {
        const above = top?.isConnected ? top : tracks.current;
        if (up) target = controls && seek ? seek : above;
        else target = controls ? osd.querySelector<HTMLElement>('.lmn-seg button:enabled') : play;
      } else return;
      event.preventDefault();
      event.stopPropagation();
      target?.focus({ preventScroll: true });
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [tv]);
  return tracks;
}
