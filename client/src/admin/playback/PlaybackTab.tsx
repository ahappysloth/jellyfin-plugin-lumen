import { useEffect, useRef, useState } from 'preact/hooks';
import { formatDateTime, formatTime } from '../../util/locale';
import type { AdminApi } from '../adminApi';
import { Card } from '../controls';
import { copyText } from '../copyText';
import {
  advice,
  facts,
  failureText,
  lastFailure,
  momentText,
  outcomeText,
  patterns,
  type PlaybackProblem,
  problemsText,
  recovered,
  shownText,
  streamText,
} from './playbackModel';

const PAGE = 20;
/** As exact as Jellyfin's log needs. */
const TO_THE_SECOND: Intl.DateTimeFormatOptions = { hour: 'numeric', minute: '2-digit', second: '2-digit' };

function Problem({ problem }: { problem: PlaybackProblem }) {
  const last = lastFailure(problem);
  const shown = shownText(problem);
  return (
    <li class="lmna-health__row" data-problem>
      <div class="lmna-health__head">
        <h2 class="lmna-health__title">{problem.Title}</h2>
      </div>
      <p class="lmna-health__detail">
        {problem.User}, {problem.Device}, {formatDateTime(new Date(problem.At))}
      </p>
      <dl class="lmna-health__facts">
        <dt>What failed</dt>
        <dd>{failureText(last)}</dd>
        {shown && (
          <>
            <dt>What they saw</dt>
            <dd>{shown}</dd>
          </>
        )}
        <dt>Stream</dt>
        <dd>{streamText(last)}</dd>
        <dt>Result</dt>
        <dd>{outcomeText(problem)}</dd>
        {!recovered(problem) && (
          <>
            <dt>What to try</dt>
            <dd>{advice(last, problem.Shown)}</dd>
          </>
        )}
      </dl>
      <details class="lmna-health__ids">
        <summary class="focusable">Technical details</summary>
        {problem.Failures.map((failure, i) => (
          <div key={i}>
            <p>
              {i + 1}. {failureText(failure)}
            </p>
            {facts(failure).map(([label, value]) => (
              <p key={label}>
                {label}: <code>{value}</code>
              </p>
            ))}
          </div>
        ))}
        {!!problem.Timeline?.length && (
          <div>
            <p>What happened, by the server's clock</p>
            {problem.Timeline.map((moment, i) => (
              <p key={i}>
                <code>{formatTime(new Date(moment.At), TO_THE_SECOND)}</code> {momentText(moment)}
              </p>
            ))}
          </div>
        )}
      </details>
    </li>
  );
}

/**
 * The Playback tab: every playback problem devices reported, newest first, what keeps happening, and where to look.
 * Loaded each time the tab opens, as problems arrive while the page is open.
 */
export function PlaybackTab({
  api,
  confirm,
  onUpFromTop,
  copy = copyText,
}: {
  api: AdminApi;
  confirm: (message: string) => boolean;
  /** Up from the top buttons on a TV: back to the tab strip. */
  onUpFromTop?: () => void;
  copy?: (text: string) => Promise<boolean>;
}) {
  const [problems, setProblems] = useState<PlaybackProblem[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState('');
  const [manual, setManual] = useState<string | null>(null);
  const [shown, setShown] = useState(PAGE);
  const refresh = useRef<HTMLButtonElement>(null);

  const run = async (work: () => Promise<void>, failed: string): Promise<void> => {
    setBusy(true);
    setMessage('');
    setManual(null);
    try {
      await work();
    } catch {
      setMessage(failed);
    } finally {
      setBusy(false);
    }
  };
  const load = (): Promise<void> =>
    run(async () => setProblems(await api.getPlaybackProblems()), "Couldn't load the playback problems.");
  useEffect(() => {
    void load();
  }, []);

  const clear = (): void => {
    if (busy) return;
    if (!confirm('Clear the list of playback problems? Jellyfin’s log keeps its lines.')) return;
    // Clear is disabled once the list is empty, and a TV's D-pad would be left nowhere.
    refresh.current?.focus();
    void run(async () => {
      await api.clearPlaybackProblems();
      setProblems([]);
    }, "Couldn't clear the list.");
  };
  const onCopy = async (): Promise<void> => {
    if (busy) return;
    const text = problemsText(problems!);
    const ok = await copy(text);
    setManual(ok ? null : text);
    setMessage(
      ok
        ? 'Copied, without users, titles or addresses.'
        : "Couldn't copy here. Select the report below and copy it.",
    );
  };

  const repeated = patterns(problems ?? []);
  const unresolved = (problems ?? []).filter((p) => !recovered(p)).length;
  const none = !problems?.length;
  return (
    <div
      class="focuscontainer-y"
      onKeyDown={(e) => {
        if (e.key !== 'ArrowUp' || !onUpFromTop) return;
        if (!(e.target as HTMLElement).closest('.lmna-health__actions')) return;
        e.preventDefault();
        e.stopPropagation();
        onUpFromTop();
      }}
    >
      <Card
        title="Playback problems"
        intro="When a video fails or stops moving in Lumen, on the web or Lumen's TV app, it's listed here and in Jellyfin's log as “Playback problem”. Other Jellyfin apps don't report theirs. The newest 200 are kept."
      >
        <div class="lmna-health__bar">
          <p class="lmna-health__summary" role="status">
            {message ||
              (busy
                ? 'Loading…'
                : problems &&
                  (none
                    ? 'No playback problems reported.'
                    : `${problems.length} reported. ${unresolved} not known to have recovered.`))}
          </p>
          <div class="lmna-health__actions">
            {/* While it's busy they stay focusable: a disabled button loses the focus, and a TV's D-pad its place. */}
            <button
              ref={refresh}
              type="button"
              class="lmna-btn"
              aria-disabled={busy || undefined}
              onClick={() => !busy && void load()}
            >
              Refresh
            </button>
            <button
              type="button"
              class="lmna-btn"
              disabled={none}
              aria-disabled={busy || undefined}
              onClick={() => void onCopy()}
            >
              Copy report
            </button>
            <button
              type="button"
              class="lmna-btn"
              disabled={none}
              aria-disabled={busy || undefined}
              onClick={clear}
            >
              Clear
            </button>
          </div>
        </div>
        {manual && (
          <textarea
            class="lmna-health__manual"
            readOnly
            value={manual}
            aria-label="Playback report"
            rows={8}
          />
        )}
      </Card>

      {repeated.length > 0 && (
        <Card title="What keeps happening">
          <ul class="lmna-health__list">
            {repeated.map((p) => (
              <li key={p.key} class="lmna-health__row">
                <h2 class="lmna-health__title">{p.text}</h2>
                <p class="lmna-health__message">
                  {p.count} times, {p.titles === 1 ? '1 title' : `${p.titles} titles`}
                </p>
              </li>
            ))}
          </ul>
        </Card>
      )}

      {!none && (
        <Card title="Newest first">
          <ul class="lmna-health__list">
            {problems.slice(0, shown).map((problem) => (
              <Problem key={problem.Id + problem.User} problem={problem} />
            ))}
          </ul>
          {problems.length > shown && (
            <button type="button" class="lmna-btn" onClick={() => setShown(shown + PAGE)}>
              Show more
            </button>
          )}
        </Card>
      )}
    </div>
  );
}
