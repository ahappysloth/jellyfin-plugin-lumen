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
import { watchErrorWindow } from '../../compat/errorWindow';
import { watchRetries } from '../../compat/streamRetries';
import { webPluginDeps } from '../../compat/webPlugin';
import { getPlaybackManager, type Player, type PlayerState } from '../../compat/playbackManager';
import { onNavigate } from '../../takeover/navigation';
import { parseRoute } from '../../takeover/routes';
import type { ViewContext } from '../../views/context';
import { findOwnSession } from '../play';
import { clearStarting, startingInfo, starts } from '../starting';
import {
  errorName,
  type Outcome,
  playerError,
  playerErrorKind,
  shortSession,
  shownError,
  sentFacts,
  streamFacts,
  type Problem,
  type ProblemKind,
  type Report,
  type StreamFacts,
} from './report';
import { sendReport } from './send';
import { clearTrail, note, trail } from './trail';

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
/** jellyfin-web shows its window in the same breath as it gives up: later, it's about something else. */
const WINDOW_MS = 1000;
/** A failed playback is reported once more after this: what the person did next, and what the server was told. */
export const AFTERMATH_MS = 5000;
/** The stream of a failure whose player was never named: no other stream's. */
const REPLACED = 'replaced';
/** And of a start that never got one. */
const REFUSED = 'refused';
/**
 * Ticks jellyfin-web gets to load a stream it has accepted. It waits for the server to end the last one first, and may
 * have to fetch its HLS player.
 */
const LOAD_TICKS = 60;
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
let unhook: (() => void) | undefined;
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
/** The Play and stream jellyfin-web last asked for another in place of. It may ask before the failure is seen here. */
let replacing: string | undefined;
/** This title's error has been handed to jellyfin-web: never twice for one Play. */
let handed = false;
/** The report the server is being asked about, before handing over. */
let asking: Report | null = null;
/** The user has left a failed title that can't be stopped yet, and the ticks since. */
let leaving = false;
let leftFor = 0;
/** The error event being heard is Lumen's own. */
let handing = false;
/** The last failure's title is a guess: the server isn't told until it's known. */
let guessed = false;
/** When jellyfin-web last gave up. */
let gaveUpAt = 0;
/** What `send` still has to send, once everything that happens at once has. */
let unsent: { id: string; item: string | undefined; report: Report } | null = null;
/** The reports still to be sent once more, by id: another title can fail before one has been. */
const aftermath = new Map<string, ReturnType<typeof setTimeout>>();

/** The title jellyfin-web has asked for a stream of, until that starts. A start that's refused has no player to say. */
let asked: string | undefined;
/** Playbacks jellyfin-web has ended so far, and as of the last failure: what comes after another isn't about that one. */
let stops = 0;
let failedStops = 0;
/** When jellyfin-web last gave up on music, which isn't watched. */
let musicAt = 0;
/** The Play click last noted in the trail. */
let noted = 0;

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
  page: string;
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

const isPlayerPage = (hash: string): boolean => parseRoute(hash).kind === 'player';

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
  leaving = false;
}

/** Not util/uuid.ts: shared with the trailer preview's file, it would become a download of its own. */
const newId = (): string =>
  Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');

const unnamed = (): boolean => (!reportItem || guessed) && !report?.shown;

/**
 * Sends the report, once for all that changes at the same moment: jellyfin-web fails, gives up and shows its window in
 * one go. A title that isn't known stays unsent, unless jellyfin-web told the person: then that's worth knowing alone.
 */
function send(): void {
  if (!ctx || !report || unnamed()) return;
  const item = guessed ? undefined : reportItem;
  if (unsent?.report === report) return void (unsent.item = item);
  const { client } = ctx;
  const mine = (unsent = { id: reportId, item, report });
  void Promise.resolve().then(() => {
    if (unsent === mine) unsent = null;
    // Signed out in the same moment.
    if (!ctx) return;
    mine.report.steps = trail(mine.report.steps);
    sendReport(client, mine.id, mine.item, mine.report);
  });
}

/** Sends a failed playback's report once more, a little later. It may have been forgotten by then. */
function sendAftermath(): void {
  if (!ctx || !report || unnamed()) return;
  const { client } = ctx;
  const [id, item, of] = [reportId, guessed ? undefined : reportItem, report];
  clearTimeout(aftermath.get(id));
  aftermath.set(
    id,
    setTimeout(() => {
      aftermath.delete(id);
      of.steps = trail(of.steps);
      sendReport(client, id, item, of);
    }, AFTERMATH_MS),
  );
}

/** What became of the problem. Sent as it changes: the page can be closed before the end is known. */
function setOutcome(outcome: Outcome): void {
  if (!report || report.outcome === outcome) return;
  report.outcome = outcome;
  send();
  if (outcome === 'gaveUp' || outcome === 'notRetried') sendAftermath();
}

/**
 * Adds what the server says it sends for a converted stream, and sends the report again with it: the report itself
 * doesn't wait, as playback may be closed first. Looked up later, so never for a stream since replaced.
 */
async function addSent(facts: StreamFacts, of: string): Promise<void> {
  if (facts.method !== 'Transcode' || !ctx) return;
  const about = report;
  const session = await findOwnSession(ctx.api, ctx.client).catch(() => undefined);
  const item = session?.NowPlayingItem?.Id;
  if (!session?.TranscodingInfo || report !== about || read()?.stream !== of) return;
  // Another tab's title.
  if (item && item !== reportItem) return;
  facts.sent = sentFacts(session.TranscodingInfo);
  send();
}

function add(
  kind: ProblemKind,
  code: string | undefined,
  video: HTMLVideoElement | null,
  now: Pick<Playing, 'state' | 'stream'> | null = read(),
  play = starts,
  page = location.hash,
): void {
  const state = now?.state ?? {};
  // A converted stream that has no name yet is most likely the retry of the title that just failed.
  const known = state.NowPlayingItem?.Id ?? itemInAddress(video);
  const item = known ?? (settled ? undefined : reportItem);
  const before = report?.problems[report.problems.length - 1];
  const again =
    !settled &&
    play === failedStart &&
    failedStream === now?.stream &&
    (!!now || failedVideo === videoNumber(video));
  if (before && again && before.kind === kind && before.code === code) {
    before.count++;
    return;
  }
  // The next title in the queue has no Play click of its own.
  if (play !== failedStart || (item && reportItem && item !== reportItem)) handed = false;
  if (!report || play !== failedStart || reportItem !== item || report.outcome === 'gaveUp') {
    report = { at: new Date(), problems: [], outcome: 'checking' };
    leaving = false;
    reportItem = item;
    reportId = newId();
    failedStart = play;
  }
  // The last failure's window: this one gets its own, or none.
  report.shown = undefined;
  note('problem');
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
    session: shortSession(state.PlayState?.PlaySessionId),
  };
  report.problems = [...report.problems, problem].slice(-MAX_PROBLEMS);
  report.outcome = 'checking';
  report.now = undefined;
  settled = told = heard = false;
  failedAt = Date.now();
  waited = 0;
  failedStream = now?.stream;
  failedStops = stops;
  failedVideo = videoNumber(video);
  failedError = video?.error ?? null;
  failedPage = isPlayerPage(page) ? null : page;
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
    const item = itemInAddress(video);
    early = { kind, code, video, error, item, ticks: 0, play: starts, page: location.hash };
    start();
  }
}

/** Reports an early error once the player has a name, or without one when jellyfin-web never gets that far. */
function settleEarly(video: HTMLVideoElement, now: Playing | null): void {
  if (!early) return;
  const { kind, code, ticks, play, item, page } = early;
  if (early.video !== video || early.error !== video.error) {
    // Something else has loaded since. For the same title that's the retry: the error was the stream's before it.
    early = null;
    if (!item) return;
    add(kind, code, null, { state: { NowPlayingItem: { Id: item } }, stream: REPLACED }, play, page);
    if (play !== starts || (now && item !== now.state.NowPlayingItem?.Id)) forget();
  } else if (now || ++early.ticks * TICK_MS >= RETRY_WAIT_MS) {
    early = null;
    add(kind, code, video, now, play, page);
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
const onLoad = onVideo(() => {
  start();
  if (leaving) leaveFailed(read());
});
const onSeek = onVideo(() => {
  seeked = true;
});

const isMusic = (now: Playing | null): boolean => now?.state.NowPlayingItem?.MediaType === 'Audio';

/** jellyfin-web's own events: errors from its HLS player, which the <video> never reports, and giving up. */
function listen(player: Player | null): void {
  const events = webPluginDeps(window)?.events as Events | undefined;
  if (typeof events?.on !== 'function') return;
  const once = (target: object | null, on: Record<string, (type: string | undefined) => void>): void => {
    if (!target || listening.has(target)) return;
    listening.add(target);
    Object.keys(on).forEach((name) =>
      events.on(target, name, (_e, arg) => {
        if (ctx)
          on[name]!(playerError(typeof arg === 'object' ? (arg as { type?: unknown } | null)?.type : arg));
      }),
    );
  };
  const reported = (type: string | undefined, now: Playing | null): void => {
    // The same failure as the browser's own report of it, a moment ago.
    if (!settled && Date.now() - failedAt < 1000 && (!now || now.stream === failedStream)) return;
    add(playerErrorKind(type), type, theVideo(), now);
  };
  once(player, {
    error: (type) => {
      const now = read();
      // Late, from a player that's no longer the one playing.
      if (handing || now?.player !== player || isMusic(now)) return;
      reported(type, now);
      heard = true;
    },
  });
  once(getPlaybackManager(), {
    playbackerror: (type) => {
      // jellyfin-web may have let go of the player by now.
      const now = read() ?? last;
      if (isMusic(now)) musicAt = Date.now();
      if (remote() || (!now && settled) || isMusic(now)) return;
      reported(type, now);
      gaveUpAt = Date.now();
      setOutcome('gaveUp');
      settled = true;
      tell();
    },
    playbackstart: () => {
      asked = undefined;
      note('started');
    },
    playbackstop: () => {
      stops++;
      asked = undefined;
      note('stopped');
    },
    playbackcancelled: () => note('canceled'),
  });
}

/**
 * jellyfin-web is showing its error window. Often it's the end of a failure reported just now. Otherwise nothing else
 * says that something failed: the server refused a start, or another stream for what's playing.
 */
function onErrorWindow(key: string): void {
  // For music, its player and what it played are gone by now.
  if (!ctx || remote() || Date.now() - musicAt < WINDOW_MS) return;
  const now = read();
  const playing = now?.state.NowPlayingItem?.Id;
  if (isMusic(now) && (!asked || asked === playing)) return;
  const { shown, kind, code, unasked } = shownError(key);
  let outcome: Outcome = 'gaveUp';
  const ofReport =
    !startedSince() &&
    !unasked &&
    (!asked || asked === reportItem) &&
    (settled ? Date.now() - gaveUpAt < WINDOW_MS : stops === failedStops);
  if (report && ofReport) {
    note('error');
    // The first says the most: after a refusal comes another window, with "an error processing the request".
    report.shown ??= shown;
    if (settled || now) return send();
    // The retry came to nothing, and jellyfin-web has put its player away: there's no more to see.
  } else {
    // Only what was asked for: while the next episode is being looked up, the last one can still be there.
    const item = unasked ? undefined : asked;
    if (!item) {
      // Next came to nothing while a failure is still being seen to: that one's report goes on, beside this one.
      if (report && !settled && stops === failedStops) {
        note('error');
        const problem = { kind, code, position: 0, atStart: true, count: 1, stream: streamFacts({}) };
        const alone: Report = {
          at: new Date(),
          problems: [problem],
          outcome: 'gaveUp',
          shown,
          steps: trail(),
        };
        return void sendReport(ctx.client, newId(), undefined, alone);
      }
      // Nor is it the last title's.
      forget();
    }
    // The server refused another quality or track. The stream that plays isn't touched, and goes on.
    const goesOn = !!now && !!item && item === playing;
    const state = item ? { NowPlayingItem: { Id: item } } : {};
    add(kind, code, goesOn ? theVideo() : null, goesOn ? now : { state, stream: REFUSED });
    note('error');
    report!.shown = shown;
    asked = undefined;
    // At once: the stream may be paused, and if it stops by itself later, that's another problem.
    if (goesOn) outcome = 'resumed';
  }
  // Nothing for Lumen to add: the person has just been told.
  told = settled = true;
  gaveUpAt = Date.now();
  setOutcome(outcome);
}

/** Notes a Play click, once. */
function notePlay(): void {
  if (noted !== starts) note('play');
  noted = starts;
}

/** The player got its name after the problem was reported: now it's known what was playing. */
function nameStream(now: Playing): void {
  failedStream = now.stream;
  reportItem ??= now.state.NowPlayingItem?.Id;
  const problem = report!.problems[report!.problems.length - 1]!;
  const facts = (problem.stream = streamFacts(now.state));
  problem.session = shortSession(now.state.PlayState?.PlaySessionId);
  send();
  void addSent(facts, now.stream);
}

/**
 * jellyfin-web asks the server for another stream after a failure, its own doing or Lumen's. The answer is only good
 * while that failure is still what's playing: not once it was stopped, another stream came or Play was clicked.
 */
function onRetry(): () => boolean {
  // Signed out: jellyfin-web's requests can't be let go of, so its answers are left alone.
  if (!ctx) return () => true;
  const play = starts;
  const of = read()?.stream;
  replacing = `${play}|${of}`;
  note('retried');
  return () => of === undefined || (starts === play && read()?.stream === of);
}

/**
 * The user has left the page while a title that failed to start was still being retried: they don't want it any more.
 * In a group, Stop would be everyone's.
 */
function leaveFailed(now: Playing | null): boolean {
  const pm = getPlaybackManager();
  // Only ever stops the title that failed, from the Play it failed in.
  if (!now || !report || startedSince() || pm?.syncPlayEnabled || now.state.NowPlayingItem?.Id !== reportItem)
    return false;
  if (!leaving) {
    const decoder = report.problems.some((p) => p.kind === 'decoder');
    if (settled || !decoder || failedPage === null) return false;
    if (location.hash === failedPage || isPlayerPage(location.hash)) return false;
    clearStarting();
    // The dead video covers the page until it's stopped. jellyfin-web does the same once a video plays.
    theVideo()?.parentElement?.classList.remove('videoPlayerContainer-onTop');
    document.body.classList.remove('hide-scroll');
    leaving = true;
    leftFor = 0;
  }
  const { player } = now;
  // The server's answer has been accepted: jellyfin-web would load it even after a Stop, into a <video> that's no longer
  // on the page. So the Stop comes after: once the failed stream, and its error, are off the <video>.
  const error = theVideo()?.error;
  const loading = now.stream === failedStream || (!!error && error === failedError);
  if (player.isChangingStream && loading && leftFor < LOAD_TICKS) return true;
  forget();
  // Otherwise jellyfin-web ignores its player stopping, and goes on reporting a video that's gone.
  if (player.isChangingStream) player.isChangingStream = false;
  pm?.stop?.(player);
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
    replacing !== `${starts}|${failedStream}` &&
    !startedSince() &&
    theVideo()?.error?.code === 3 &&
    read()?.stream === failedStream &&
    !getPlaybackManager()?.syncPlayEnabled;
  if (
    handed ||
    asking === about ||
    problem?.kind !== 'decoder' ||
    !problem.stream.canConvert ||
    !events?.trigger ||
    !missed()
  )
    return;
  // Converted, it may still be only the sound: the video is what the browser got from the file.
  if (now.state.PlayState?.PlayMethod === 'Transcode') {
    asking = about;
    const session = ctx && (await findOwnSession(ctx.api, ctx.client).catch(() => null));
    if (asking === about) asking = null;
    if (!missed()) return;
    // Another tab shares the session: it may be about that one's title.
    const ours = !!session?.NowPlayingItem && session.NowPlayingItem.Id === now.state.NowPlayingItem?.Id;
    const info = ours ? session.TranscodingInfo : undefined;
    // Not known yet: asked again on the next tick. Converted: that won't change.
    handed = info?.IsVideoDirect === false;
    if (!info?.IsVideoDirect) return;
  }
  handed = handing = true;
  waited = 0;
  // Before jellyfin-web hears it: it may give up there and then.
  setOutcome('retrying');
  try {
    events.trigger(now.player, 'error', [{ type: 'MEDIA_DECODE_ERROR' }]);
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
  leftFor++;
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
    // At once: a converted stream that starts before the next tick would open the player again.
    // Not from the player page itself: it goes back when playback stops, but only once it's up.
    let there = isPlayerPage(location.hash);
    unhook = onNavigate((href) => {
      const here = isPlayerPage(new URL(href).hash);
      if (here !== there) note(here ? 'opened' : 'left');
      // Away from a title that hasn't started: jellyfin-web goes on starting it.
      else if (!here && (asked || startingInfo())) note('moved');
      there = here;
      if (!here) leaveFailed(read());
    });
  }
  ctx = next;
  notify = onProblem;
  listen(null);
  watchRetries(next.client.serverId?.() ?? undefined, onRetry, (item) => {
    if (!ctx) return;
    asked = item;
    note('asked');
  });
  watchErrorWindow({ onError: onErrorWindow, onQuestion: () => note('prompt') });
  notePlay();
  start();
}

/** The session ended: nothing more is watched, or sent as whoever signs in next, until Lumen starts again. */
export function endWatch(): void {
  stop();
  document.removeEventListener('error', onError, true);
  document.removeEventListener('loadstart', onLoad, true);
  document.removeEventListener('seeking', onSeek, true);
  unhook?.();
  watchErrorWindow(null);
  aftermath.forEach((timer) => clearTimeout(timer));
  aftermath.clear();
  clearTrail();
  noted = starts;
  forget();
  ctx = notify = early = last = seenError = asking = null;
  stream = replacing = asked = undefined;
  everMoved = seeked = heard = handing = false;
  anchor = still = failedAt = waited = idle = gaveUpAt = musicAt = 0;
}

/** For tests: jellyfin-web's players and manager are heard anew too. */
export function resetWatch(): void {
  endWatch();
  listening = new WeakSet();
  videos = new WeakMap();
}
