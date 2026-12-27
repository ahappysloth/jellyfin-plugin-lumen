/**
 * "Compare with original": a short piece of an optimized file and of the original that's still kept, switched between
 * as they play, so an administrator can see what optimizing did before deleting the original.
 *
 * The server makes one video of both (Optimize/OptimizeCompare.cs), the original above the optimized version; the page
 * shows one half of it at a time. They're the same frame of the same video, so switching shows the difference between
 * the files and nothing else. Opened from a title's menu (./lazyCompare.ts) and from the settings page's Optimize tab,
 * which has this in its own bundle.
 */
import { render } from 'preact';
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { clock } from '../../admin/playback/playbackModel';
import { codecLabel, fileCodecLabel, formatBytes } from '../../admin/storageFormat';
import { isBackKey, type JellyfinApiClient } from '../../compat/jellyfin';
import { Icon } from '../../components/icons';
import { onNavigate } from '../../takeover/navigation';
import { type CompareApi, CompareError, type Comparison, createCompareApi } from './compareApi';
import { compareStrings as t } from './compareStrings';

/** How long the slider must rest before the clip at its new place is asked for: each arrow key press moves it. */
export const SETTLE_MS = 400;

const codec = (name: string): string => {
  const key = name.toUpperCase();
  const label = codecLabel(key);
  return label === key ? fileCodecLabel('Other', name) : label;
};

const words = (error: unknown): string => (error instanceof CompareError ? error.message : t.noAnswer);

/** What the page is waiting for: the server's look at the files, a clip (how far it has got), or its download. */
type Wait = 'look' | 'load' | number;

export function CompareDialog({ api, id, onClose }: { api: CompareApi; id: string; onClose: () => void }) {
  const panel = useRef<HTMLDivElement>(null);
  const video = useRef<HTMLVideoElement>(null);
  const [pair, setPair] = useState<Comparison | null>(null);
  const [wait, setWait] = useState<Wait | null>('look');
  const [problem, setProblem] = useState('');
  /** The clip on screen, kept there while the next one is made. */
  const [clip, setClip] = useState<string | null>(null);
  const [ratio, setRatio] = useState(16 / 9);
  const [optimized, setOptimized] = useState(false);
  const [playing, setPlaying] = useState(true);
  const [detail, setDetail] = useState(false);
  const [full, setFull] = useState(false);
  /** Where the slider is, and where the clip asked for starts. */
  const [place, setPlace] = useState(0);
  const [at, setAt] = useState(0);
  const [attempt, setAttempt] = useState(0);
  const settling = useRef<ReturnType<typeof setTimeout>>(undefined);
  const latest = useRef(onClose);
  latest.current = onClose;

  useEffect(() => {
    if (pair) return;
    const page = new AbortController();
    setProblem('');
    setWait('look');
    api.look(id, page.signal).then(
      (found) => {
        // Not the start, which is logos on black in most films.
        const from = Math.floor(Math.max(0, found.Seconds - found.ClipSeconds) / 4);
        setPlace(from);
        setAt(from);
        setRatio(found.Width / found.Height || 16 / 9);
        setPair(found);
      },
      (error: unknown) => {
        if (page.signal.aborted) return;
        setWait(null);
        setProblem(words(error));
      },
    );
    return () => page.abort();
  }, [attempt]);

  useEffect(() => {
    if (!pair) return;
    const page = new AbortController();
    setProblem('');
    setWait(0);
    api
      .clip(id, at, detail, page.signal, (percent) => {
        if (!page.signal.aborted) setWait(percent === null ? 'load' : Math.round(percent));
      })
      .then(
        (blob) => {
          if (page.signal.aborted) return;
          setClip(URL.createObjectURL(blob));
          setWait(null);
        },
        (error: unknown) => {
          if (page.signal.aborted) return;
          // The one before isn't what the slider says.
          setClip(null);
          setWait(null);
          setProblem(words(error));
        },
      );
    // Closing, or asking for another piece, tells the server to stop making this one.
    return () => page.abort();
  }, [pair, at, detail, attempt]);

  useEffect(() => () => void (clip && URL.revokeObjectURL(clip)), [clip]);
  useEffect(() => () => clearTimeout(settling.current), []);

  useLayoutEffect(() => {
    panel.current?.querySelector<HTMLElement>('button')?.focus({ preventScroll: true });
    // Back and Escape wherever focus is, before jellyfin-web sees them (it would go back a page).
    const onKey = (e: KeyboardEvent): void => {
      if (!isBackKey(e)) return;
      e.preventDefault();
      e.stopPropagation();
      if (document.fullscreenElement) void document.exitFullscreen();
      else latest.current();
    };
    const onFull = (): void => setFull(!!document.fullscreenElement);
    document.addEventListener('keydown', onKey, true);
    document.addEventListener('fullscreenchange', onFull);
    const stopNavigation = onNavigate(() => latest.current());
    return () => {
      document.removeEventListener('keydown', onKey, true);
      document.removeEventListener('fullscreenchange', onFull);
      stopNavigation();
    };
  }, []);

  const onKeyDown = (e: KeyboardEvent): void => {
    // jellyfin-web moves focus and seeks by keys of its own.
    e.stopPropagation();
    if (e.key !== 'Tab') return;
    const stops = panel.current!.querySelectorAll<HTMLElement>('button, input');
    const first = stops[0]!;
    const last = stops[stops.length - 1]!;
    const from = document.activeElement;
    // On the panel itself after a click on the picture.
    const inside = from !== panel.current && panel.current!.contains(from);
    if (inside && from !== (e.shiftKey ? first : last)) return;
    e.preventDefault();
    (e.shiftKey ? last : first).focus();
  };

  const togglePlay = (): void => {
    if (!video.current) return;
    if (video.current.paused) void video.current.play().catch(() => undefined);
    else video.current.pause();
  };
  const toggleFull = (): void => {
    const change = full ? document.exitFullscreen() : panel.current!.requestFullscreen();
    change.catch(() => undefined);
  };

  const furthest = pair ? Math.floor(Math.max(0, pair.Seconds - pair.ClipSeconds)) : 0;
  const status =
    wait === 'look' ? t.looking : wait === 'load' ? t.loading : wait !== null ? t.making(wait) : '';
  const version = (isOptimized: boolean, label: string, size: number, name: string) => (
    <button
      type="button"
      class="lmn-compare__version"
      aria-pressed={optimized === isOptimized}
      onClick={() => setOptimized(isOptimized)}
    >
      <strong>{label}</strong> {formatBytes(size)} · {codec(name)}
    </button>
  );
  return (
    <div
      class="lmn-compare"
      onPointerDown={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div
        ref={panel}
        class={`lmn-compare__panel${full ? ' is-full' : ''}`}
        role="dialog"
        aria-modal="true"
        aria-labelledby="lmn-compare-title"
        tabIndex={-1}
        onKeyDown={onKeyDown}
      >
        <div class="lmn-compare__head">
          <h2 id="lmn-compare-title">
            {t.title}
            {pair && <span>{pair.Name}</span>}
          </h2>
          <button type="button" class="lmn-compare__icon" aria-label={t.close} onClick={onClose}>
            <Icon name="close" size={20} />
          </button>
        </div>
        <div class="lmn-compare__picture" style={{ '--ratio': String(ratio) }}>
          {/* For a pointer: the buttons under it do the same for the keyboard and a screen reader. */}
          <div
            class={`lmn-compare__frame${wait !== null ? ' is-waiting' : ''}`}
            onClick={() => clip && setOptimized(!optimized)}
          >
            {clip && (
              <video
                ref={video}
                class={optimized ? 'is-optimized' : ''}
                src={clip}
                muted
                playsInline
                autoPlay={playing}
                loop
                aria-label={optimized ? t.optimized : t.original}
                onLoadedMetadata={(e) => {
                  const { videoWidth, videoHeight } = e.currentTarget;
                  if (videoWidth && videoHeight) setRatio(videoWidth / (videoHeight / 2));
                }}
                onPlay={() => setPlaying(true)}
                onPause={() => setPlaying(false)}
                onError={() => setProblem(t.cantPlay)}
              />
            )}
          </div>
          {clip && !problem && (
            <span class="lmn-compare__label" aria-hidden="true">
              {optimized ? t.optimized : t.original}
            </span>
          )}
          <div class="lmn-compare__status">
            <p role="status">{status}</p>
            {problem && (
              <>
                <p role="alert">{problem}</p>
                <button
                  type="button"
                  class="lmn-compare__button"
                  onClick={() => {
                    // The button goes with the message: focus stays in the dialog.
                    panel.current?.querySelector<HTMLElement>('button')?.focus({ preventScroll: true });
                    setAttempt(attempt + 1);
                  }}
                >
                  {t.tryAgain}
                </button>
              </>
            )}
          </div>
        </div>
        {pair && (
          <>
            <div class="lmn-compare__bar">
              <div class="lmn-compare__versions" role="group" aria-label={t.version}>
                {version(false, t.original, pair.OriginalSize, pair.OriginalCodec)}
                {version(true, t.optimized, pair.OptimizedSize, pair.OptimizedCodec)}
              </div>
              <button
                type="button"
                class="lmn-compare__icon"
                aria-label={playing ? t.pause : t.play}
                onClick={togglePlay}
              >
                <Icon name={playing ? 'pause' : 'play'} size={18} />
              </button>
              {pair.Detail && (
                <button
                  type="button"
                  class="lmn-compare__button"
                  aria-pressed={detail}
                  onClick={() => setDetail(!detail)}
                >
                  {t.detail}
                </button>
              )}
              {document.fullscreenEnabled && (
                <button type="button" class="lmn-compare__button" onClick={toggleFull}>
                  {full ? t.exitFullscreen : t.fullscreen}
                </button>
              )}
            </div>
            {furthest > 0 && (
              <div class="lmn-compare__place">
                <input
                  type="range"
                  min={0}
                  max={furthest}
                  step={1}
                  value={place}
                  aria-label={t.moment}
                  aria-valuetext={clock(place)}
                  onInput={(e) => {
                    const to = Number(e.currentTarget.value);
                    setPlace(to);
                    clearTimeout(settling.current);
                    settling.current = setTimeout(() => setAt(to), SETTLE_MS);
                  }}
                />
                <span aria-hidden="true">
                  {clock(place)} / {clock(Math.floor(pair.Seconds))}
                </span>
              </div>
            )}
            <p class="lmn-compare__note">
              {pair.Detail && `${detail ? t.cropped : t.smaller} `}
              {t.about(Math.min(pair.ClipSeconds, Math.ceil(pair.Seconds)))}
            </p>
          </>
        )}
      </div>
    </div>
  );
}

/** Opens the comparison of the optimizer result `id`, until closed; focus then goes back to `returnFocus`. */
export function openCompareDialog(client: JellyfinApiClient, id: string, returnFocus: Element | null): void {
  const host = document.createElement('div');
  document.body.appendChild(host);
  const close = (): void => {
    if (!host.isConnected) return;
    render(null, host);
    host.remove();
    if (returnFocus instanceof HTMLElement && returnFocus.isConnected)
      returnFocus.focus({ preventScroll: true });
  };
  render(<CompareDialog api={createCompareApi(client)} id={id} onClose={close} />, host);
}
