import { act, cleanup, render } from '@testing-library/preact';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createFakeClient } from '../../../test/fakeClient';
import { loadTrailer } from './lazyTrailer';

/** A module that hasn't loaded the trailer preview yet, whatever ran before. */
const freshModule = async () => {
  vi.resetModules();
  return import('./lazyTrailer');
};

const props = { trailerId: 't1', delaySeconds: 4, client: createFakeClient() };

describe('LazyTrailer', () => {
  afterEach(() => {
    cleanup();
    vi.doUnmock('./TrailerPreview');
    vi.resetModules();
  });

  it('releases the trailer while a title starts and restores it if playback fails', async () => {
    const fresh = await freshModule();
    const { showStarting, clearStarting } = await import('../../playback/starting');
    await fresh.loadTrailer();
    const { container } = render(<fresh.LazyTrailer {...props} />);
    expect(container).not.toBeEmptyDOMElement();
    act(() => showStarting({ title: 'Movie', backdrop: null }));
    expect(container).toBeEmptyDOMElement();
    act(clearStarting);
    expect(container).not.toBeEmptyDOMElement();
  });

  it("shows nothing until the preview's code is in, then the preview", async () => {
    const fresh = await freshModule();
    const { container } = render(<fresh.LazyTrailer {...props} class="lmn-details__trailer" />);
    expect(container).toBeEmptyDOMElement();

    // A fresh import of the preview's code: give it time under load (vi.waitFor defaults to 1 s).
    await vi.waitFor(() => expect(container.querySelector('.lmn-hero__trailer')).not.toBeNull(), {
      timeout: 10_000,
    });
    expect(container.querySelector('.lmn-hero__trailer')).toHaveClass('lmn-details__trailer');
  });

  it("shows no preview if the code can't load, and asks for it again next time", async () => {
    vi.doMock('./TrailerPreview', () => {
      throw new Error('Failed to fetch dynamically imported module');
    });
    const fresh = await freshModule();
    const { container } = render(<fresh.LazyTrailer {...props} />);
    await expect(fresh.loadTrailer()).rejects.toThrow();
    await Promise.resolve();
    expect(container).toBeEmptyDOMElement();

    // The file is back (the server restarted, the network returned): the next preview loads it.
    vi.doUnmock('./TrailerPreview');
    vi.doMock('./TrailerPreview', () => ({ TrailerPreview: () => <div data-testid="preview" /> }));
    await expect(fresh.loadTrailer()).resolves.toHaveProperty('TrailerPreview');
  });

  it("passes the page's Pause, Mute and other props through to the preview", async () => {
    vi.doMock('./TrailerPreview', () => ({
      TrailerPreview: (p: { paused?: boolean; muted?: boolean; allowTranscode?: boolean }) => (
        <div
          data-testid="preview"
          data-paused={String(p.paused)}
          data-muted={String(p.muted)}
          data-transcode={String(p.allowTranscode)}
        />
      ),
    }));
    const fresh = await freshModule();
    const { container, rerender } = render(
      <fresh.LazyTrailer {...props} paused={false} muted allowTranscode />,
    );
    await vi.waitFor(() => expect(container.querySelector('[data-testid="preview"]')).not.toBeNull());
    const preview = container.querySelector('[data-testid="preview"]')!;
    expect(preview).toHaveAttribute('data-paused', 'false');
    expect(preview).toHaveAttribute('data-muted', 'true');
    expect(preview).toHaveAttribute('data-transcode', 'true');

    rerender(<fresh.LazyTrailer {...props} paused muted={false} allowTranscode />);
    expect(preview).toHaveAttribute('data-paused', 'true');
    expect(preview).toHaveAttribute('data-muted', 'false');
  });

  it("plays the title's trailer from YouTube when it has no local one, from the same download", async () => {
    vi.doMock('./TrailerPreview', () => ({
      TrailerPreview: () => <div data-testid="local" />,
      OnlineTrailerPreview: (p: {
        youTubeId: string;
        embedBase?: string | null;
        delaySeconds: number;
        paused?: boolean;
      }) => (
        <div
          data-testid="youtube"
          data-id={p.youTubeId}
          data-base={String(p.embedBase)}
          data-delay={String(p.delaySeconds > 3.5 && p.delaySeconds <= 4)}
          data-paused={String(p.paused)}
        />
      ),
    }));
    const fresh = await freshModule();
    const client = createFakeClient();
    const { container, rerender } = render(
      <fresh.LazyTrailer
        youTubeId="dQw4w9WgXcQ"
        embedBase="http://localhost:5055"
        delaySeconds={4}
        client={client}
        paused
      />,
    );
    await vi.waitFor(() => expect(container.querySelector('[data-testid="youtube"]')).not.toBeNull());
    const preview = container.querySelector('[data-testid="youtube"]')!;
    expect(preview).toHaveAttribute('data-id', 'dQw4w9WgXcQ');
    expect(preview).toHaveAttribute('data-base', 'http://localhost:5055');
    expect(preview).toHaveAttribute('data-delay', 'true');
    expect(preview).toHaveAttribute('data-paused', 'true');
    expect(container.querySelector('[data-testid="local"]')).toBeNull();

    // A local trailer always wins; with neither there is nothing to play.
    rerender(<fresh.LazyTrailer trailerId="t1" youTubeId="dQw4w9WgXcQ" delaySeconds={4} client={client} />);
    expect(container.querySelector('[data-testid="local"]')).not.toBeNull();
    expect(container.querySelector('[data-testid="youtube"]')).toBeNull();
    rerender(<fresh.LazyTrailer trailerId={null} youTubeId={null} delaySeconds={4} client={client} />);
    expect(container).toBeEmptyDOMElement();
  });

  it("hands a trailer online (IMDb's, else YouTube's) to OnlineTrailerPreview, and a local one to TrailerPreview", async () => {
    vi.doMock('./TrailerPreview', () => ({
      TrailerPreview: (p: { trailerId?: string | null }) => (
        <div data-testid="video" data-id={String(p.trailerId)} />
      ),
      // OnlineTrailerPreview's own tests show it plays IMDb's before YouTube's.
      OnlineTrailerPreview: (p: { imdbUrl?: string | null; youTubeId?: string | null }) => (
        <div data-testid="online" data-imdb={String(p.imdbUrl)} data-youtube={String(p.youTubeId)} />
      ),
    }));
    const fresh = await freshModule();
    const client = createFakeClient();
    const url = 'https://imdb-video.media-imdb.com/vi1/a.mp4';
    const { container, rerender } = render(
      <fresh.LazyTrailer imdbUrl={url} youTubeId="dQw4w9WgXcQ" delaySeconds={4} client={client} />,
    );
    await vi.waitFor(() => expect(container.querySelector('[data-testid="online"]')).not.toBeNull());
    expect(container.querySelector('[data-testid="online"]')).toHaveAttribute('data-imdb', url);
    expect(container.querySelector('[data-testid="video"]')).toBeNull();

    // A local trailer wins over IMDb's.
    rerender(<fresh.LazyTrailer trailerId="t1" imdbUrl={url} delaySeconds={4} client={client} />);
    expect(container.querySelector('[data-testid="video"]')).toHaveAttribute('data-id', 't1');
    expect(container.querySelector('[data-testid="online"]')).toBeNull();
  });

  it('offers Play when a paused preview remounts before it can report a frame', async () => {
    const fresh = await freshModule();
    await fresh.loadTrailer();
    const state = {
      playing: false,
      muted: true,
      paused: true,
      volume: 50,
      setMuted: vi.fn(),
      setVolume: vi.fn(),
      setPlaying: vi.fn(),
      setPaused: vi.fn(),
    };
    const view = render(<fresh.LazyTrailerControls state={state} />);
    view.getByRole('button', { name: 'Play trailer' }).click();
    expect(state.setPaused).toHaveBeenCalledWith(false);
  });

  it('counts the delay from when the preview was asked for, the download included', async () => {
    // The code takes 1 s to arrive.
    const actual = await vi.importActual<typeof import('./TrailerPreview')>('./TrailerPreview');
    vi.doMock('./TrailerPreview', () => new Promise((resolve) => setTimeout(() => resolve(actual), 1000)));
    const fresh = await freshModule();
    vi.useFakeTimers();
    vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined); // jsdom has no media playback
    try {
      const start = Date.now();
      render(<fresh.LazyTrailer {...props} delaySeconds={4} />);
      /** Runs the clock to `ms` after the render, in steps: effects that an act() schedules run as it ends. */
      const runTo = async (ms: number) => {
        while (Date.now() - start < ms) {
          await act(async () => {
            await vi.advanceTimersByTimeAsync(Math.min(100, ms - (Date.now() - start)));
          });
        }
      };

      const play = vi.mocked(HTMLMediaElement.prototype.play);
      // Played a quarter of a second before the delay is up (so it shows as it ends): about 4 s in, not 5.
      await runTo(3600);
      expect(play).not.toHaveBeenCalled();
      await runTo(4000);
      expect(play).toHaveBeenCalledTimes(1);
    } finally {
      cleanup(); // while timers are still fake (see TrailerPreview.test)
      vi.clearAllTimers();
      vi.useRealTimers();
      vi.restoreAllMocks();
    }
  });

  it('loads the code once, however often it is asked for', async () => {
    expect(loadTrailer()).toBe(loadTrailer());
    expect(typeof (await loadTrailer()).TrailerPreview).toBe('function');
    expect(typeof (await loadTrailer()).YouTubePreview).toBe('function');
    expect(typeof (await loadTrailer()).OnlineTrailerPreview).toBe('function');
    expect(typeof (await loadTrailer()).TrailerControls).toBe('function');
    expect(typeof (await loadTrailer()).MuteButton).toBe('function');
  });

  it("renders the banner's Mute button only once the trailer's code is in", async () => {
    const { LazyMuteButton, loadTrailer: load } = await freshModule();
    const { container, rerender } = render(
      <LazyMuteButton volume={100} setVolume={vi.fn()} muted onChange={vi.fn()} />,
    );
    expect(container.innerHTML).toBe('');

    await load();
    rerender(<LazyMuteButton volume={100} setVolume={vi.fn()} muted onChange={vi.fn()} />);
    expect(container.querySelector('button')).toHaveAccessibleName('Unmute trailer');
    cleanup();
  });
});
