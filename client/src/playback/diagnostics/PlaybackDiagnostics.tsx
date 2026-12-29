import { render } from 'preact';
import { useEffect, useLayoutEffect, useReducer, useRef, useState } from 'preact/hooks';
import { isBackKey } from '../../compat/jellyfin';
import { getPlaybackManager } from '../../compat/playbackManager';
import { showToast } from '../../components/Toast';
import { parseRoute } from '../../takeover/routes';
import { reloadPage } from '../../util/reloadPage';
import { registerSessionCache } from '../../util/sessionCaches';
import type { ViewContext } from '../../views/context';
import { clearStarting } from '../starting';
import { diagnosticsStrings as text } from './diagnosticsStrings';
import { problemText, reportText, type Report } from './report';
import { currentReport, deadPlayback, endWatch, forget, isLive, startedSince, watchPlayer } from './watch';

export { note } from './trail';

/** Lumen's root is hidden while jellyfin-web shows a page of its own: anything in it would be there unseen. */
const hidden = (root: Element): boolean => getComputedStyle(root).display === 'none';

/** Starts the watch, and says so when playback fails and nothing else takes over. */
export function watch(ctx: ViewContext): void {
  const build = ctx.config.BuildHash;
  watchPlayer(ctx, (report) => {
    // The player's page never opened: the loading screen (or nothing) is over a video that isn't starting, and a toast
    // would be under it.
    if (report.outcome !== 'gaveUp' && parseRoute(location.hash).kind !== 'player')
      return showDetails(report, build, () => {
        // Failed for good: closing puts the dead player away. A stall, or a retry that came late, is left to go on.
        if (report.outcome !== 'notRetried' || !isLive(report)) return;
        if (startedSince()) return;
        const dead = deadPlayback(report);
        const pm = getPlaybackManager();
        clearStarting();
        forget();
        if (!dead) return;
        // Its black page would stay. Without a player to stop, or in a group, where Stop is a request to stop everyone,
        // a reload is what clears it.
        if (dead.player && !pm?.syncPlayEnabled) pm?.stop?.(dead.player);
        else reloadPage();
      });
    showToast(report.outcome === 'checking' ? text.stalled : text.failed, {
      label: text.details,
      onSelect: () => showDetails(report, build),
    });
  });
}

function DetailsDialog({
  report,
  build,
  auto,
  onClose,
  onGone,
}: {
  report: Report;
  build: string;
  /** Opened by itself: it goes by itself too, if the video plays after all. */
  auto: boolean;
  onClose: () => void;
  /** It has nothing to be about, or nowhere to show, any more. */
  onGone: () => void;
}) {
  const [, redraw] = useReducer((n: number) => n + 1, 0);
  useEffect(() => {
    const timer = setInterval(() => {
      const over = report.outcome === 'recovered' || report.outcome === 'resumed' || !isLive(report);
      const root = document.getElementById('lmn-root');
      if ((auto && over) || (root && hidden(root))) onGone();
      else redraw(undefined);
    }, 500);
    return () => clearInterval(timer);
  }, []);
  const panel = useRef<HTMLDivElement>(null);
  const [copy, setCopy] = useState<string>(text.copy);
  const last = report.problems[report.problems.length - 1]!;
  const body = reportText(report, build);
  useLayoutEffect(() => {
    panel.current?.querySelector<HTMLElement>('.lmn-button--primary')?.focus({ preventScroll: true });
    // On `window`, ahead of the player's own Back and jellyfin-web's shortcuts, which would act behind the dialog.
    const onKey = (e: KeyboardEvent): void => {
      const arrow = /^Arrow|^Tab$/.test(e.key);
      if (!arrow && !isBackKey(e)) return e.stopPropagation();
      e.preventDefault();
      e.stopPropagation();
      if (!arrow) return onClose();
      if (/Up|Down/.test(e.key)) return void (panel.current!.scrollTop += e.key === 'ArrowUp' ? -80 : 80);
      const buttons = Array.from(panel.current!.querySelectorAll('button'));
      buttons[document.activeElement === buttons[0] ? 1 : 0]?.focus();
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, []);
  const onCopy = (): void => {
    copyText(body).then(
      () => setCopy(text.copyDone),
      () => setCopy(text.copyFailed),
    );
  };
  return (
    // Over the loading screen, which is over everything else (player.css).
    <div class="lmn-dialog" style={{ zIndex: 2001 }}>
      <div
        ref={panel}
        class="lmn-dialog__panel focuscontainer"
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="lmn-problem-title"
        aria-describedby="lmn-problem-help"
      >
        <h2 id="lmn-problem-title" class="lmn-dialog__title">
          {text.title}
        </h2>
        <p id="lmn-problem-help" class="lmn-dialog__text">
          {text.help[last.kind]}
          {report.outcome === 'notRetried' && last.stream.canConvert && ` ${text.tryConversion}`}
        </p>
        <pre
          class="lmn-dialog__text"
          style={{ whiteSpace: 'pre-wrap', fontSize: '12px', userSelect: 'text' }}
        >
          {body}
        </pre>
        <div class="lmn-dialog__actions">
          <button type="button" class="lmn-button lmn-button--secondary" onClick={onCopy}>
            <span aria-live="polite">{copy}</span>
          </button>
          <button type="button" class="lmn-button lmn-button--primary" onClick={onClose}>
            {text.close}
          </button>
        </div>
      </div>
    </div>
  );
}

let closeOpen: ((dismissed: boolean) => void) | null = null;
registerSessionCache(() => {
  closeOpen?.(false);
  endWatch();
});

/** Shows a report; `after` runs when the user closes it, not when it goes by itself. Outside the page's own tree: it outlives a change of page, as the loading screen does. */
export function showDetails(report: Report, build: string, after?: () => void): void {
  closeOpen?.(false);
  const root = document.getElementById('lmn-root') ?? document.body;
  if (hidden(root)) return;
  const host = root.appendChild(document.createElement('div'));
  const returnFocus = document.activeElement as HTMLElement | null;
  const close = (dismissed: boolean): void => {
    if (closeOpen !== close) return;
    closeOpen = null;
    render(null, host);
    host.remove();
    if (dismissed) after?.();
    returnFocus?.focus({ preventScroll: true });
  };
  closeOpen = close;
  render(
    <DetailsDialog
      report={report}
      build={build}
      auto={!!after}
      onClose={() => close(true)}
      onGone={() => close(false)}
    />,
    host,
  );
}

/** navigator.clipboard needs https; Jellyfin is often plain http on a home network, where the old way still works. */
async function copyText(value: string): Promise<void> {
  if (navigator.clipboard) return navigator.clipboard.writeText(value);
  const area = document.body.appendChild(document.createElement('textarea'));
  const focused = document.activeElement as HTMLElement | null;
  area.value = value;
  area.select();
  const done = document.execCommand('copy');
  area.remove();
  focused?.focus({ preventScroll: true });
  if (!done) throw new Error('copy refused');
}

/** The last problem with what's playing, as rows of Playback info (views/player/PlayerExtras.tsx). */
export function ProblemRows({ build, item }: { build: string; item: string | undefined }) {
  const [, redraw] = useReducer((n: number) => n + 1, 0);
  useEffect(() => {
    const timer = setInterval(() => redraw(undefined), 2000);
    return () => clearInterval(timer);
  }, []);
  const report = currentReport(item);
  if (!report) return null;
  return (
    <>
      <div class="lmn-player-info__row">
        <dt>{text.lastProblem}</dt>
        <dd>{problemText(report.problems[report.problems.length - 1]!)}</dd>
      </div>
      <div class="lmn-player-info__row">
        <dt>{text.result}</dt>
        <dd>
          {text.outcomes[report.outcome]}{' '}
          <button type="button" class="lmn-panel__speed" onClick={() => showDetails(report, build)}>
            {text.details}
          </button>
        </dd>
      </div>
    </>
  );
}
