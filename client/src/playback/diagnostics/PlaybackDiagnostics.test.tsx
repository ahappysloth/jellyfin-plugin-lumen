import { act, fireEvent, render, screen } from '@testing-library/preact';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createFakeClient } from '../../../test/fakeClient';
import { makeContext } from '../../../test/viewContext';
import * as compat from '../../compat/playbackManager';
import * as retries from '../../compat/streamRetries';
import * as session from '../play';
import { WEB_PLUGIN_KEY } from '../../compat/webPlugin';
import { ToastHost } from '../../components/Toast';
import { clearStarting, showStarting, startingInfo } from '../starting';
import { watchPlayback } from './lazyDiagnostics';
import { ProblemRows, watch } from './PlaybackDiagnostics';
import * as page from '../../util/reloadPage';
import { resetSessionCaches } from '../../util/sessionCaches';
import { currentReport, forget, HANDED_WAIT_MS, resetWatch, RETRY_WAIT_MS, STALL_MS } from './watch';

const direct = {
  PlayState: { PlayMethod: 'DirectPlay', PlaySessionId: 'one', AudioStreamIndex: 1, SubtitleStreamIndex: -1 },
  NowPlayingItem: { Id: 'item1', Name: 'Private Title' },
  MediaSource: {
    Container: 'mkv',
    SupportsTranscoding: true,
    MediaStreams: [
      { Type: 'Video', Index: 0, Codec: 'hevc' },
      { Type: 'Audio', Index: 1, Codec: 'ac3' },
    ],
  },
};
const converted = {
  ...direct,
  PlayState: { ...direct.PlayState, PlayMethod: 'Transcode', PlaySessionId: 'two' },
};

let video: HTMLVideoElement;
let reload: ReturnType<typeof vi.spyOn>;
let media: {
  error: { code: number; message: string } | null;
  currentTime: number;
  paused: boolean;
  readyState: number;
};
let state: compat.PlayerState;
let handlers: Map<string, (event: unknown, arg?: unknown) => void>;
const player: compat.Player = { isLocalPlayer: true };
const pm = {
  getCurrentPlayer: vi.fn((): compat.Player | null => player),
  getPlayerState: () => state,
  stop: vi.fn(),
  syncPlayEnabled: false,
};
const client = createFakeClient(() => [
  {
    DeviceId: 'dev+ice',
    UserId: 'user1',
    TranscodingInfo: { VideoCodec: 'av1', HardwareAccelerationType: 'nvenc' },
  },
]);

const pass = (ms: number): Promise<void> => act(async () => void (await vi.advanceTimersByTimeAsync(ms)));
const fail = (
  code = 3,
  message = 'PipelineStatus::PIPELINE_ERROR_DECODE: http://nas/x?ApiKey=TOKEN',
): void => {
  media.error = { code, message };
  media.paused = true;
  video.dispatchEvent(new Event('error'));
};
/** Playback moves on for `s` seconds. */
const play = async (s: number): Promise<void> => {
  Object.assign(media, { error: null, paused: false, readyState: 4 });
  for (let i = 0; i < s; i++) {
    media.currentTime += 1;
    await pass(1000);
  }
};

beforeEach(() => {
  vi.useFakeTimers();
  location.hash = '#/details/video';
  state = direct;
  handlers = new Map();
  pm.getCurrentPlayer.mockReturnValue(player);
  pm.stop.mockClear();
  pm.syncPlayEnabled = false;
  delete player.isChangingStream;
  vi.spyOn(compat, 'getPlaybackManager').mockReturnValue(pm as unknown as compat.PlaybackManager);
  (window as unknown as Record<string, unknown>)[WEB_PLUGIN_KEY] = {
    deps: { events: { on: (_t: unknown, name: string, fn: () => void) => handlers.set(name, fn) } },
  };
  media = { error: null, currentTime: 0, paused: false, readyState: 1 };
  video = document.createElement('video');
  video.className = 'htmlvideoplayer';
  video.setAttribute('src', 'http://nas/stream?ApiKey=TOKEN');
  for (const key of Object.keys(media) as (keyof typeof media)[])
    Object.defineProperty(video, key, { get: () => media[key] });
  document.body.append(video);
  reload = vi.spyOn(page, 'reloadPage').mockImplementation(() => undefined);
  render(<ToastHost />);
  watch(makeContext(client));
});
afterEach(() => {
  resetWatch();
  video.remove();
  Reflect.deleteProperty(window, WEB_PLUGIN_KEY);
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('playback diagnostics', () => {
  it('tells the server when it fails and how it ended, with nothing private but the id it asks for', async () => {
    const sent = () =>
      client.requests
        .filter((r) => r.url.endsWith('Lumen/PlaybackProblems'))
        .map((r) => JSON.parse(r.data as string) as Record<string, unknown>);
    client.requests.length = 0;
    fail();
    await pass(0);
    expect(sent()).toMatchObject([
      {
        ItemId: 'item1',
        Outcome: 'checking',
        Failures: [{ Kind: 'decoder', Code: 'PIPELINE_ERROR_DECODE', Method: 'DirectPlay', AtStart: true }],
      },
    ]);
    state = converted;
    media.error = null;
    await play(3);
    expect(sent().map((r) => r.Outcome)).toEqual(['checking', 'retrying', 'recovered', 'recovered']);
    expect(sent()[3]).toMatchObject({ Id: sent()[0]!.Id, Now: 'Transcode, av1 (converted, nvenc)' });
    expect(JSON.stringify(sent())).not.toMatch(/Private|TOKEN|http|nas|user1/);
    // One report per change, not per second.
    await pass(RETRY_WAIT_MS * 2);
    expect(sent()).toHaveLength(4);
  });

  it('notes a decoder error, and that another stream took over', async () => {
    await play(5);
    fail();
    expect(currentReport('item1')).toMatchObject({
      outcome: 'checking',
      problems: [{ kind: 'decoder', code: 'PIPELINE_ERROR_DECODE', atStart: false }],
    });
    state = converted;
    media.error = null;
    await pass(1000);
    expect(currentReport('item1')?.outcome).toBe('retrying');
    await play(2);
    const report = currentReport('item1')!;
    expect(report.outcome).toBe('recovered');
    expect(report.now).toMatchObject({ method: 'Transcode', sent: 'av1 (converted, nvenc)' });
    // Playback goes on: nothing to interrupt it for.
    await pass(RETRY_WAIT_MS * 2);
    expect(screen.queryByText('Details')).toBeNull();
  });

  it('explains a decoder that failed before the player opened, and puts the dead player away', async () => {
    location.hash = '#/details?id=item1';
    showStarting({ title: 'Private Title', backdrop: null });
    pm.getCurrentPlayer.mockReturnValue(null); // jellyfin-web names it once play() has answered
    fail();
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(RETRY_WAIT_MS + 1000);
    const dialog = screen.getByRole('alertdialog', { name: 'Playback problem' });
    expect(dialog).toHaveTextContent('before the first frame');
    expect(dialog).toHaveTextContent('no further stream started');
    expect(dialog).toHaveTextContent('have the server convert the video');
    expect(dialog.textContent).not.toMatch(/Private|item1|TOKEN|http|nas/);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(pm.stop).toHaveBeenCalledWith(player);
    expect(startingInfo()).toBeNull();
  });

  it('goes away without stopping anything when a late retry plays after all', async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
    state = converted;
    await play(3);
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(pm.stop).not.toHaveBeenCalled();
  });

  it('calls a stall a stall, not a decoder error', async () => {
    await play(3);
    await pass(STALL_MS - 5000);
    expect(currentReport('item1')).toBeNull();
    await pass(6000);
    expect(currentReport('item1')).toMatchObject({ outcome: 'checking', problems: [{ kind: 'stall' }] });
    expect(currentReport('item1')!.problems[0]!.code).toBeUndefined();
    expect(screen.getByText('Playback has stopped moving.')).toBeInTheDocument();
    await play(2);
    expect(currentReport('item1')?.outcome).toBe('resumed');
  });

  it('leaves a pause, a stop and other videos alone', async () => {
    await play(2);
    media.paused = true;
    await pass(STALL_MS * 2);
    fail(1, '');
    video.removeAttribute('src'); // jellyfin-web clears its element as playback ends
    fail(4, 'MEDIA_ELEMENT_ERROR: Empty src attribute');
    const trailer = document.body.appendChild(document.createElement('video'));
    Object.defineProperty(trailer, 'error', { value: { code: 3, message: '' } });
    trailer.dispatchEvent(new Event('error'));
    trailer.remove();
    expect(currentReport('item1')).toBeNull();
  });

  it('counts an error that keeps coming back on one stream', async () => {
    fail();
    fail();
    fail();
    expect(currentReport('item1')?.problems).toHaveLength(1);
    expect(currentReport('item1')?.problems[0]?.count).toBe(3);
  });

  it('reports jellyfin-web giving up, once, though the browser reported the error too', async () => {
    await play(2);
    fail();
    handlers.get('error')!({}, { type: 'MEDIA_DECODE_ERROR' });
    await act(() => handlers.get('playbackerror')!({}, 'MEDIA_DECODE_ERROR'));
    expect(currentReport('item1')).toMatchObject({
      outcome: 'gaveUp',
      problems: [{ kind: 'decoder', count: 1 }],
    });
    expect(screen.getByText('Playback ran into a problem.')).toBeInTheDocument();
  });

  it("notes an HLS error the browser doesn't report, by jellyfin-web's name for it", async () => {
    await play(2);
    handlers.get('error')!({}, { type: 'SERVER_ERROR', url: 'http://nas/?ApiKey=TOKEN' });
    expect(currentReport('item1')?.problems).toMatchObject([{ kind: 'network', code: 'SERVER_ERROR' }]);
  });

  it('names an error whose player jellyfin-web is slow to name, or never does', async () => {
    location.hash = '#/details?id=item1';
    video.setAttribute('src', 'http://nas/Videos/0123456789abcdef0123456789abcdef/stream.mkv?ApiKey=TOKEN');
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(2000);
    expect(currentReport('item1')).toBeNull();
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(1000);
    expect(currentReport('item1')?.outcome).toBe('checking');
    await pass(RETRY_WAIT_MS);
    expect(currentReport('item1')?.outcome).toBe('notRetried');
    act(() => forget());

    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(RETRY_WAIT_MS * 2);
    expect(currentReport('0123456789abcdef0123456789abcdef')?.outcome).toBe('notRetried');
    expect(screen.getByRole('alertdialog').textContent).not.toMatch(/0123456789|TOKEN|nas/);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    // No player to stop: a reload clears its black page.
    expect(reload).toHaveBeenCalled();
  });

  it('notices a start that hangs before jellyfin-web names a player', async () => {
    location.hash = '#/details?id=item1';
    pm.getCurrentPlayer.mockReturnValue(null);
    await pass(STALL_MS + 2000);
    expect(screen.getByRole('alertdialog')).toHaveTextContent('no error reported');
    // It was only slow. The server hears of it once there's a title to name.
    client.requests.length = 0;
    pm.getCurrentPlayer.mockReturnValue(player);
    await play(3);
    expect(currentReport('item1')?.outcome).toBe('resumed');
    const sent = client.requests.map((r) => JSON.parse(r.data as string) as Record<string, unknown>);
    expect(sent.map((r) => [r.ItemId, r.Outcome])).toEqual([
      ['item1', 'checking'],
      ['item1', 'resumed'],
    ]);
  });

  it("doesn't call a failure recovered because the next title plays", async () => {
    client.requests.length = 0;
    fail();
    state = { ...converted, NowPlayingItem: { Id: 'item2' } };
    await play(3);
    expect(currentReport('item1')).toBeNull();
    expect(client.requests.filter((r) => r.data).map((r) => JSON.parse(r.data as string).Outcome)).toEqual([
      'checking',
    ]);
  });

  it("leaves music's errors alone", async () => {
    await play(2);
    client.requests.length = 0;
    state = { ...direct, NowPlayingItem: { Id: 'song', MediaType: 'Audio' } };
    await act(() => handlers.get('playbackerror')!({}, 'SERVER_ERROR'));
    await act(() => handlers.get('error')!({}, { type: 'SERVER_ERROR' }));
    expect(currentReport('song')).toBeNull();
    expect(client.requests).toHaveLength(0);
  });

  /** jellyfin-web makes a new <video> for each playback, and names its player later. */
  const nextVideo = (src: string): void => {
    pm.getCurrentPlayer.mockReturnValue(null);
    video.remove();
    video = document.createElement('video');
    video.className = 'htmlvideoplayer';
    video.setAttribute('src', src);
    media = { error: null, currentTime: 0, paused: false, readyState: 1 };
    for (const key of Object.keys(media) as (keyof typeof media)[])
      Object.defineProperty(video, key, { get: () => media[key] });
    document.body.append(video);
  };

  it("keeps the next title's early error when it lets go of the last title's report", async () => {
    fail();
    nextVideo('blob:x');
    fail();
    await pass(2000);
    expect(currentReport('item1')?.problems).toHaveLength(1);
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(1000);
    expect(currentReport('item2')).toMatchObject({ problems: [{ kind: 'decoder' }] });
  });

  it("doesn't take a new video for the failed one while it has no name", async () => {
    fail();
    nextVideo('blob:x');
    await play(3);
    expect(currentReport('item1')?.outcome).toBe('checking');
    // It was the retry.
    state = converted;
    pm.getCurrentPlayer.mockReturnValue(player);
    await play(2);
    expect(currentReport('item1')?.outcome).toBe('recovered');

    fail();
    nextVideo('http://nas/Videos/0123456789abcdef0123456789abcdef/stream.mkv');
    await play(1);
    expect(currentReport('item1')).toBeNull();
  });

  it('leaves a newer Play click alone when the old report is closed', async () => {
    location.hash = '#/details?id=item1';
    showStarting({ title: 'old', backdrop: null });
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    const newer = { title: 'new', backdrop: null };
    showStarting(newer);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(startingInfo()).toBe(newer);
    expect(pm.stop).not.toHaveBeenCalled();
    await pass(1000);
    expect(currentReport('item1')).toBeNull();
    clearStarting();
  });

  it("doesn't start watching for a session that ended while its file loaded", async () => {
    resetSessionCaches();
    client.requests.length = 0;
    watchPlayback(makeContext(client));
    resetSessionCaches();
    await vi.dynamicImportSettled();
    fail();
    await pass(RETRY_WAIT_MS * 2);
    expect(client.requests).toHaveLength(0);

    watchPlayback(makeContext(client));
    await vi.dynamicImportSettled();
    fail();
    await pass(0);
    expect(client.requests).toHaveLength(1);
  });

  it('keeps a failure together with a retry that has no name yet', async () => {
    fail();
    nextVideo('blob:x');
    fail();
    await pass(RETRY_WAIT_MS * 2);
    expect(currentReport('item1')?.problems).toHaveLength(2);
    state = converted;
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(1000);
    expect(currentReport('item1')?.problems.map((p) => p.stream.method)).toEqual(['DirectPlay', 'Transcode']);
  });

  it("doesn't call it a recovery when Play is clicked again", async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(1000);
    // Its loading screen may come and go between two looks.
    showStarting({ title: 'again', backdrop: null });
    clearStarting();
    nextVideo('blob:x');
    pm.getCurrentPlayer.mockReturnValue(player);
    client.requests.length = 0;
    await play(3);
    expect(currentReport('item1')).toBeNull();
    // Its own failure is its own report, and Close puts it away.
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(currentReport('item1')?.problems).toHaveLength(1);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(pm.stop).toHaveBeenCalledWith(player);
    expect(startingInfo()).toBeNull();
  });

  it("closing an old report keeps the next video's error", async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    nextVideo('blob:x');
    fail();
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(pm.stop).not.toHaveBeenCalled();
    expect(reload).not.toHaveBeenCalled();
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(1000);
    expect(currentReport('item2')?.problems).toHaveLength(1);
  });

  it("gives an unnamed video's error to its own title once it has a name", async () => {
    client.requests.length = 0;
    fail();
    nextVideo('blob:x');
    fail();
    await pass(RETRY_WAIT_MS * 2);
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(1000);
    expect(currentReport('item2')).toMatchObject({ outcome: 'checking', problems: [{ kind: 'decoder' }] });
    // The server never heard the guess.
    const sent = client.requests.filter((r) => r.data).map((r) => JSON.parse(r.data as string));
    expect(sent.map((r) => [r.ItemId, r.Failures.length])).toEqual([
      ['item1', 1],
      ['item2', 1],
    ]);
  });

  const id = '0123456789abcdef0123456789abcdef';
  const address = `http://nas/Videos/${id}/stream.mkv?ApiKey=TOKEN`;
  const named = (s: typeof direct): typeof direct => ({ ...s, NowPlayingItem: { Id: id, Name: 'x' } });

  it('explains a retry that fails before the first failure was put down', async () => {
    location.hash = '#/details?id=item1';
    pm.getCurrentPlayer.mockReturnValue(null);
    video.setAttribute('src', address);
    fail();
    nextVideo('blob:x');
    state = named(converted);
    pm.getCurrentPlayer.mockReturnValue(player);
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(currentReport(id)).toMatchObject({ outcome: 'notRetried', problems: [{}, {}] });
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
  });

  it('keeps a failure whose title is known when its retry fails without a name', async () => {
    client.requests.length = 0;
    pm.getCurrentPlayer.mockReturnValue(null);
    video.setAttribute('src', address);
    fail();
    nextVideo('blob:x');
    fail();
    await pass(0);
    const sent = client.requests.filter((r) => r.data).map((r) => JSON.parse(r.data as string));
    expect(sent).toMatchObject([{ ItemId: id, Failures: [{ Kind: 'decoder' }] }]);
    await pass(RETRY_WAIT_MS + 1000);
    expect(currentReport(id)?.problems).toHaveLength(2);
  });

  it('tells a late retry in the same video from the stream that failed', async () => {
    pm.getCurrentPlayer.mockReturnValue(null);
    video.setAttribute('src', address);
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    media.error = null;
    video.setAttribute('src', 'blob:x');
    state = named(converted);
    pm.getCurrentPlayer.mockReturnValue(player);
    await play(3);
    const report = currentReport(id)!;
    expect(report.outcome).toBe('recovered');
    expect(report.problems[0]!.stream.method).toBeUndefined();
  });

  it("never blames a title for an error whose title it can't tell", async () => {
    pm.getCurrentPlayer.mockReturnValue(null);
    video.setAttribute('src', 'blob:x');
    fail();
    nextVideo('blob:y');
    state = converted;
    pm.getCurrentPlayer.mockReturnValue(player);
    await play(3);
    expect(currentReport('item1')).toBeNull();
  });

  it.each([true, false])('blames the stream that failed, not the retry (new video: %s)', async (fresh) => {
    pm.getCurrentPlayer.mockReturnValue(null);
    state = named(converted);
    video.setAttribute('src', address);
    fail();
    if (fresh) nextVideo('blob:x');
    else video.setAttribute('src', 'blob:x');
    media.error = null;
    await pass(RETRY_WAIT_MS * 2);
    expect(screen.queryByText('Details')).toBeNull();
    // Sent, though the retry has no name yet.
    expect(currentReport(id)?.problems).toHaveLength(1);
    pm.getCurrentPlayer.mockReturnValue(player);
    await play(3);
    expect(currentReport(id)).toMatchObject({
      outcome: 'recovered',
      problems: [{ kind: 'decoder', atStart: true, stream: { method: undefined } }],
    });
  });

  it('clears the page after a second failure like the first, neither with a name', async () => {
    location.hash = '#/details?id=item1';
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(RETRY_WAIT_MS * 2);
    nextVideo('blob:x');
    fail();
    await pass(RETRY_WAIT_MS * 2);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(reload).toHaveBeenCalled();
  });

  it('stops a player that got its name just before Close', async () => {
    location.hash = '#/details?id=item1';
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(RETRY_WAIT_MS * 2);
    pm.getCurrentPlayer.mockReturnValue(player);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(pm.stop).toHaveBeenCalledWith(player);
  });

  it('reports a recovery at once, though what the server sends is looked up after', async () => {
    client.requests.length = 0;
    fail();
    state = converted;
    media.error = null;
    vi.spyOn(session, 'findOwnSession').mockReturnValue(new Promise(() => undefined));
    await play(2);
    const last = client.requests.filter((r) => r.data).pop()!;
    expect(JSON.parse(last.data as string)).toMatchObject({ Outcome: 'recovered', Now: 'Transcode' });
  });

  it('explains a second failure of the same title', async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
    expect(currentReport('item1')?.problems).toHaveLength(1);
  });

  it('never stops a playback that started since, or a group', async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    state = { ...converted, NowPlayingItem: { Id: 'item2' } };
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(pm.stop).not.toHaveBeenCalled();
    expect(reload).not.toHaveBeenCalled();

    state = direct;
    pm.syncPlayEnabled = true;
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Close' })));
    expect(pm.stop).not.toHaveBeenCalled();
    expect(reload).toHaveBeenCalled();
  });

  it('goes with the session, or when jellyfin-web takes the page back', async () => {
    location.hash = '#/details?id=item1';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    await act(() => resetSessionCaches());
    expect(screen.queryByRole('alertdialog')).toBeNull();
    client.requests.length = 0;
    fail();
    handlers.get('playbackerror')?.({}, 'SERVER_ERROR');
    await pass(RETRY_WAIT_MS * 2);
    expect(client.requests).toHaveLength(0);
    watch(makeContext(client));

    const root = document.body.appendChild(document.createElement('div'));
    root.id = 'lmn-root';
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(root.querySelector('[role=alertdialog]')).not.toBeNull();
    root.style.display = 'none';
    await pass(1000);
    expect(root.querySelector('[role=alertdialog]')).toBeNull();
    expect(pm.stop).not.toHaveBeenCalled();
    root.remove();
  });

  it("doesn't take a seek for playback, or slow playback for a stall", async () => {
    await play(3);
    fail();
    state = converted;
    Object.assign(media, { error: null, paused: false, currentTime: 60 });
    video.dispatchEvent(new Event('seeking'));
    await pass(3000);
    expect(currentReport('item1')?.outcome).toBe('retrying');
    for (let i = 0; i < 60; i++) {
      media.currentTime += 0.2;
      await pass(1000);
    }
    expect(currentReport('item1')).toMatchObject({ outcome: 'recovered', problems: [{ kind: 'decoder' }] });
  });

  it("ignores a late error from a player that isn't playing any more, and anything while casting", async () => {
    await play(2);
    pm.getCurrentPlayer.mockReturnValue({ isLocalPlayer: true });
    handlers.get('error')!({}, { type: 'SERVER_ERROR' });
    pm.getCurrentPlayer.mockReturnValue({ isLocalPlayer: false });
    await act(() => handlers.get('playbackerror')!({}, 'SERVER_ERROR'));
    expect(currentReport('item1')).toBeNull();
    expect(screen.queryByText('Details')).toBeNull();
  });

  it("notes a retry that's refused at once as a failure of its own", async () => {
    await play(2);
    fail();
    state = converted;
    media.error = null;
    handlers.get('error')!({}, { type: 'SERVER_ERROR' });
    expect(currentReport('item1')?.problems.map((p) => p.kind)).toEqual(['decoder', 'network']);
  });

  it('starts afresh once playback is over', async () => {
    fail();
    pm.getCurrentPlayer.mockReturnValue(null);
    video.removeAttribute('src');
    // Not at once: a retry may leave a gap.
    await pass(4000);
    expect(currentReport('item1')).not.toBeNull();
    await pass(7000);
    expect(currentReport('item1')).toBeNull();
  });

  it('shows the problem in Playback info, with its details to copy', async () => {
    const written: string[] = [];
    vi.stubGlobal('navigator', {
      userAgent: 'Firefox/145.0',
      clipboard: { writeText: (t: string) => Promise.resolve(void written.push(t)) },
    });
    fail();
    render(
      <dl>
        <ProblemRows build="b1" item="item1" />
      </dl>,
    );
    expect(screen.getByText("This device's decoder failed (PIPELINE_ERROR_DECODE)")).toBeInTheDocument();
    await act(() => void fireEvent.click(screen.getByRole('button', { name: 'Details' })));
    await act(async () => void fireEvent.click(screen.getByRole('button', { name: 'Copy details' })));
    await pass(20);
    expect(screen.getByRole('button', { name: 'Copied' })).toBeInTheDocument();
    expect(written[0]).toContain('Method: DirectPlay');
    expect(written[0]).not.toMatch(/Private|TOKEN|http/);
    await act(() => void fireEvent.keyDown(document.body, { key: 'Escape' }));
    expect(screen.queryByRole('alertdialog')).toBeNull();
    expect(pm.stop).not.toHaveBeenCalled(); // asked for, not a dead start
    vi.unstubAllGlobals();
  });
});

describe('an error jellyfin-web missed', () => {
  const trigger = vi.fn();
  const ownSession = (info: object | undefined) =>
    vi.spyOn(session, 'findOwnSession').mockResolvedValue({
      NowPlayingItem: { Id: 'item1' },
      TranscodingInfo: info,
    } as never);

  beforeEach(() => {
    trigger.mockReset();
    // As jellyfin-web's events do: everyone listening hears it, Lumen too.
    trigger.mockImplementation((_t: unknown, name: string, args: unknown[]) =>
      handlers.get(name)?.({ type: name }, args[0]),
    );
    const slot = (window as unknown as Record<string, { deps: { events: Record<string, unknown> } }>)[
      WEB_PLUGIN_KEY
    ]!;
    slot.deps.events.trigger = trigger;
    location.hash = '#/details?id=item1';
  });
  // A dialog left open would be the next test's.
  afterEach(() => act(() => resetSessionCaches()));

  it('is handed to it once, and its retry plays with nothing shown', async () => {
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(1000);
    expect(trigger).not.toHaveBeenCalled();
    pm.getCurrentPlayer.mockReturnValue(player); // play() has answered
    await pass(3000);
    expect(trigger.mock.calls).toEqual([[player, 'error', [{ type: 'MEDIA_DECODE_ERROR' }]]]);
    expect(currentReport('item1')).toMatchObject({ outcome: 'retrying', problems: [{ count: 1 }] });
    // A server that's slow to convert.
    await pass(RETRY_WAIT_MS);
    expect(screen.queryByRole('alertdialog')).toBeNull();
    state = converted;
    await play(3);
    expect(currentReport('item1')?.outcome).toBe('recovered');
    expect(trigger).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('alertdialog')).toBeNull();
  });

  it("isn't handed over twice when the retry never comes: it's explained", async () => {
    fail();
    await pass(HANDED_WAIT_MS + 4000);
    expect(trigger).toHaveBeenCalledTimes(1);
    expect(currentReport('item1')?.outcome).toBe('notRetried');
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
    await pass(HANDED_WAIT_MS);
    expect(trigger).toHaveBeenCalledTimes(1);
  });

  it("isn't handed over again when the converted stream fails too", async () => {
    ownSession({ VideoCodec: 'hevc', IsVideoDirect: false });
    fail();
    await pass(2000);
    state = converted;
    fail();
    await pass(RETRY_WAIT_MS + 1000);
    expect(trigger).toHaveBeenCalledTimes(1);
    expect(currentReport('item1')).toMatchObject({ outcome: 'notRetried', problems: [{}, {}] });
    expect(screen.getByRole('alertdialog')).toBeInTheDocument();
  });

  it('is handed over again the next time Play is clicked', async () => {
    showStarting({ title: 'x', backdrop: null });
    fail();
    await pass(2000);
    showStarting({ title: 'x', backdrop: null });
    await pass(1000);
    fail();
    await pass(2000);
    expect(trigger).toHaveBeenCalledTimes(2);
    clearStarting();
  });

  it('is handed over for the next episode too, whose error comes before anything else is seen of it', async () => {
    fail();
    await pass(2000);
    state = converted;
    await play(3);
    expect(currentReport('item1')?.outcome).toBe('recovered');
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    fail();
    await pass(2000);
    expect(trigger).toHaveBeenCalledTimes(2);
    expect(currentReport('item2')?.outcome).toBe('retrying');
  });

  it('is handed over however late the player gets its name', async () => {
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    await pass(RETRY_WAIT_MS - 1000);
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(2000);
    expect(trigger).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('alertdialog')).toBeNull();
  });

  it("doesn't go by what another tab is playing", async () => {
    state = converted;
    vi.spyOn(session, 'findOwnSession').mockResolvedValue({
      NowPlayingItem: { Id: 'other' },
      TranscodingInfo: { IsVideoDirect: true },
    } as never);
    fail();
    await pass(RETRY_WAIT_MS * 2);
    expect(trigger).not.toHaveBeenCalled();
  });

  describe('and the request for another stream', () => {
    /** jellyfin-web asks; what comes back says whether the answer, once here, is still wanted. */
    let ask: () => () => boolean;
    beforeEach(() => {
      const watched = vi.spyOn(retries, 'watchRetries');
      watch(makeContext(client));
      ask = watched.mock.calls[0]![1];
    });

    it("isn't doubled: a retry of jellyfin-web's own, which no event tells of, is left to it", async () => {
      fail();
      ask();
      await pass(RETRY_WAIT_MS * 2);
      expect(trigger).not.toHaveBeenCalled();
    });

    it("isn't doubled when jellyfin-web asks before the failure is seen here", async () => {
      pm.getCurrentPlayer.mockReturnValue(null);
      fail();
      pm.getCurrentPlayer.mockReturnValue(player);
      ask();
      await pass(RETRY_WAIT_MS * 2);
      expect(currentReport('item1')?.problems).toHaveLength(1);
      expect(trigger).not.toHaveBeenCalled();
    });

    it('is no reason to leave the same title alone when it is played again, in a stream like the last', async () => {
      fail();
      ask();
      showStarting({ title: 'x', backdrop: null });
      fail(); // sooner than the next look at the player
      expect(currentReport('item1')?.problems).toMatchObject([{ count: 1 }]);
      await pass(2000);
      expect(trigger).toHaveBeenCalledTimes(1);
      clearStarting();
    });

    it('is answered while the failure is still what is playing', async () => {
      fail();
      const wanted = ask();
      await pass(3000);
      expect(wanted()).toBe(true);
    });

    it.each<[string, () => void]>([
      ['playback was stopped', () => pm.getCurrentPlayer.mockReturnValue(null)],
      ['Play was clicked', () => showStarting({ title: 'x', backdrop: null })],
      ['another title started', () => (state = { ...direct, NowPlayingItem: { Id: 'item2' } })],
      ['another answer came first', () => (state = converted)],
    ])("isn't answered once %s", (_why, moveOn) => {
      fail();
      const wanted = ask();
      moveOn();
      expect(wanted()).toBe(false);
      clearStarting();
    });

    it("isn't judged when nothing was playing here", () => {
      pm.getCurrentPlayer.mockReturnValue(null);
      expect(ask()()).toBe(true);
    });

    it("isn't answered after it was stopped, signed out since or not", () => {
      const wanted = ask();
      resetSessionCaches();
      pm.getCurrentPlayer.mockReturnValue(null);
      expect(wanted()).toBe(false);
    });
  });

  it.each([0, 3000])('is given up when the user goes back (%s ms after it)', async (ms) => {
    showStarting({ title: 'x', backdrop: null });
    fail();
    await pass(ms);
    const asked = trigger.mock.calls.length;
    location.hash = '#/home';
    await pass(1000);
    expect(pm.stop).toHaveBeenCalledWith(player);
    expect(startingInfo()).toBeNull();
    await pass(RETRY_WAIT_MS * 3);
    expect(trigger).toHaveBeenCalledTimes(asked);
    expect(screen.queryByRole('alertdialog')).toBeNull();
  });

  describe('is given up while the converted stream is loading, when jellyfin-web ignores a plain Stop,', () => {
    let changing: boolean | undefined;
    beforeEach(async () => {
      pm.stop.mockImplementation(() => (changing = player.isChangingStream));
      fail();
      await pass(3000);
      player.isChangingStream = true;
    });
    afterEach(() => pm.stop.mockReset());

    it('with that out of the way', async () => {
      state = converted;
      media.error = null;
      await pass(1000);
      location.hash = '#/home';
      await pass(1000);
      expect(pm.stop).toHaveBeenCalledTimes(1);
      expect(changing).toBe(false);
    });

    it('once it has loaded: jellyfin-web would load it after a Stop too', async () => {
      location.hash = '#/home';
      await pass(1000);
      expect(pm.stop).not.toHaveBeenCalled();
      state = converted;
      media.error = null;
      location.hash = '#/video'; // jellyfin-web opens its player for it
      await pass(1000);
      expect(pm.stop).toHaveBeenCalledTimes(1);
      expect(changing).toBe(false);
    });

    it("but not for long, if it doesn't load", async () => {
      location.hash = '#/home';
      await pass(50_000);
      expect(pm.stop).not.toHaveBeenCalled();
      await pass(15_000);
      expect(pm.stop).toHaveBeenCalledTimes(1);
    });

    it('not in a group joined meanwhile: it would be stopped for everyone', async () => {
      location.hash = '#/home';
      await pass(1000);
      pm.syncPlayEnabled = true;
      state = converted;
      media.error = null;
      await pass(3000);
      expect(pm.stop).not.toHaveBeenCalled();
    });

    it('however often the page changes meanwhile', async () => {
      for (const letter of 'abcdefghijklmnopqrst') history.pushState(null, '', `#/search?query=${letter}`);
      await pass(5000);
      expect(pm.stop).not.toHaveBeenCalled();
    });

    it('as soon as its address is set, not while jellyfin-web is still fetching what plays it', async () => {
      location.hash = '#/home';
      state = converted; // the failed stream is still on the <video>
      await pass(2000);
      expect(pm.stop).not.toHaveBeenCalled();
      media.error = null;
      video.dispatchEvent(new Event('loadstart'));
      expect(pm.stop).toHaveBeenCalledTimes(1);
      expect(changing).toBe(false);
    });

    it('once the player page is up, if that opened first: it goes back by itself only then', async () => {
      history.pushState(null, '', '#/home');
      state = converted;
      media.error = null;
      history.pushState(null, '', '#/video');
      expect(pm.stop).not.toHaveBeenCalled();
      await pass(1000);
      expect(pm.stop).toHaveBeenCalledTimes(1);
    });

    it('without that reaching the next title, which fails at once', async () => {
      location.hash = '#/home';
      await pass(1000);
      state = { ...direct, NowPlayingItem: { Id: 'item2' } };
      player.isChangingStream = false;
      fail();
      await pass(3000);
      expect(pm.stop).not.toHaveBeenCalled();
      expect(trigger).toHaveBeenCalledTimes(2);
    });

    it('unless another title has taken over', async () => {
      location.hash = '#/home';
      await pass(1000);
      state = { ...direct, NowPlayingItem: { Id: 'item2' } };
      media.error = null;
      await pass(5000);
      expect(pm.stop).not.toHaveBeenCalled();
    });
  });

  it('is given up when the user goes back after the converted stream failed in another way', async () => {
    fail();
    await pass(2000);
    state = converted;
    fail(2, '');
    await pass(1000);
    location.hash = '#/home';
    await pass(1000);
    expect(pm.stop).toHaveBeenCalledWith(player);
  });

  it('is given up when the user went back before the player got its name', async () => {
    pm.getCurrentPlayer.mockReturnValue(null);
    fail();
    location.hash = '#/home';
    pm.getCurrentPlayer.mockReturnValue(player);
    await pass(3000);
    expect(trigger).not.toHaveBeenCalled();
    expect(pm.stop).toHaveBeenCalledWith(player);
  });

  it('is given up when the user goes back after no other stream came: a late one would still play', async () => {
    fail();
    await pass(HANDED_WAIT_MS + 3000);
    expect(currentReport('item1')?.outcome).toBe('notRetried');
    history.pushState(null, '', '#/home');
    expect(pm.stop).toHaveBeenCalledWith(player);
    await pass(1000);
    expect(screen.queryByRole('alertdialog')).toBeNull();
  });

  it("isn't held up by a question to the server about the last title", async () => {
    state = converted;
    vi.spyOn(session, 'findOwnSession').mockReturnValue(new Promise(() => undefined));
    fail();
    await pass(2000);
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    fail();
    await pass(3000);
    expect(trigger).toHaveBeenCalledTimes(1);
  });

  it('is given up the moment the user goes back: the converted stream may be about to open the player', async () => {
    fail();
    await pass(2000);
    history.pushState(null, '', '#/home');
    expect(pm.stop).toHaveBeenCalledWith(player);
  });

  it("isn't given up at the cost of a title that has taken its place", async () => {
    fail();
    await pass(2000);
    state = { ...direct, NowPlayingItem: { Id: 'item2' } };
    media.error = null;
    history.pushState(null, '', '#/home');
    await pass(2000);
    expect(pm.stop).not.toHaveBeenCalled();
  });

  it("shows that jellyfin-web gave up at once, not that it's retrying", async () => {
    trigger.mockImplementation(() => handlers.get('playbackerror')!({}, 'MEDIA_DECODE_ERROR'));
    fail();
    await pass(2000);
    expect(currentReport('item1')?.outcome).toBe('gaveUp');
  });

  it("isn't given up when the player opens, or in a group", async () => {
    fail();
    location.hash = '#/video';
    await pass(2000);
    expect(trigger).toHaveBeenCalledTimes(1);
    pm.syncPlayEnabled = true;
    location.hash = '#/home';
    await pass(2000);
    expect(pm.stop).not.toHaveBeenCalled();
  });

  it.each<[string, () => void]>([
    ['jellyfin-web heard it itself', () => handlers.get('error')!({}, { type: 'MEDIA_DECODE_ERROR' })],
    ['another stream is on its way', () => (state = converted)],
    ['the video loads again', () => (media.error = null)],
    ['a group is watching', () => (pm.syncPlayEnabled = true)],
    ['Play was clicked again', () => showStarting({ title: 'x', backdrop: null })],
    ['the server may not convert it', () => (currentReport('item1')!.problems[0]!.stream.canConvert = false)],
  ])('is left alone when %s', async (_why, before) => {
    ownSession({ IsVideoDirect: false });
    await pass(1000);
    fail();
    before();
    await pass(RETRY_WAIT_MS * 2);
    expect(trigger).not.toHaveBeenCalled();
    clearStarting();
  });

  it.each([2, 4])("isn't handed over when it isn't the decoder's (MediaError %s)", async (code) => {
    fail(code, '');
    await pass(RETRY_WAIT_MS * 2);
    expect(trigger).not.toHaveBeenCalled();
  });

  it('never takes a stall for one', async () => {
    await pass(STALL_MS * 2);
    expect(currentReport('item1')?.problems[0]?.kind).toBe('stall');
    expect(trigger).not.toHaveBeenCalled();
  });

  it.each([
    [true, 1],
    [false, 0],
  ])(
    'counts a stream with only its sound converted as one to retry (video copied: %s)',
    async (copied, times) => {
      state = converted;
      const find = ownSession(undefined); // the server doesn't say at first
      fail();
      await pass(2000);
      expect(trigger).not.toHaveBeenCalled();
      const TranscodingInfo = { VideoCodec: 'hevc', IsVideoDirect: copied };
      // Whose it is has to be known.
      find.mockResolvedValue({ TranscodingInfo } as never);
      await pass(1000);
      expect(trigger).not.toHaveBeenCalled();
      find.mockResolvedValue({ NowPlayingItem: { Id: 'item1' }, TranscodingInfo } as never);
      await pass(2000);
      expect(trigger).toHaveBeenCalledTimes(times);
    },
  );

  it("isn't handed over when things move on while the server is asked", async () => {
    state = converted;
    let answer: (s: unknown) => void = () => undefined;
    vi.spyOn(session, 'findOwnSession').mockReturnValue(new Promise((r) => (answer = r)) as never);
    fail();
    await pass(2000);
    media.error = null;
    answer({ NowPlayingItem: { Id: 'item1' }, TranscodingInfo: { IsVideoDirect: true } });
    await pass(1000);
    expect(trigger).not.toHaveBeenCalled();
  });
});
