/**
 * What went wrong with playback, in facts that are safe to show and to paste into a bug report. Everything here is an
 * enum, a number, or a short code or codec name that matches a strict pattern. Never an error's own message (browsers
 * put addresses and file paths in some), a title, a whole id, a stream address or anything else free-form from the server.
 */
import type { TranscodingInfo } from '../../api/types';
import type { MediaStreamInfo, PlayerState } from '../../compat/playbackManager';
import { diagnosticsStrings as text } from './diagnosticsStrings';
import type { Stamp } from './trail';

/**
 * - decoder: the browser reported that it couldn't decode the video or audio (MediaError 3)
 * - unsupported: it wouldn't open the stream at all (MediaError 4: the format, or the server's answer)
 * - network: the download failed
 * - stall: nothing was reported, playback just isn't moving. A slow server or network looks the same.
 * - player: jellyfin-web's player gave up for another reason (`code`)
 * - server: the server didn't give it a stream to play
 */
export type ProblemKind = 'decoder' | 'unsupported' | 'network' | 'stall' | 'player' | 'server';

/**
 * - checking: it only just happened
 * - retrying: a different stream has been asked for, and isn't playing yet
 * - recovered: a different stream plays
 * - resumed: the same stream plays on
 * - notRetried: nothing else was tried
 * - gaveUp: jellyfin-web ended playback
 */
export type Outcome = 'checking' | 'retrying' | 'recovered' | 'resumed' | 'notRetried' | 'gaveUp';

export interface StreamFacts {
  method?: string;
  container?: string;
  video?: string;
  audio?: string;
  subtitles?: string;
  /** Whether the server may convert this file for this user. */
  canConvert?: boolean;
  /** Whether this browser claims it can play the file's video codec. A claim: the decoder can still fail. */
  claimed?: boolean;
  /** What the server sends when it converts, as its session reports it. */
  sent?: string;
}

export interface Problem {
  kind: ProblemKind;
  code?: string;
  /** Whole seconds. */
  position: number;
  /** Whether it happened before the stream's first frame. */
  atStart: boolean;
  /** Times it happened in a row on this stream. */
  count: number;
  stream: StreamFacts;
  /** The start of the stream's play session id, which Jellyfin and its FFmpeg know a converted stream by. */
  session?: string;
}

export interface Report {
  at: Date;
  problems: Problem[];
  outcome: Outcome;
  /** The stream playing after a retry. */
  now?: StreamFacts;
  /** The key of the error jellyfin-web showed the person, or `unknown`. */
  shown?: string;
  /** What happened around it, as of the last time it was sent. */
  steps?: Stamp[];
}

/** A codec, container or method name as Jellyfin writes them ("hevc", "mov,mp4", "HDR10Plus"), else undefined. */
export function safeName(value: unknown): string | undefined {
  return typeof value === 'string' && /^[\w,.+-]{1,24}$/.test(value) ? value : undefined;
}

/**
 * The names browsers give a media error, at the start of its message or in it. A list rather than a pattern: the rest
 * of the message may hold an address or a path, whose parts can look like a name.
 */
const ERROR_NAMES = new Set(
  (
    'PIPELINE_ERROR_ABORT PIPELINE_ERROR_COULD_NOT_RENDER PIPELINE_ERROR_DECODE PIPELINE_ERROR_DISCONNECTED ' +
    'PIPELINE_ERROR_HARDWARE_CONTEXT_RESET PIPELINE_ERROR_INITIALIZATION_FAILED PIPELINE_ERROR_INVALID_STATE ' +
    'PIPELINE_ERROR_NETWORK PIPELINE_ERROR_READ PIPELINE_ERROR_URL_NOT_FOUND ' +
    'DECODER_ERROR_NOT_SUPPORTED DEMUXER_ERROR_COULD_NOT_OPEN DEMUXER_ERROR_COULD_NOT_PARSE ' +
    'DEMUXER_ERROR_DETECTED_HLS DEMUXER_ERROR_NO_SUPPORTED_STREAMS CHUNK_DEMUXER_ERROR_APPEND_FAILED ' +
    'CHUNK_DEMUXER_ERROR_EOS_STATUS_DECODE_ERROR CHUNK_DEMUXER_ERROR_EOS_STATUS_NETWORK_ERROR ' +
    'AUDIO_RENDERER_ERROR MEDIA_ELEMENT_ERROR NS_ERROR_DOM_MEDIA_ABORT_ERR NS_ERROR_DOM_MEDIA_CDM_ERR ' +
    'NS_ERROR_DOM_MEDIA_DECODE_ERR NS_ERROR_DOM_MEDIA_DEMUXER_ERR NS_ERROR_DOM_MEDIA_FATAL_ERR ' +
    'NS_ERROR_DOM_MEDIA_MEDIASINK_ERR NS_ERROR_DOM_MEDIA_METADATA_ERR NS_ERROR_DOM_MEDIA_NOT_SUPPORTED_ERR ' +
    'NS_ERROR_DOM_MEDIA_OVERFLOW_ERR'
  ).split(' '),
);

/** The browser's name for the error, taken out of a MediaError's message ("PipelineStatus::PIPELINE_ERROR_DECODE: …"). */
export const errorName = (message: string | null | undefined): string | undefined =>
  (message ?? '').split(/[^A-Z_]+/).find((word) => ERROR_NAMES.has(word));

/** jellyfin-web's error types (MediaError in its constants), and what each comes down to. */
const PLAYER_ERRORS = new Map<string, ProblemKind>([
  ['MEDIA_DECODE_ERROR', 'decoder'],
  ['MEDIA_NOT_SUPPORTED', 'unsupported'],
  ['NETWORK_ERROR', 'network'],
  ['SERVER_ERROR', 'network'],
  ['NO_MEDIA_ERROR', 'player'],
  ['PLAYER_ERROR', 'player'],
  ['FATAL_HLS_ERROR', 'player'],
  ['ASS_RENDER_ERROR', 'player'],
]);

/** `type` when it's one of those, else undefined. */
export const playerError = (type: unknown): string | undefined =>
  typeof type === 'string' && PLAYER_ERRORS.has(type) ? type : undefined;

export const playerErrorKind = (type: string | undefined): ProblemKind =>
  PLAYER_ERRORS.get(type ?? '') ?? 'player';

/** The start of a play session's id: enough to find it by, and no use for asking the server for its stream. */
export const shortSession = (id: unknown): string | undefined =>
  typeof id === 'string' && /^[\da-f]{32}$/i.test(id) ? id.slice(0, 8).toLowerCase() : undefined;

/** jellyfin-web's error windows that aren't about one of its player's errors (playbackmanager.js), and what each is. */
const WINDOWS = new Map<string, ProblemKind>([
  ['ErrorDefault', 'server'],
  ['ErrorPlayerNotFound', 'player'],
  ['PlaybackErrorPlaceHolder', 'player'],
  ['PlaybackErrorNoCompatibleStream', 'server'],
  ['PlaybackError.NotAllowed', 'server'],
  ['PlaybackError.RateLimitExceeded', 'server'],
  ['PlaybackError.NO_MEDIA_ERROR', 'server'],
  ['PlaybackError.SERVER_ERROR', 'server'],
]);

const PLAYER_WINDOW = 'PlaybackError.';

/** What a window with the text `key` says: the key itself only when it's one of jellyfin-web's own. */
export function shownError(key: string): {
  shown: string;
  kind: ProblemKind;
  code?: string;
  /** It comes before the server is asked for anything: about no title that was asked for before. */
  unasked: boolean;
} {
  const code = key.startsWith(PLAYER_WINDOW) ? playerError(key.slice(PLAYER_WINDOW.length)) : undefined;
  const kind = WINDOWS.get(key) ?? playerErrorKind(code);
  const known = WINDOWS.has(key) || !!code;
  return { shown: known ? key : 'unknown', kind, code, unasked: WINDOWS.get(key) === 'player' };
}

const list = (...parts: (string | undefined | false)[]): string => parts.filter(Boolean).join(' ');

/** A codec string to ask the browser about, 8-bit and 10-bit. */
const MIME: Record<string, [string, string]> = {
  hevc: ['mp4; codecs="hvc1.1.6.L120.90"', 'mp4; codecs="hvc1.2.4.L120.90"'],
  av1: ['mp4; codecs="av01.0.08M.08"', 'mp4; codecs="av01.0.08M.10"'],
  vp9: ['webm; codecs="vp09.00.40.08"', 'webm; codecs="vp09.02.40.10"'],
  h264: ['mp4; codecs="avc1.640028"', 'mp4; codecs="avc1.6E0028"'],
};

function claimed(video: MediaStreamInfo | undefined): boolean | undefined {
  const types = MIME[video?.Codec?.toLowerCase() ?? ''];
  if (!types) return undefined;
  return !!document.createElement('video').canPlayType(`video/${types[(video!.BitDepth ?? 8) > 8 ? 1 : 0]}`);
}

/** The stream that's playing, with the audio and subtitles the user has on. */
export function streamFacts(state: PlayerState): StreamFacts {
  const { PlayState: play, MediaSource: source } = state;
  const streams = source?.MediaStreams ?? [];
  const video = streams.find((s) => s.Type === 'Video');
  const audio =
    streams.find((s) => s.Type === 'Audio' && s.Index === play?.AudioStreamIndex) ??
    streams.find((s) => s.Type === 'Audio');
  const subtitles = streams.find((s) => s.Type === 'Subtitle' && s.Index === play?.SubtitleStreamIndex);
  return {
    method: safeName(play?.PlayMethod),
    container: safeName(source?.Container),
    video:
      video &&
      list(
        safeName(video.Codec),
        video.BitDepth ? `${Number(video.BitDepth)}-bit` : undefined,
        safeName(video.VideoRangeType),
        video.Width && video.Height ? `${Number(video.Width)}x${Number(video.Height)}` : undefined,
      ),
    audio: audio && list(safeName(audio.Codec), audio.Channels ? `${Number(audio.Channels)} ch` : undefined),
    subtitles: subtitles ? (safeName(subtitles.Codec) ?? text.on) : source && text.off,
    canConvert: source?.SupportsTranscoding,
    claimed: claimed(video),
  };
}

/** What the server's session says it sends: "av1 (converted, nvenc), aac (copied)". */
export function sentFacts(info: TranscodingInfo): string {
  const how = (direct?: boolean, by?: string): string =>
    ` (${direct ? text.copied : [text.converted, safeName(by)].filter((s) => s && s !== 'none').join(', ')})`;
  const video = safeName(info.VideoCodec);
  const audio = safeName(info.AudioCodec);
  return [
    video && video + how(info.IsVideoDirect, info.HardwareAccelerationType),
    audio && audio + how(info.IsAudioDirect),
  ]
    .filter(Boolean)
    .join(', ');
}

/** "Chrome 143, Windows": the family and major version, not the whole user agent. */
export function browserName(ua = navigator.userAgent): string {
  const browser =
    /(Edg|OPR|SamsungBrowser|Firefox|FxiOS|CriOS|Chrome)[A-Za-z]*\/(\d+)/.exec(
      ua.replace(/Chrome(?=.*(?:Edg|OPR|SamsungBrowser)[A-Za-z]*\/)/, ''),
    ) ?? /(Version)\/(\d+).*Safari/.exec(ua);
  const name =
    browser &&
    { Edg: 'Edge', OPR: 'Opera', FxiOS: 'Firefox', CriOS: 'Chrome', Version: 'Safari' }[browser[1]!];
  const system = /Windows|Android|iPhone|iPad|Web0S|Tizen|CrOS|Mac OS|Linux/.exec(
    ua.replace(/Linux(?=.*(?:Android|Web0S|Tizen))/, ''),
  )?.[0];
  return [browser ? `${name ?? browser[1]} ${browser[2]}` : text.unknown, system].filter(Boolean).join(', ');
}

/** The problem in one line. */
export const problemText = (p: Problem): string =>
  list(text.kinds[p.kind], p.code && `(${p.code})`, p.count > 1 && `×${p.count}`);

const yesNo = (value: boolean | undefined): string =>
  value === undefined ? text.unknown : value ? text.yes : text.no;

function streamLines(s: StreamFacts): string[] {
  return [
    `${text.method}: ${s.method ?? text.unknown}`,
    `${text.file}: ${[s.container, s.video, s.audio].filter(Boolean).join(' / ') || text.unknown}`,
    `${text.subtitles}: ${s.subtitles ?? text.unknown}`,
    ...(s.sent ? [`${text.sent}: ${s.sent}`] : []),
  ];
}

/** The whole report as text, for the details dialog and the clipboard. */
export function reportText(report: Report, build: string): string {
  const clock = (s: number): string => `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
  const lines = [
    `${text.reportTitle} (Lumen ${safeName(build) ?? text.unknown}, ${browserName()})`,
    `${text.time}: ${report.at.toLocaleString()}`,
  ];
  report.problems.forEach((p, i) => {
    lines.push(
      '',
      `${i + 1}. ${problemText(p)}`,
      `${text.position}: ${clock(p.position)}${p.atStart ? ` (${text.beforeFirstFrame})` : ''}`,
      ...streamLines(p.stream),
      ...(p.session ? [`${text.session}: ${p.session}`] : []),
      `${text.claimed}: ${yesNo(p.stream.claimed)}`,
      `${text.canConvert}: ${yesNo(p.stream.canConvert)}`,
    );
  });
  lines.push('', `${text.result}: ${text.outcomes[report.outcome]}`);
  if (report.now) lines.push(...streamLines(report.now));
  if (report.shown) lines.push(`${text.shown}: ${report.shown}`);
  if (report.steps?.length) {
    lines.push('', text.trail);
    // From the first failure, as the server gets them.
    for (const { step, at } of report.steps) {
      const s = (at - report.at.getTime()) / 1000;
      lines.push(`${s < 0 ? '-' : '+'}${Math.abs(s).toFixed(1)} s: ${text.steps[step]}`);
    }
  }
  return lines.join('\n');
}
