/** The Playback tab's rows: what devices reported (PlaybackProblem, Diagnostics/PlaybackProblems.cs), in plain words. */

export interface PlaybackFailure {
  Kind: string;
  Code?: string | null;
  /** Seconds. */
  Position: number;
  AtStart: boolean;
  Count: number;
  Method?: string | null;
  Container?: string | null;
  Video?: string | null;
  Audio?: string | null;
  Subtitles?: string | null;
  Sent?: string | null;
  Decoder?: string | null;
  CanConvert?: boolean | null;
  Claimed?: boolean | null;
  /** The start of the stream's play session id. */
  Session?: string | null;
}

/** A step on the device, or a stream the server was told had started or stopped. */
export interface PlaybackMoment {
  At: string;
  What: string;
  Session?: string | null;
  Method?: string | null;
  OtherTitle?: boolean;
}

export interface PlaybackProblem {
  Id: string;
  User: string;
  /** All zeros when the title is gone, or the user couldn't see it. */
  ItemId: string;
  Title: string;
  Device: string;
  At: string;
  Outcome: string;
  Now?: string | null;
  Failures: PlaybackFailure[];
  /** The key of the error jellyfin-web showed, or `unknown`. */
  Shown?: string | null;
  Timeline?: PlaybackMoment[] | null;
}

const KINDS: Record<string, string> = {
  decoder: "The device's decoder failed",
  unsupported: "The device couldn't open the stream",
  network: 'The stream stopped downloading',
  stall: 'Playback stopped moving, with no error',
  player: 'The player reported an error',
  track: 'The device has no decoder for a track',
  format: "The file couldn't be read",
  server: "Jellyfin couldn't prepare a stream",
};

const OUTCOMES: Record<string, string> = {
  checking: 'Not known: nothing more was heard from the device',
  retrying: 'Another stream was requested. Not known whether it played',
  recovered: 'Fixed itself: another stream played',
  resumed: 'Fixed itself: the same stream played on',
  notRetried: 'Did not play: no further stream started',
  gaveUp: 'Did not play: the player gave up',
};

/** jellyfin-web's own words for its error windows, in English (strings/en-us.json): a user may have seen another language. */
const SHOWN: Record<string, string> = {
  ErrorDefault: 'There was an error processing the request',
  ErrorPlayerNotFound: 'No player found for the requested media',
  PlaybackErrorNoCompatibleStream: "This client isn't compatible with the media",
  PlaybackErrorPlaceHolder: 'This is a placeholder for physical media',
  'PlaybackError.ASS_RENDER_ERROR': 'An error was encountered in the ASS/SSA subtitle renderer',
  'PlaybackError.FATAL_HLS_ERROR': 'A fatal error was encountered in the HLS stream',
  'PlaybackError.MEDIA_DECODE_ERROR': 'Playback failed due to an error decoding the media',
  'PlaybackError.MEDIA_NOT_SUPPORTED': 'The media is not supported by this client',
  'PlaybackError.NETWORK_ERROR': 'Playback failed due to a network error',
  'PlaybackError.NO_MEDIA_ERROR': 'Unable to find a valid media source to play',
  'PlaybackError.NotAllowed': 'Playback of this media is not allowed',
  'PlaybackError.PLAYER_ERROR': 'Playback failed due to a fatal player error',
  'PlaybackError.RateLimitExceeded': 'This media cannot be played at this time due to rate limits',
  'PlaybackError.SERVER_ERROR': 'Playback failed due to a server error',
};

/** The error window the person saw, for someone matching it to what they were told. */
export const shownText = (p: PlaybackProblem): string | null =>
  !p.Shown ? null : SHOWN[p.Shown] ? `“${SHOWN[p.Shown]}” (${p.Shown})` : "An error Lumen doesn't know";

const MOMENTS: Record<string, string> = {
  play: 'Play pressed',
  nextCard: 'Play now pressed on the next-episode card',
  nextAuto: "The next-episode card's countdown ran out",
  next: 'Next pressed',
  prompt: 'Asked “Are you still watching?”',
  asked: 'Stream requested',
  retried: 'Converted stream requested',
  started: 'Player started',
  opened: 'Player page opened',
  back: 'Back pressed in the player',
  left: 'Player page left',
  moved: 'Went to another page while it was starting',
  stopped: 'Player stopped',
  canceled: 'Start canceled',
  problem: 'Playback failed',
  error: 'Error window shown',
  serverStarted: 'Jellyfin was told a stream started',
  serverStopped: 'Jellyfin was told a stream stopped',
};

export function momentText(m: PlaybackMoment): string {
  const about = [m.Method, m.Session && `session ${m.Session}`, m.OtherTitle && 'another title'].filter(
    Boolean,
  );
  return `${MOMENTS[m.What] ?? m.What}${about.length ? ` (${about.join(', ')})` : ''}`;
}

export const recovered = (p: PlaybackProblem): boolean =>
  p.Outcome === 'recovered' || p.Outcome === 'resumed';

/** The failure to explain: the last one. */
export const lastFailure = (p: PlaybackProblem): PlaybackFailure => p.Failures[p.Failures.length - 1]!;

export const failureText = (f: PlaybackFailure): string =>
  `${KINDS[f.Kind] ?? f.Kind}${f.Code ? ` (${f.Code})` : ''}${f.Count > 1 ? `, ${f.Count} times` : ''}`;

export const outcomeText = (p: PlaybackProblem): string =>
  `${OUTCOMES[p.Outcome] ?? p.Outcome}${p.Now ? ` (${p.Now})` : ''}`;

export function clock(seconds: number): string {
  const two = (n: number): string => String(n).padStart(2, '0');
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  return h ? `${h}:${two(m)}:${two(seconds % 60)}` : `${m}:${two(seconds % 60)}`;
}

/** "DirectPlay: mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch". */
export function streamText(f: PlaybackFailure): string {
  const file = [f.Container, f.Video, f.Audio].filter(Boolean).join(' / ');
  return [f.Method, file].filter(Boolean).join(': ') || 'Unknown';
}

/** The codec's name, which comes before any number: "hevc 10-bit …", "Dolby Vision". Native TV names only the one that failed. */
const codecOf = (f: PlaybackFailure): string | undefined => (f.Video || f.Audio)?.replace(/ \d.*$/, '');

/** Where to look, for an admin. What the report shows, and no more: a stall has many causes. */
export function advice(f: PlaybackFailure, shown?: string | null): string {
  if (shown === 'PlaybackError.NotAllowed') return `Check what this user may play in Dashboard → Users.`;
  if (shown === 'PlaybackErrorNoCompatibleStream')
    return `The device can't play the file as it is, and Jellyfin may not convert it. Check that this user may play media that needs converting (Dashboard → Users).`;
  const codec = codecOf(f) ?? 'the video';
  switch (f.Kind) {
    case 'decoder':
      if (!f.Video && f.Audio)
        return f.Method === 'Transcode'
          ? `The audio (${codec}) couldn't be decoded, though Jellyfin was already converting this title. Try another audio track, and the title on another device.`
          : `The decoder failed on the audio (${codec}). Another audio track, or converting it, avoids that.`;
      return f.Method === 'Transcode'
        ? `The stream Jellyfin converted couldn't be decoded either. If it was sent as HEVC or AV1, try turning that encoding format off in Dashboard → Playback → Transcoding.`
        : `${f.Claimed ? `The device says it plays ${codec}, but its decoder failed.` : `The decoder failed on ${codec}.`} Update its browser or app and its graphics driver, and try the same title on another device. A lower playback quality on that device makes Jellyfin convert the video.`;
    case 'track':
      return `The device can't decode one of the tracks. Another audio track, or converting it, avoids that.`;
    case 'unsupported':
    case 'format':
      return `Try the title on another device. If it fails there too, the file may be damaged or missing. If not, this device doesn't support the format.`;
    case 'network':
      return `Check Jellyfin's log (Dashboard → Logs) at this time, then the connection between the device and the server.`;
    case 'server':
      return `Check Jellyfin's log and the FFmpeg log (Dashboard → Logs) at this time: the server couldn't prepare the file.`;
    case 'stall':
      return f.Method === 'Transcode'
        ? `The server may convert too slowly. Check the FFmpeg log (Dashboard → Logs) at this time, and hardware acceleration in Dashboard → Playback → Transcoding.`
        : `Could be the connection, a slow disk or the device's decoder. See whether the title also stops on another device.`;
    default:
      return `Check Jellyfin's log (Dashboard → Logs) at this time.`;
  }
}

/** The device without its version, so an update doesn't split a pattern: "Chrome 143, Windows" → "Chrome, Windows". */
const family = (device: string): string => device.replace(/ [\d.]+(?=,|$)/g, '');

export interface Pattern {
  key: string;
  text: string;
  count: number;
  titles: number;
}

/** What keeps happening: the same failure of the same kind of video on the same kind of device, most often first. */
export function patterns(problems: PlaybackProblem[]): Pattern[] {
  const found = new Map<string, { text: string; titles: Set<string>; count: number }>();
  for (const p of problems) {
    const f = lastFailure(p);
    const text = [KINDS[f.Kind] ?? f.Kind, codecOf(f), f.Method, family(p.Device)]
      .filter(Boolean)
      .join(' · ');
    const entry = found.get(text) ?? { text, titles: new Set<string>(), count: 0 };
    entry.count++;
    entry.titles.add(p.Title);
    found.set(text, entry);
  }
  return Array.from(found.values())
    .filter((e) => e.count > 1)
    .sort((a, b) => b.count - a.count)
    .slice(0, 5)
    .map((e) => ({ key: e.text, text: e.text, count: e.count, titles: e.titles.size }));
}

const yesNo = (value: boolean | null | undefined): string =>
  value == null ? 'unknown' : value ? 'yes' : 'no';

/** One failure's facts, as label and value. */
export function facts(f: PlaybackFailure): [string, string][] {
  const rows: [string, string | null | undefined][] = [
    ['Position', `${clock(f.Position)}${f.AtStart ? ' (before the first frame)' : ''}`],
    ['Stream', streamText(f)],
    ['Session', f.Session],
    ['Server sent', f.Sent],
    ['Decoder', f.Decoder],
    ['Subtitles', f.Subtitles],
    ['Device says it can play this video', f.Claimed == null ? null : yesNo(f.Claimed)],
    ['Server can convert it', f.CanConvert == null ? null : yesNo(f.CanConvert)],
  ];
  return rows.filter((r): r is [string, string] => !!r[1]);
}

/** Problems as text for a bug report. Without users and titles, which nobody needs to fix it. */
export const problemsText = (problems: PlaybackProblem[]): string =>
  problems
    .map((p) =>
      [
        `${new Date(p.At).toISOString()} ${p.Device}`,
        ...p.Failures.map((f) =>
          [`- ${failureText(f)}`, ...facts(f).map(([label, value]) => `  ${label}: ${value}`)].join('\n'),
        ),
        `Result: ${outcomeText(p)}`,
        ...(p.Shown ? [`Jellyfin showed: ${p.Shown}`] : []),
        ...(p.Timeline ?? []).map((m) => `  ${new Date(m.At).toISOString()} ${momentText(m)}`),
      ].join('\n'),
    )
    .join('\n\n');
