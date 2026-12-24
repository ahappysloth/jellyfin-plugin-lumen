/**
 * Watches jellyfin-web's player for playback that fails, and for what jellyfin-web does about it, and tells the server
 * (send.ts), where admins read it. The retry with a server conversion is jellyfin-web's own
 * (docs/playback-diagnostics.md).
 *
 * jellyfin-web's own error events aren't enough. It listens to its <video> only once play() has settled, so a decoder
 * that fails before the first frame goes unnoticed there: nothing is retried and playback sits at 0:00. The <video>'s
 * error event, seen from the document, and its `error` property don't depend on that. Lumen passes such an error on to
 * jellyfin-web, once, and its retry does the rest (handOver): that's all it does to playback.
 */
import { watchRetries } from '../../compat/streamRetries';
import { webPluginDeps } from '../../compat/webPlugin';
import { getPlaybackManager, type Player, type PlayerState } from '../../compat/playbackManager';
import { parseRoute } from '../../takeover/routes';
import type { ViewContext } from '../../views/context';
import { findOwnSession } from '../play';
import { clearStarting, starts } from '../starting';
import {
  errorName,
  type Outcome,
  playerError,
  playerErrorKind,
  sentFacts,
  streamFacts,
  type Problem,
  type ProblemKind,
  type Report,
  type StreamFacts,
} from './report';
import { sendReport } from './send';

const TICK_MS = 1000;
/** jellyfin-web asks for another stream at once (100 ms after a refused play()); the server may take a moment. */
export const RETRY_WAIT_MS = 6000;
/** jellyfin-web answers an error it hears at once: by now it hasn't heard this one. */
const HAND_OVER_MS = 1000;
/** Once asked, the server may take a while to start converting. */
export const HANDED_WAIT_MS = 15_000;
/** Long enough for a server that converts slowly: it isn't an error, only worth saying. */
export const STALL_MS = 45_000;
/** Ticks without a video before playback is over. Longer after a failure: a slow server leaves a gap before its retry. */
const GONE_TICKS = 3;
const GONE_TICKS_FAILED = 10;
/** Ticks with nothing playing before the watch rests until the next stream loads. */
const IDLE_TICKS = 60;
const MAX_PROBLEMS = 5;
/** The stream of a failure whose player was never named: no other stream's. */
const REPLACED = 'replaced';
/** Enough progress to be playback. */
const MOVED_S = 0.25;

type Events = {
  on(target: unknown, name: string, fn: (event: unknown, arg?: unknown) => void): void;
  trigger?(target: unknown, name: string, args?: unknown[]): void;
};

export type Notify = (report: Report) => void;

/** What's playing. `stream` tells one stream from the next: compared, never shown or sent. */
interface Playing {
  player: Player;
  state: PlayerState;
  stream: string;
}

let ctx: ViewContext | null = null;
let notify: Notify | null = null;
let timer: ReturnType<typeof setInterval> | undefined;
let idle = 0;

let report: Report | null = null;
/** The title the report is about: sent to the server as an id, never shown. */
let reportItem: string | undefined;
/** The report's own id: the server replaces what it was sent before under it. */
let reportId = '';
/** Playback goes on, or is over: nothing more to find out. */
let settled = true;
/** Whether the user has been told about it. */
let told = false;
/** When the last problem happened, ticks since, and its stream (undefined: jellyfin-web hadn't named a player). */
let failedAt = 0;
let waited = 0;
let failedStream: string | undefined;
/** The <video> it was on: with no stream yet, that's what tells it's still the same playback. */
let failedVideo = 0;
/** The Play click it came from. */
let failedStart = 0;
/** The page it was on, when the player's hadn't opened yet. */
let failedPage: string | null = null;
/** Its error then: gone once something else loads there. */
let failedError: MediaError | null = null;
/** jellyfin-web's player reported the last failure itself: what to do about it is under way there. */
let heard = false;
/** The stream jellyfin-web last asked for another in place of. It may ask before the failure is seen here. */
let replacing: string | undefined;
/** This title's error has been handed to jellyfin-web: never twice for one Play. */
let handed = false;
/** The error event being heard is Lumen's own. */
let handing = false;
/** The last failure's title is a guess: the server isn't told until it's known. */
let guessed = false;

/** The stream playing now, and how far it has got. */
let last: Playing | null = null;
let stream: string | undefined;
let anchor = 0;
let seeked = false;
let still = 0;
let everMoved = false;

let seenError: MediaError | null = null;
/** An error from before jellyfin-web named its player, which it does once play() has answered (if it ever does). */
let early: {
  kind: ProblemKind;
  code: string;
  video: HTMLVideoElement;
  error: MediaError;
  /** The title, when the address says. */
  item: string | undefined;
  ticks: number;
  play: number;
} | null = null;

/** What `listen` already listens to. */
let listening = new WeakSet<object>();
/** jellyfin-web makes a new <video> for each playback, but keeps it from one queued title to the next. A direct play has no session id to tell it from the last one. */
let videos = new WeakMap<HTMLVideoElement, number>();
let videoCount = 0;

const theVideo = (): HTMLVideoElement | null => document.querySelector('video.htmlvideoplayer');

function videoNumber(video: HTMLVideoElement | null): number {
  if (!video) return 0;
  const known = videos.get(video) ?? ++videoCount;
  videos.set(video, known);
  return known;
}

const onPlayerPage = (): boolean => parseRoute(location.hash).kind === 'player';

/** Casting: that device's playback, which this browser can't see. */
const remote = (): boolean => getPlaybackManager()?.getCurrentPlayer()?.isLocalPlayer === false;

function read(): Playing | null {
  try {
    const pm = getPlaybackManager();
    const player = pm?.getCurrentPlayer();
    if (!pm || !player || remote()) return null;
    const state = pm.getPlayerState(player);
    const { PlaySessionId, PlayMethod } = state.PlayState ?? {};
    const key = [state.NowPlayingItem?.Id, PlaySessionId, PlayMethod, videoNumber(theVideo())];
    return { player, state, stream: key.join('|') };
  } catch {
    return null;
  }
}

/** The item in a direct stream's address, for a player jellyfin-web hasn't named. Only ever sent as an id. */
const itemInAddress = (video: HTMLVideoElement | null): string | undefined =>
  /\/videos\/([0-9a-f-]{32,36})\//i
    .exec(video?.getAttribute('src') ?? '')?.[1]
    ?.replace(/-/g, '')
    .toLowerCase();

/** The report on `item`, the title that's playing. */
export const currentReport = (item: string | undefined): Report | null =>
  reportItem === item ? report : null;

/** Whether `r` is still about what's playing: not once playback has ended or another title has started. */
export const isLive = (r: Report): boolean => report === r;

/**
 * The playback `r` left dead on the page, or null when it has moved on since: a player outlives one title. Its `player`
 * is null when jellyfin-web never named one.
 */
export function deadPlayback(r: Report): { player: Player | null } | null {
  const now = read();
  const video = theVideo();
  const dead =
    report === r &&
    !settled &&
    r.outcome === 'notRetried' &&
    !!video?.error &&
    videoNumber(video) === failedVideo &&
    // Named since: still the same <video>.
    (failedStream === undefined || now?.stream === failedStream);
  return dead ? { player: now?.player ?? null } : null;
}

/** Whether Play has been clicked again since the title failed. */
export const startedSince = (): boolean => starts !== failedStart;

/** Forgets the report: the next failure is a new one. Not `early`: that may be the next playback's. */
export function forget(): void {
  report = null;
  reportItem = failedStream = undefined;
  settled = true;
  told = handed = false;
}

/** Not util/uuid.ts: shared with the trailer preview's file, it would become a download of its own. */
const newId = (): string =>
  Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');

function send(): void {
  if (ctx && report && reportItem && !guessed) sendReport(ctx.client, reportId, reportItem, report);
}

/** What became of the problem. Sent as it changes: the page can be closed before the end is known. */
function setOutcome(outcome: Outcome): void {
  if (!report || report.outcome === outcome) return;
  report.outcome = outcome;
  send();
}

/**
 * Adds what the server says it sends for a converted stream, and sends the report again with it: the report itself
 * doesn't wait, as playback may be closed first. Looked up later, so never for a stream since replaced.
 */
async function addSent(facts: StreamFacts, of: string): Promise<void> {
  if (facts.method !== 'Transcode' || !ctx) return;
  const about = report;
  const session = await findOwnSession(ctx.api, ctx.client).catch(() => undefined);
  if (!session?.TranscodingInfo || report !== about || read()?.stream !== of) return;
  facts.sent = sentFacts(session.TranscodingInfo);
  send();
}

function add(
  kind: ProblemKind,
  code: string | undefined,
  video: HTMLVideoElement | null,
  now: Pick<Playing, 'state' | 'stream'> | null = read(),
  play = starts,
): void {
  const state = now?.state ?? {};
  // A converted stream that has no name yet is most likely the retry of the title that just failed.
  const known = state.NowPlayingItem?.Id ?? itemInAddress(video);
  const item = known ?? (settled ? undefined : reportItem);
  const before = report?.problems[report.problems.length - 1];
  const again = !settled && failedStream === now?.stream && (!!now || failedVideo === videoNumber(video));
  if (before && again && before.kind === kind && before.code === code) {
    before.count++;
    return;
  }
  // The next title in the queue has no Play click of its own.
  if (play !== failedStart || (item && reportItem && item !== reportItem)) handed = false;
  if (!report || play !== failedStart || reportItem !== item || report.outcome === 'gaveUp') {
    report = { at: new Date(), problems: [], outcome: 'checking' };
    reportItem = item;
    reportId = newId();
    failedStart = play;
  }
  const facts = streamFacts(state);
  // The converted stream's own time starts at 0 wherever it begins: jellyfin-web's position adds where that was.
  const ticks = state.PlayState?.PositionTicks ?? 0;
  const problem: Problem = {
    kind,
    code,
    position: Math.max(0, Math.round(ticks / 10_000_000 || video?.currentTime || 0)),
    atStart: !(everMoved && stream === now?.stream) && (video?.readyState ?? 0) < 2,
    count: 1,
    stream: facts,
  };
  report.problems = [...report.problems, problem].slice(-MAX_PROBLEMS);
  report.outcome = 'checking';
  report.now = undefined;
  settled = told = heard = false;
  failedAt = Date.now();
  waited = 0;
  failedStream = now?.stream;
  failedVideo = videoNumber(video);
  failedError = video?.error ?? null;
  failedPage = onPlayerPage() ? null : location.hash;
  guessed = !known;
  send();
  if (now) void addSent(facts, now.stream);
  start();
}

function tell(): void {
  if (report && !told) {
    told = true;
    notify?.(report);
  }
}

/** A MediaError the browser reported: 1 is an ordinary stop, and an element with no address is one being cleared. */
function mediaError(video: HTMLVideoElement): void {
  const error = video.error;
  if (!error || error === seenError || error.code < 2 || !video.getAttribute('src') || remote()) return;
  seenError = error;
  const kind = error.code === 2 ? 'network' : error.code === 3 ? 'decoder' : 'unsupported';
  const code = errorName(error.message) ?? `MediaError ${error.code}`;
  const now = read();
  // Before jellyfin-web's own listener on the <video>, which tells its player's.
  if (now) listen(now.player);
  // An earlier one that's still waiting goes first.
  settleEarly(video, now);
  if (now) add(kind, code, video, now);
  else {
    early = { kind, code, video, error, item: itemInAddress(video), ticks: 0, play: starts };
    start();
  }
}

/** Reports an early error once the player has a name, or without one when jellyfin-web never gets that far. */
function settleEarly(video: HTMLVideoElement, now: Playing | null): void {
  if (!early) return;
  const { kind, code, ticks, play, item } = early;
  if (early.video !== video || early.error !== video.error) {
    // Something else has loaded since. For the same title that's the retry: the error was the stream's before it.
    early = null;
    if (!item) return;
    add(kind, code, null, { state: { NowPlayingItem: { Id: item } }, stream: REPLACED }, play);
    if (play !== starts || (now && item !== now.state.NowPlayingItem?.Id)) forget();
  } else if (now || ++early.ticks * TICK_MS >= RETRY_WAIT_MS) {
    early = null;
    add(kind, code, video, now, play);
    // jellyfin-web can only have begun on it once it named its player.
    if (!now) waited = ticks * TICK_MS;
  }
}

const onVideo =
  (fn: (video: HTMLVideoElement) => void) =>
  (e: Event): void => {
    if (e.target instanceof HTMLVideoElement && e.target === theVideo()) fn(e.target);
  };
const onError = onVideo(mediaError);
const onLoad = onVideo(start);
const onSeek = onVideo(() => {
  seeked = true;
});

const isMusic = (now: Playing | null): boolean => now?.state.NowPlayingItem?.MediaType === 'Audio';

/** jellyfin-web's own events: errors from its HLS player, which the <video> never reports, and giving up. */
function listen(player: Player | null): void {
  const events = webPluginDeps(window)?.events as Events | undefined;
  if (typeof events?.on !== 'function') return;
  const once = (target: object | null, name: string, fn: (type: string | undefined) => void): void => {
    if (!target || listening.has(target)) return;
    listening.add(target);
    events.on(target, name, (_e, arg) => {
      if (ctx) fn(playerError(typeof arg === 'object' ? (arg as { type?: unknown } | null)?.type : arg));
    });
  };
  const reported = (type: string | undefined, now: Playing | null): void => {
    // The same failure as the browser's own report of it, a moment ago.
    if (!settled && Date.now() - failedAt < 1000 && (!now || now.stream === failedStream)) return;
    add(playerErrorKind(type), type, theVideo(), now);
  };
  once(player, 'error', (type) => {
    const now = read();
    // Late, from a player that's no longer the one playing.
    if (handing || now?.player !== player || isMusic(now)) return;
    reported(type, now);
    heard = true;
  });
  once(getPlaybackManager(), 'playbackerror', (type) => {
    // jellyfin-web may have let go of the player by now.
    const now = read() ?? last;
    if (remote() || (!now && settled) || isMusic(now)) return;
    reported(type, now);
    setOutcome('gaveUp');
    settled = true;
    tell();
  });
}

/** The player got its name after the problem was reported: now it's known what was playing. */
function nameStream(now: Playing): void {
  failedStream = now.stream;
  reportItem ??= now.state.NowPlayingItem?.Id;
  const facts = (report!.problems[report!.problems.length - 1]!.stream = streamFacts(now.state));
  send();
  void addSent(facts, now.stream);
}

/**
 * jellyfin-web asks the server for another stream after a failure, its own doing or Lumen's. The answer is only good
 * while that failure is still what's playing: not once it was stopped, another stream came or Play was clicked.
 */
function onRetry(): () => boolean {
  const play = starts;
  const of = (replacing = read()?.stream);
  return () => !ctx || of === undefined || (starts === play && read()?.stream === of);
}

/**
 * The user has left the page while a title that failed to start was still being retried: they don't want it any more.
 * In a group, Stop would be everyone's.
 */
function leaveFailed(now: Playing | null): boolean {
  const pm = getPlaybackManager();
  const kind = report?.problems[report.problems.length - 1]?.kind;
  if (!report || settled || report.outcome === 'notRetried' || kind !== 'decoder' || failedPage === null)
    return false;
  if (location.hash === failedPage || onPlayerPage() || !now || pm?.syncPlayEnabled) return false;
  clearStarting();
  forget();
  pm?.stop?.(now.player);
  return true;
}

/**
 * Tells jellyfin-web about a decoder error it missed, as its player would have: it then asks the server for a converted
 * stream, from the same position and with the same tracks. Only for a video sent as it is: converting one that was
 * converted already would give the same again. Not in a group: a new stream would hold up the others.
 */
async function handOver(now: Playing): Promise<void> {
  const about = report;
  const problem = about?.problems[about.problems.length - 1];
  const events = webPluginDeps(window)?.events as Events | undefined;
  const missed = (): boolean =>
    !!about &&
    report === about &&
    about.outcome === 'checking' &&
    about.problems[about.problems.length - 1] === problem &&
    !heard &&
    replacing !== failedStream &&
    !startedSince() &&
    theVideo()?.error?.code === 3 &&
    read()?.stream === failedStream &&
    !getPlaybackManager()?.syncPlayEnabled;
  if (handed || problem?.kind !== 'decoder' || !problem.stream.canConvert || !events?.trigger || !missed())
    return;
  handed = true;
  // Converted, it may still be only the sound: the video is what the browser got from the file.
  if (now.state.PlayState?.PlayMethod === 'Transcode') {
    const session = ctx && (await findOwnSession(ctx.api, ctx.client).catch(() => null));
    if (!missed()) return;
    // Another tab shares the session: it may be about that one's title.
    const playing = session?.NowPlayingItem?.Id;
    const info = playing && playing !== now.state.NowPlayingItem?.Id ? undefined : session?.TranscodingInfo;
    if (!info) handed = false; // Not known yet: asked again on the next tick.
    if (!info?.IsVideoDirect) return;
  }
  handing = true;
  try {
    events.trigger(now.player, 'error', [{ type: 'MEDIA_DECODE_ERROR' }]);
    waited = 0;
    setOutcome('retrying');
  } finally {
    handing = false;
  }
}

function tick(): void {
  const now = read();
  const video = theVideo();
  if (now) {
    listen(now.player);
    last = now;
  }
  // Play was clicked again: whatever comes of that, it isn't the failed playback recovering.
  if (report && startedSince()) forget();
  if (!video || remote() || (!now && !video.getAttribute('src'))) {
    // Over: playing the same title again starts afresh.
    if (++idle >= (settled ? GONE_TICKS : GONE_TICKS_FAILED)) {
      forget();
      early = last = null;
      stream = undefined;
    }
    if (idle > IDLE_TICKS) stop();
    return;
  }
  idle = 0;
  if (leaveFailed(now)) return;
  // Another title: what became of the last one's problem won't be known.
  const item = now?.state.NowPlayingItem?.Id ?? itemInAddress(video);
  if (item && reportItem && item !== reportItem) {
    // Taken for the last title's retry while it had no name: the error is this title's.
    if (failedStream === undefined && failedVideo === videoNumber(video)) seenError = null;
    forget();
  }
  if (item) guessed = false;
  mediaError(video);
  settleEarly(video, now);
  const current = now?.stream ?? `|${videoNumber(video)}`;
  if (current !== stream) {
    // The player got its name: still the stream it was.
    if (stream !== `|${videoNumber(video)}`) {
      still = 0;
      everMoved = false;
    }
    stream = current;
    anchor = video.currentTime;
  }
  // Progress since the anchor, however slow. Not a seek: it moves the clock before there's anything to show.
  if (seeked || video.seeking || video.currentTime < anchor) {
    anchor = video.currentTime;
    seeked = false;
  }
  const moved = !video.error && !video.paused && video.currentTime - anchor > MOVED_S;
  if (moved) {
    anchor = video.currentTime;
    everMoved = true;
  }
  // Ticks, not the clock: a computer that slept hasn't stalled.
  still = moved || video.paused || video.ended || document.hidden ? 0 : still + TICK_MS;

  // A new <video> without a name may be a retry or another title: wait until jellyfin-web says which.
  if (report && !settled && (now || failedVideo === videoNumber(video))) {
    waited += TICK_MS;
    if (failedStream === undefined && now && failedVideo === videoNumber(video)) {
      if (video.error === failedError) nameStream(now);
      else {
        // The retry, in the same <video>.
        failedStream = REPLACED;
        reportItem ??= item;
      }
    }
    const other = !!now && now.stream !== failedStream;
    if (moved) {
      settled = true;
      if (!other) return setOutcome('resumed');
      report.now = streamFacts(now.state);
      setOutcome('recovered');
      void addSent(report.now, now.stream);
      return;
    }
    const stalled = report.problems[report.problems.length - 1]?.kind === 'stall';
    if (other) setOutcome('retrying');
    // Not the last word: a slow server's retry may still come.
    else if (!stalled && waited >= (report.outcome === 'retrying' ? HANDED_WAIT_MS : RETRY_WAIT_MS)) {
      setOutcome('notRetried');
      tell();
    } else if (now && Date.now() - failedAt >= HAND_OVER_MS) void handOver(now);
  }
  if (!video.error && still >= STALL_MS && (settled || failedStream !== now?.stream)) {
    add('stall', undefined, video, now);
    still = 0;
    tell();
  }
}

function start(): void {
  idle = 0;
  timer ??= setInterval(tick, TICK_MS);
}

function stop(): void {
  clearInterval(timer);
  timer = undefined;
}

/** Starts watching. Again is harmless: the newest page's context is kept, for asking the server about a conversion. */
export function watchPlayer(next: ViewContext, onProblem: Notify): void {
  if (!ctx) {
    document.addEventListener('error', onError, true);
    document.addEventListener('loadstart', onLoad, true);
    document.addEventListener('seeking', onSeek, true);
  }
  ctx = next;
  notify = onProblem;
  listen(null);
  watchRetries(next.client.serverId?.() ?? undefined, onRetry);
  start();
}

/** The session ended: nothing more is watched, or sent as whoever signs in next, until Lumen starts again. */
export function endWatch(): void {
  stop();
  document.removeEventListener('error', onError, true);
  document.removeEventListener('loadstart', onLoad, true);
  document.removeEventListener('seeking', onSeek, true);
  forget();
  ctx = notify = early = last = seenError = null;
  stream = replacing = undefined;
  everMoved = seeked = heard = handing = false;
  anchor = still = failedAt = waited = idle = 0;
}

/** For tests: jellyfin-web's players and manager are heard anew too. */
export function resetWatch(): void {
  endWatch();
  listening = new WeakSet();
  videos = new WeakMap();
}
