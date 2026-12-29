import { useEffect, useRef, useState } from 'preact/hooks';
import { RequestError } from '../../api/lumenApi';
import type { CatalogState, CatalogTitle, RequestResult } from '../../api/types';
import { isBackKey } from '../../compat/jellyfin';
import { Icon } from '../../components/icons';
import { toggleOnEnter } from '../../components/toggleOnEnter';
import { strings } from '../../strings';
import type { ViewContext } from '../context';
import { stateLabel } from './catalog';
import { titleStrings } from './titleStrings';

interface Props {
  title: CatalogTitle;
  ctx: ViewContext;
  onClose: () => void;
  /** After Seerr accepted the request; `seasons` is null for a movie. */
  onRequested: (result: RequestResult, seasons: number[] | null) => void;
}

/** A title's state once Seerr has accepted a request for it (a partly available show stays partly available). */
export function requestedState(title: CatalogTitle, result: RequestResult): CatalogState {
  if (title.State === 'PartlyAvailable') return 'PartlyAvailable';
  return result.State === 'None' ? 'Requested' : result.State;
}

/** The title once Seerr has accepted a request for those of its seasons (null: a movie, or all of them). */
export function afterRequest(
  title: CatalogTitle,
  result: RequestResult,
  seasons: number[] | null,
): CatalogTitle {
  const Seasons = title.Seasons.map((s) =>
    s.State === 'None' && (seasons === null || seasons.includes(s.Number))
      ? { ...s, State: 'Requested' as const }
      : s,
  );
  return {
    ...title,
    State: requestedState(title, result),
    Seasons,
    CanRequest: title.MediaType === 'tv' && Seasons.some((s) => s.State === 'None'),
  };
}

type Phase =
  | { kind: 'form' }
  | { kind: 'sending' }
  | { kind: 'done'; pending: boolean }
  | { kind: 'error'; message: string };

/**
 * Confirms a request. A movie is one step; a show lists its seasons with what's already available or requested
 * (those can't be picked again). Seerr decides permissions, quota and approval; its answer is shown as-is.
 */
export function RequestDialog({ title, ctx, onClose, onRequested }: Props) {
  const requestable = title.Seasons.filter((s) => s.State === 'None').map((s) => s.Number);
  const [selected, setSelected] = useState<Set<number>>(() => new Set(requestable));
  const [phase, setPhase] = useState<Phase>({ kind: 'form' });
  const panel = useRef<HTMLDivElement>(null);
  const opener = useRef<Element | null>(document.activeElement);
  const isTv = title.MediaType === 'tv';
  const allSelected = requestable.length > 0 && requestable.every((n) => selected.has(n));

  // Focus goes back to the button that opened the dialog, or to the first one beside it if the request took it away.
  useEffect(() => {
    const back = opener.current as HTMLElement | null;
    const beside = back?.parentElement;
    return () =>
      (back?.isConnected ? back : beside?.querySelector<HTMLElement>('button, a'))?.focus?.({
        preventScroll: true,
      });
  }, []);
  // Focus starts on the main button, and waits on the dialog itself while that's disabled for sending. Left to drop to
  // the page, it would take a remote's arrows and Back there.
  useEffect(() => {
    (panel.current?.querySelector<HTMLElement>('[data-autofocus]:not([disabled])') ?? panel.current)?.focus();
  }, [phase.kind]);

  const toggle = (n: number): void =>
    setSelected((current) => {
      const next = new Set(current);
      if (next.has(n)) next.delete(n);
      else next.add(n);
      return next;
    });

  const send = (): void => {
    // Always name the seasons: "all" would also cover seasons Seerr adds later.
    const seasons = isTv ? [...selected].sort((a, b) => a - b) : null;
    setPhase({ kind: 'sending' });
    ctx.api
      .requestTitle(title.MediaType, title.TmdbId, seasons ?? undefined)
      .then((result) => {
        onRequested(result, seasons);
        setPhase({ kind: 'done', pending: result.NeedsApproval });
      })
      .catch((error: unknown) =>
        setPhase({
          kind: 'error',
          message: (error instanceof RequestError && error.message) || titleStrings.requestFailed,
        }),
      );
  };

  const onKeyDown = (e: KeyboardEvent): void => {
    if (isBackKey(e)) {
      // Even while sending (when it can't close yet), Back must not reach jellyfin-web, which would leave the page.
      e.preventDefault();
      e.stopPropagation();
      if (phase.kind !== 'sending') onClose();
      return;
    }
    const root = panel.current;
    if (!root) return;
    const focusTo = (to: HTMLElement | null | undefined): void => {
      e.preventDefault();
      e.stopPropagation();
      to?.focus();
    };
    // Up and Down join the seasons and the main button. jellyfin-web's D-pad goes by what's nearest: the X above the
    // buttons, and Cancel below the seasons.
    const seasons = root.querySelectorAll<HTMLElement>('input:not([disabled])');
    const lastSeason = seasons[seasons.length - 1];
    const main = root.querySelector<HTMLElement>('[data-autofocus]:not([disabled])');
    const at = document.activeElement;
    if (e.key === 'ArrowUp' && lastSeason && at?.closest('.lmn-dialog__actions')) return focusTo(lastSeason);
    if (e.key === 'ArrowDown' && main && at === lastSeason) return focusTo(main);
    const focusable = root.querySelectorAll<HTMLElement>('button:not([disabled]), input:not([disabled])');
    const first = focusable[0];
    const last = focusable[focusable.length - 1];
    // The dialog itself has focus (it was sending, or its blank space was clicked): the D-pad finds nothing from there,
    // as every control is inside it.
    if (at === root && e.key.startsWith('Arrow')) return focusTo(main ?? first);
    if (e.key !== 'Tab') return;
    // Keep Tab inside the dialog.
    if (e.shiftKey ? at === first || at === root : at === last || !first) focusTo(e.shiftKey ? last : first);
  };

  const headingId = `lmn-request-${title.Key}`;
  return (
    <div
      class="lmn-dialog"
      onPointerDown={(e) => {
        if (e.target === e.currentTarget && phase.kind !== 'sending') onClose();
      }}
    >
      <div
        ref={panel}
        class="lmn-dialog__panel focuscontainer"
        role="dialog"
        aria-modal="true"
        aria-labelledby={headingId}
        tabIndex={-1}
        onKeyDown={onKeyDown}
      >
        {/* Like Escape and the backdrop, closing waits for an in-flight request to settle. */}
        <button
          type="button"
          class="lmn-dialog__close"
          aria-label={titleStrings.close}
          disabled={phase.kind === 'sending'}
          onClick={onClose}
        >
          <Icon name="close" size={20} />
        </button>
        <h2 id={headingId} class="lmn-dialog__title">
          {titleStrings.requestTitle(title.Title)}
        </h2>

        {phase.kind === 'done' || phase.kind === 'error' ? (
          <>
            <p class={`lmn-dialog__outcome${phase.kind === 'error' ? ' is-error' : ''}`} role="status">
              <Icon name={phase.kind === 'error' ? 'info' : 'check'} size={22} />
              {phase.kind === 'error'
                ? phase.message
                : phase.pending
                  ? titleStrings.requestPending
                  : titleStrings.requestDone}
            </p>
            <div class="lmn-dialog__actions">
              {phase.kind === 'error' && (
                <button
                  type="button"
                  class="lmn-button lmn-button--secondary"
                  onClick={() => setPhase({ kind: 'form' })}
                >
                  {strings.retry}
                </button>
              )}
              <button type="button" class="lmn-button lmn-button--primary" data-autofocus onClick={onClose}>
                {titleStrings.done}
              </button>
            </div>
          </>
        ) : (
          <>
            <p class="lmn-dialog__text">
              {isTv ? titleStrings.chooseSeasons : titleStrings.requestMovieConfirm}
            </p>
            {isTv && (
              <div class="lmn-seasons" role="group" aria-label={strings.season}>
                {requestable.length > 1 && (
                  <label class="lmn-seasons__row lmn-seasons__row--all">
                    <input
                      type="checkbox"
                      onKeyDown={toggleOnEnter}
                      checked={allSelected}
                      onChange={() => setSelected(allSelected ? new Set() : new Set(requestable))}
                    />
                    <span class="lmn-seasons__name">{titleStrings.allSeasons}</span>
                  </label>
                )}
                {title.Seasons.map((season) => {
                  const locked = season.State !== 'None';
                  return (
                    <label key={season.Number} class={`lmn-seasons__row${locked ? ' is-locked' : ''}`}>
                      <input
                        type="checkbox"
                        onKeyDown={toggleOnEnter}
                        checked={locked || selected.has(season.Number)}
                        disabled={locked}
                        onChange={() => toggle(season.Number)}
                      />
                      <span class="lmn-seasons__name">{season.Name}</span>
                      <span class="lmn-seasons__meta">
                        {locked
                          ? (stateLabel(season.State) ?? titleStrings.available)
                          : titleStrings.seasonEpisodes(season.EpisodeCount)}
                      </span>
                    </label>
                  );
                })}
              </div>
            )}
            <div class="lmn-dialog__actions">
              <button
                type="button"
                class="lmn-button lmn-button--secondary"
                disabled={phase.kind === 'sending'}
                onClick={onClose}
              >
                {strings.cancel}
              </button>
              <button
                type="button"
                class="lmn-button lmn-button--primary"
                data-autofocus
                disabled={phase.kind === 'sending' || (isTv && selected.size === 0)}
                onClick={send}
              >
                {phase.kind === 'sending' ? titleStrings.sending : titleStrings.sendRequest}
              </button>
            </div>
          </>
        )}
      </div>
    </div>
  );
}
