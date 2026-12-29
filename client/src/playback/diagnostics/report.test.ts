import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PlayerState } from '../../compat/playbackManager';
import {
  browserName,
  errorName,
  playerError,
  playerErrorKind,
  type Report,
  reportText,
  safeName,
  sentFacts,
  streamFacts,
  shownError,
} from './report';

const state: PlayerState = {
  PlayState: {
    PlayMethod: 'DirectPlay',
    PlaySessionId: 'session-secret',
    AudioStreamIndex: 2,
    SubtitleStreamIndex: 3,
  },
  NowPlayingItem: { Id: 'item-id', Name: 'Private Home Movie' },
  MediaSource: {
    Id: 'source-id',
    Container: 'mkv',
    SupportsTranscoding: true,
    MediaStreams: [
      {
        Type: 'Video',
        Index: 0,
        Codec: 'hevc',
        BitDepth: 10,
        VideoRangeType: 'HDR10',
        Width: 3840,
        Height: 2160,
      },
      { Type: 'Audio', Index: 1, Codec: 'truehd', Channels: 8 },
      { Type: 'Audio', Index: 2, Codec: 'ac3', Channels: 6 },
      { Type: 'Subtitle', Index: 3, Codec: 'subrip' },
    ],
  },
};
Object.assign(state.MediaSource!, {
  Path: '/mnt/private/Private Home Movie.mkv',
  TranscodingUrl: '/videos/x/master.m3u8?ApiKey=TOKEN123',
});

afterEach(() => vi.restoreAllMocks());

describe("jellyfin-web's error window", () => {
  it.each([
    ['PlaybackError.PLAYER_ERROR', 'PlaybackError.PLAYER_ERROR', 'player'],
    ['PlaybackError.NotAllowed', 'PlaybackError.NotAllowed', 'server'],
    ['PLAYER_ERROR', 'unknown', 'player'],
    ['PLAYER_PlaybackError.ERROR', 'unknown', 'player'],
    ['http://nas/PlaybackError.PLAYER_ERROR', 'unknown', 'player'],
  ])('is known by its whole key: %s', (key, shown, kind) => {
    expect(shownError(key)).toMatchObject({ shown, kind });
  });
});

describe('playback report', () => {
  it('takes only the known error name from a browser message', () => {
    expect(errorName('PipelineStatus::PIPELINE_ERROR_DECODE: video decode error!')).toBe(
      'PIPELINE_ERROR_DECODE',
    );
    expect(errorName('DEMUXER_ERROR_COULD_NOT_OPEN: http://nas/Videos/1?api_key=abc')).toBe(
      'DEMUXER_ERROR_COULD_NOT_OPEN',
    );
    expect(errorName('NS_ERROR_DOM_MEDIA_FATAL_ERR (0x806e0005) - /builds/x.cpp')).toBe(
      'NS_ERROR_DOM_MEDIA_FATAL_ERR',
    );
    expect(errorName('404: Not Found http://nas/PIPELINE_SECRET_NAMEx1')).toBeUndefined();
    expect(errorName('/home/me/PIPELINE_FAMILY_MOVIE.mkv')).toBeUndefined();
    expect(playerError('my-film.mkv')).toBeUndefined();
    expect(playerError('SERVER_ERROR')).toBe('SERVER_ERROR');
    expect(errorName(undefined)).toBeUndefined();
  });

  it('refuses names that could carry anything else', () => {
    expect(safeName('mov,mp4,m4a')).toBe('mov,mp4,m4a');
    for (const bad of ['http://x', '/mnt/film', 'a b', 'x'.repeat(25), '', 7, null, { a: 1 }])
      expect(safeName(bad)).toBeUndefined();
  });

  it('tells decoder errors from network ones and the rest', () => {
    expect(playerErrorKind('MEDIA_DECODE_ERROR')).toBe('decoder');
    expect(playerErrorKind('MEDIA_NOT_SUPPORTED')).toBe('unsupported');
    expect(playerErrorKind('SERVER_ERROR')).toBe('network');
    expect(playerErrorKind('FATAL_HLS_ERROR')).toBe('player');
    expect(playerErrorKind(undefined)).toBe('player');
  });

  it('describes the audio and subtitles that are on, not the first ones', () => {
    const canPlay = vi.spyOn(HTMLMediaElement.prototype, 'canPlayType').mockReturnValue('probably');
    expect(streamFacts(state)).toEqual({
      method: 'DirectPlay',
      container: 'mkv',
      video: 'hevc 10-bit HDR10 3840x2160',
      audio: 'ac3 6 ch',
      subtitles: 'subrip',
      canConvert: true,
      claimed: true,
    });
    // The 10-bit profile, for a 10-bit file.
    expect(canPlay).toHaveBeenCalledWith('video/mp4; codecs="hvc1.2.4.L120.90"');
    expect(streamFacts({ ...state, PlayState: { SubtitleStreamIndex: -1 } }).subtitles).toBe('off');
    expect(streamFacts({})).toMatchObject({ method: undefined, video: undefined, subtitles: undefined });
  });

  it('says what the server converts and what it copies', () => {
    expect(
      sentFacts({
        VideoCodec: 'av1',
        AudioCodec: 'aac',
        IsAudioDirect: true,
        HardwareAccelerationType: 'nvenc',
      }),
    ).toBe('av1 (converted, nvenc), aac (copied)');
    expect(sentFacts({ VideoCodec: 'hevc', IsVideoDirect: true, AudioCodec: 'aac' })).toBe(
      'hevc (copied), aac (converted)',
    );
  });

  it('leaves out titles, ids, paths, addresses and tokens', () => {
    const report: Report = {
      at: new Date(),
      outcome: 'recovered',
      problems: [
        {
          kind: 'decoder',
          code: errorName('PIPELINE_ERROR_DECODE: http://nas:8096/Videos/item-id/stream?ApiKey=TOKEN123'),
          position: 65,
          atStart: true,
          count: 2,
          stream: streamFacts(state),
        },
      ],
      now: {
        ...streamFacts({ ...state, PlayState: { PlayMethod: 'Transcode' } }),
        sent: 'av1 (converted, nvenc)',
      },
    };
    const text = reportText(report, 'abc123');
    expect(text).toContain("1. This device's decoder failed (PIPELINE_ERROR_DECODE) ×2");
    expect(text).toContain('Position: 1:05 (before the first frame)');
    expect(text).toContain('File: mkv / hevc 10-bit HDR10 3840x2160 / ac3 6 ch');
    expect(text).toContain('Result: another stream is playing');
    expect(text).toContain('Server sends: av1 (converted, nvenc)');
    expect(text).not.toMatch(/Private|item-id|source-id|session-secret|TOKEN|ApiKey|http|\/mnt|\.mkv|nas/i);
  });

  it('names the browser and system without the whole user agent', () => {
    const win =
      'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36';
    expect(browserName(win)).toBe('Chrome 143, Windows');
    expect(browserName(`${win} Edg/143.0.1`)).toBe('Edge 143, Windows');
    expect(
      browserName(
        'Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.5 Mobile/15E148 Safari/604.1',
      ),
    ).toBe('Safari 18, iPhone');
    expect(
      browserName(
        'Mozilla/5.0 (Linux; Android 12; BRAVIA) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/142.0.0.0 Safari/537.36',
      ),
    ).toBe('Chrome 142, Android');
    expect(browserName('Mozilla/5.0 (X11; Linux x86_64; rv:145.0) Gecko/20100101 Firefox/145.0')).toBe(
      'Firefox 145, Linux',
    );
    expect(browserName('something')).toBe('unknown');
  });
});
