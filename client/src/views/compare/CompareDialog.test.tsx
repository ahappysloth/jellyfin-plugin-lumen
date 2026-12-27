import { act, fireEvent, screen, waitFor } from '@testing-library/preact';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createFakeClient } from '../../../test/fakeClient';
import type { Comparison } from './compareApi';
import { openCompareDialog } from './CompareDialog';

const GB = 1_000_000_000;
const heat: Comparison = {
  Id: 'job1',
  Name: 'Heat (1995)',
  Seconds: 10_220,
  ClipSeconds: 20,
  OriginalSize: 42 * GB,
  OptimizedSize: 24 * GB,
  OriginalCodec: 'h264',
  OptimizedCodec: 'hevc',
  Width: 1920,
  Height: 800,
  Detail: false,
};

const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status });
const film = (): Response => new Response('film', { status: 200, headers: { 'Content-Type': 'video/mp4' } });

describe('Compare with original', () => {
  let answers: ((url: URL) => Response | Promise<Response>)[];
  let pair: () => Response;
  const asked: { url: URL; init: RequestInit }[] = [];
  const clips = () => asked.filter((r) => r.url.pathname.endsWith('/Clip'));
  const from = document.createElement('button');

  beforeEach(() => {
    asked.length = 0;
    answers = [];
    pair = () => json(heat);
    let made = 0;
    URL.createObjectURL = vi.fn(() => `blob:${++made}`);
    URL.revokeObjectURL = vi.fn();
    vi.stubGlobal('fetch', (address: string, init: RequestInit) => {
      const url = new URL(address);
      asked.push({ url, init });
      if (url.pathname.endsWith('/Compare')) return Promise.resolve(pair());
      return Promise.resolve((answers.shift() ?? film)(url));
    });
    vi.spyOn(HTMLMediaElement.prototype, 'play').mockResolvedValue(undefined);
    vi.spyOn(HTMLMediaElement.prototype, 'pause').mockReturnValue(undefined);
    document.body.appendChild(from);
    from.focus();
  });
  afterEach(() => {
    fireEvent.keyDown(document.body, { key: 'Escape' });
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    from.remove();
  });

  const open = (): void => void act(() => openCompareDialog(createFakeClient(), 'job1', from));
  const video = () => document.querySelector('video');
  const button = (name: string | RegExp) => screen.getByRole('button', { name });

  it('plays a piece of both from a quarter in, starting with the original, and switches between them', async () => {
    open();
    await waitFor(() => expect(video()).toBeTruthy());

    expect(asked[0]!.url.pathname).toBe('/Lumen/Admin/Optimize/Results/job1/Compare');
    expect(asked[0]!.init.headers).toEqual({ Authorization: 'MediaBrowser Token="token1"' });
    expect(clips().map((r) => r.url.search)).toEqual(['?at=2550&detail=false']);
    expect(video()!.src).toBe('blob:1');
    expect(video()!.classList.contains('is-optimized')).toBe(false);
    const original = button('Original 42 GB · H.264');
    const optimized = button('Optimized 24 GB · HEVC');
    expect(original).toHaveAttribute('aria-pressed', 'true');

    fireEvent.click(optimized);
    expect(video()!.classList.contains('is-optimized')).toBe(true);
    expect(optimized).toHaveAttribute('aria-pressed', 'true');
    expect(original).toHaveAttribute('aria-pressed', 'false');

    // The picture switches back, on the same video: nothing is asked for again.
    fireEvent.click(document.querySelector('.lmn-compare__frame')!);
    expect(video()!.classList.contains('is-optimized')).toBe(false);
    expect(clips()).toHaveLength(1);
    // Nothing wider than 1080p has a full detail to show.
    expect(screen.queryByRole('button', { name: 'Full detail' })).toBeNull();
  });

  it('says how far the clip has got, asking until it is there', async () => {
    let finish: (response: Response) => void = () => undefined;
    answers = [() => json({ Percent: 41.6 }, 202), () => new Promise((resolve) => (finish = resolve))];
    open();

    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Making the clip… 42%'));
    expect(video()).toBeNull();
    finish(film());
    await waitFor(() => expect(video()).toBeTruthy());
    expect(screen.getByRole('status')).toHaveTextContent('');
    expect(clips()).toHaveLength(2);
  });

  it('asks for another moment once the slider rests, and stops the one before', async () => {
    answers = [() => new Promise(() => undefined)];
    open();
    const slider = (await screen.findByRole('slider', { name: 'Where in the film' })) as HTMLInputElement;
    await waitFor(() => expect(clips()).toHaveLength(1));
    expect(slider.max).toBe('10200');

    for (const value of ['3000', '4000', '5000']) fireEvent.input(slider, { target: { value } });
    expect(slider).toHaveAttribute('aria-valuetext', '1:23:20');
    expect(clips()).toHaveLength(1);
    await waitFor(() => expect(clips()).toHaveLength(2));

    expect(clips()[0]!.init.signal!.aborted).toBe(true);
    expect(clips()[1]!.url.searchParams.get('at')).toBe('5000');
    await waitFor(() => expect(video()!.src).toBe('blob:1'));
    fireEvent.input(slider, { target: { value: '6000' } });
    // The clip on screen stays until the next one is there, and is then let go.
    await waitFor(() => expect(video()!.src).toBe('blob:2'));
    await waitFor(() => expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:1'));
  });

  it('takes the picture away when the next one fails: it is not what the slider says', async () => {
    open();
    await waitFor(() => expect(video()).toBeTruthy());
    answers = [() => json({ Errors: ['Try another moment.'] }, 409)];
    fireEvent.input(screen.getByRole('slider'), { target: { value: '3000' } });

    expect(await screen.findByRole('alert')).toHaveTextContent('Try another moment.');
    expect(video()).toBeNull();
    await waitFor(() => expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:1'));
  });

  it('offers the middle of a 4K picture at its real size', async () => {
    pair = () => json({ ...heat, Width: 3840, Height: 1600, Detail: true });
    open();
    await waitFor(() => expect(video()).toBeTruthy());

    fireEvent.click(button('Full detail'));

    await waitFor(() => expect(clips()).toHaveLength(2));
    expect(clips()[1]!.url.search).toBe('?at=2550&detail=true');
    expect(button('Full detail')).toHaveAttribute('aria-pressed', 'true');
  });

  it('says why there is nothing to compare, and tries again when asked', async () => {
    pair = () => json({ Errors: ['Lumen can’t find the original.'] }, 409);
    open();
    expect(await screen.findByRole('alert')).toHaveTextContent('Lumen can’t find the original.');

    pair = () => json(heat);
    answers = [() => new Response('', { status: 500 })];
    fireEvent.click(button('Try again'));
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Jellyfin didn’t answer.'));
    expect(document.querySelector('.lmn-compare__panel')!.contains(document.activeElement)).toBe(true);

    fireEvent.click(button('Try again'));
    await waitFor(() => expect(video()).toBeTruthy());
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it.each(['Escape', 'button', 'outside', 'navigation'])(
    'closes on %s, and tells the server to stop',
    async (how) => {
      answers = [() => new Promise(() => undefined)];
      open();
      await waitFor(() => expect(clips()).toHaveLength(1));
      const outside = vi.fn();
      window.addEventListener('keydown', outside);

      if (how === 'Escape') fireEvent.keyDown(document.body, { key: 'Escape' });
      else if (how === 'button') fireEvent.click(button('Close'));
      else if (how === 'outside') fireEvent.pointerDown(document.querySelector('.lmn-compare')!);
      else act(() => window.history.pushState(null, '', '#/elsewhere'));

      window.removeEventListener('keydown', outside);
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(clips()[0]!.init.signal!.aborted).toBe(true);
      expect(document.activeElement).toBe(from);
      // jellyfin-web would go back a page.
      expect(outside).not.toHaveBeenCalled();
    },
  );

  it('keeps Tab inside, and shows whether it is playing', async () => {
    open();
    await waitFor(() => expect(video()).toBeTruthy());
    const close = button('Close');
    const slider = screen.getByRole('slider');
    expect(document.activeElement).toBe(close);
    fireEvent.keyDown(close, { key: 'Tab', shiftKey: true });
    expect(document.activeElement).toBe(slider);
    fireEvent.keyDown(slider, { key: 'Tab' });
    expect(document.activeElement).toBe(close);
    // Where a click on the picture leaves it.
    const panel = screen.getByRole('dialog');
    panel.focus();
    expect(document.activeElement).toBe(panel);
    fireEvent.keyDown(panel, { key: 'Tab', shiftKey: true });
    expect(document.activeElement).toBe(slider);

    fireEvent.pause(video()!);
    fireEvent.click(button('Play'));
    expect(HTMLMediaElement.prototype.play).toHaveBeenCalled();
    fireEvent.play(video()!);
    expect(button('Pause')).toBeTruthy();
  });
});
