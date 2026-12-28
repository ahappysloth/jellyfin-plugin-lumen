import { appSupports } from '../../compat/jellyfin';
import type { PlaybackManager, Player, PlayerState, RepeatMode, Stream } from '../../compat/playbackManager';
import { APP_FEATURES } from '../../compat/registry';

/** Everything the controls show, read from jellyfin-web's playback manager in one pass. */
export interface PlayerSnapshot {
  player: Player;
  item: PlayerState['NowPlayingItem'];
  /** The playing media source (for trickplay). */
  mediaSourceId: string | undefined;
  /** The stream's session on the server. */
  playSessionId: string | undefined;
  positionMs: number;
  durationMs: number;
  /** End of the buffered range that contains the playhead. */
  bufferedMs: number;
  paused: boolean;
  canSeek: boolean;
  volume: number;
  muted: boolean;
  audioTracks: Stream[];
  audioIndex: number;
  subtitleTracks: Stream[];
  subtitleIndex: number;
  autoQuality: boolean;
  maxBitrate: number;
  /**
   * The playing video's height as its quality class sees it (classHeight): a 1920×804 widescreen film counts as 1080,
   * not 804. For the quality label ("1080p") and the presets offered.
   */
  videoHeight: number | null;
  rates: number[];
  rate: number;
  aspectRatios: { name: string; id: string }[];
  aspectRatio: string;
  subtitleOffset: number | null;
  /** Position in jellyfin-web's play queue (episodes queued by "play"), -1 if unknown. */
  playlistIndex: number;
  /** null when the player can't repeat (no Repeat row). */
  repeatMode: RepeatMode | null;
  /** DirectPlay, DirectStream or Transcode (Playback info). */
  playMethod: string | null;
  mediaSource: PlayerState['MediaSource'];
}

const TICKS_PER_MS = 10_000;

function attempt<T>(fn: () => T, fallback: T): T {
  try {
    return fn() ?? fallback;
  } catch {
    return fallback;
  }
}

/**
 * jellyfin-web's playing position alone, in ms: for what looks at it often and needs nothing else. 0 while there is none
 * (jellyfin-web works it out as NaN then).
 */
export const readPosition = (pm: PlaybackManager, player: Player): number =>
  attempt(() => pm.currentTime(player), 0) || 0;

export function readPlayerState(pm: PlaybackManager, player: Player): PlayerSnapshot {
  const state = attempt(() => pm.getPlayerState(player), {} as PlayerState);
  const positionMs = readPosition(pm, player);
  const durationMs = attempt(() => pm.duration(player), 0) / TICKS_PER_MS;
  const ranges = state.PlayState?.BufferedRanges ?? [];
  const positionTicks = positionMs * TICKS_PER_MS;
  const buffered = ranges.find((r) => r.start <= positionTicks + 1 && r.end >= positionTicks);
  const video = state.MediaSource?.MediaStreams?.find((s) => s.Type === 'Video');
  const playlistIndex = attempt(() => pm.getCurrentPlaylistIndex(player), -1);
  return {
    player,
    item: state.NowPlayingItem,
    mediaSourceId: state.MediaSource?.Id,
    playSessionId: state.PlayState?.PlaySessionId,
    positionMs,
    durationMs,
    bufferedMs: buffered ? buffered.end / TICKS_PER_MS : positionMs,
    paused: attempt(() => pm.paused(player), false),
    canSeek: state.PlayState?.CanSeek !== false && durationMs > 0,
    volume: readVolume(pm, player),
    muted: attempt(() => pm.isMuted(player), false),
    audioTracks: attempt(() => pm.audioTracks(player), []),
    audioIndex: attempt(() => pm.getAudioStreamIndex(player), -1),
    subtitleTracks: attempt(() => pm.subtitleTracks(player), []),
    subtitleIndex: attempt(() => pm.getSubtitleStreamIndex(player), -1),
    autoQuality: attempt(() => pm.enableAutomaticBitrateDetection(player), true),
    maxBitrate: attempt(() => pm.getMaxStreamingBitrate(player), 0),
    videoHeight: classHeight(video?.Width, video?.Height),
    rates: attempt(() => pm.getSupportedPlaybackRates(player).map((r) => r.id), [] as number[]),
    rate: attempt(() => pm.getPlaybackRate(player), 1),
    aspectRatios: attempt(() => pm.getSupportedAspectRatios(player), []),
    aspectRatio: attempt(() => pm.getAspectRatio(player), 'auto'),
    subtitleOffset: attempt(
      () => (pm.supportSubtitleOffset?.(player) ? (pm.getPlayerSubtitleOffset?.(player) ?? 0) : null),
      null,
    ),
    playlistIndex,
    repeatMode: pm.getRepeatMode ? attempt<RepeatMode | null>(() => pm.getRepeatMode!(player), null) : null,
    playMethod: state.PlayState?.PlayMethod ?? null,
    mediaSource: state.MediaSource,
  };
}

/**
 * The player's volume, 0–100. Where the device's own buttons set the volume (appHost's PhysicalVolumeControl, for a
 * local player), jellyfin-web's playback manager doesn't ask the player: it answers a fixed 1 (and ignores setVolume).
 * That isn't 1%: the picture plays at whatever the device is set to, so it counts as full (muted still shows muted).
 */
export function readVolume(pm: PlaybackManager, player: Player): number {
  if (player.isLocalPlayer && appSupports(APP_FEATURES.physicalVolumeControl)) return 100;
  return attempt(() => pm.getVolume(player), 100);
}

/**
 * What the controls would draw from a snapshot, as one comparable string: an unchanged key means nothing to redraw.
 * The playing position is left out when it isn't on screen (controls hidden while playing).
 */
export function snapshotKey(snap: PlayerSnapshot, withPosition: boolean): string {
  return JSON.stringify(snap, (key, value: unknown) => {
    if (key === 'player' || key === 'playSessionId') return undefined;
    if (key === 'item') return (value as PlayerSnapshot['item'])?.Id;
    if (!withPosition && (key === 'positionMs' || key === 'bufferedMs')) return undefined;
    return value;
  });
}

/**
 * The height a video's quality is named by. A film cropped to a wide frame keeps its width and loses height (1080p's
 * 1920 × 1080 becomes 1920 × 804 at 2.39:1, 4K's 3840 × 1600), so the width counts too: the larger of the height and
 * the height a 16:9 frame of that width would have. null when neither is known.
 */
export function classHeight(width: number | undefined, height: number | undefined): number | null {
  const fromWidth = width ? Math.round((width * 9) / 16) : 0;
  return Math.max(height ?? 0, fromWidth) || null;
}
