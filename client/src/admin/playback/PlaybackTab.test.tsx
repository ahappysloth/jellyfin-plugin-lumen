import { fireEvent, render, screen, waitFor, within } from '@testing-library/preact';
import { describe, expect, it, vi } from 'vitest';
import type { AdminApi } from '../adminApi';
import { advice, clock, patterns, type PlaybackFailure, type PlaybackProblem } from './playbackModel';
import { PlaybackTab } from './PlaybackTab';

const failure = (over: Partial<PlaybackFailure> = {}): PlaybackFailure => ({
  Kind: 'decoder',
  Code: 'PIPELINE_ERROR_DECODE',
  Position: 0,
  AtStart: true,
  Count: 1,
  Method: 'DirectPlay',
  Container: 'mkv',
  Video: 'hevc 10-bit HDR10 3840x2160',
  Audio: 'eac3 6 ch',
  Claimed: true,
  CanConvert: true,
  ...over,
});
let id = 0;
const problem = (over: Partial<PlaybackProblem> = {}): PlaybackProblem => ({
  Id: `p${++id}`,
  User: 'alice',
  ItemId: 'item1',
  Title: 'Dune (2021)',
  Device: 'Chrome 143, Windows',
  At: '2026-12-23T20:00:00Z',
  Outcome: 'notRetried',
  Failures: [failure()],
  ...over,
});
const show = (
  problems: PlaybackProblem[],
  copy = vi.fn<(text: string) => Promise<boolean>>(async () => true),
  confirm = () => true,
) => {
  const api = {
    getPlaybackProblems: vi.fn(async () => problems),
    clearPlaybackProblems: vi.fn(async () => undefined),
  };
  render(<PlaybackTab api={api as unknown as AdminApi} confirm={confirm} copy={copy} />);
  return { api, copy };
};

describe('PlaybackTab', () => {
  it('says who, what, where, why and what to try', async () => {
    show([problem()]);
    const row = (await screen.findByText('Dune (2021)')).closest('li')!;
    expect(row).toHaveTextContent('alice, Chrome 143, Windows');
    expect(row).toHaveTextContent("The device's decoder failed (PIPELINE_ERROR_DECODE)");
    expect(row).toHaveTextContent('DirectPlay: mkv / hevc 10-bit HDR10 3840x2160 / eac3 6 ch');
    expect(row).toHaveTextContent('Did not play: no other stream was tried');
    expect(row).toHaveTextContent('The device says it plays hevc, but its decoder failed.');
    expect(within(row).getByText('0:00 (before the first frame)')).toBeInTheDocument();
  });

  it('gives no advice for a problem that fixed itself', async () => {
    show([problem({ Outcome: 'recovered', Now: 'Transcode, av1 (converted, nvenc)' })]);
    expect(
      await screen.findByText('Fixed itself: another stream played (Transcode, av1 (converted, nvenc))'),
    ).toBeInTheDocument();
    expect(screen.queryByText('What to try')).toBeNull();
  });

  it('copies a report without users or titles', async () => {
    const { copy } = show([problem()]);
    await screen.findByText('Dune (2021)');
    fireEvent.click(screen.getByRole('button', { name: 'Copy report' }));
    await waitFor(() => expect(copy).toHaveBeenCalled());
    const text = copy.mock.calls[0]![0];
    expect(text).toContain('PIPELINE_ERROR_DECODE');
    expect(text).not.toMatch(/alice|Dune|item1/);
  });

  it('clears the list once confirmed', async () => {
    const { api } = show([problem()]);
    await screen.findByText('Dune (2021)');
    fireEvent.click(screen.getByRole('button', { name: 'Clear' }));
    expect(await screen.findByText('No playback problems reported.')).toBeInTheDocument();
    expect(api.clearPlaybackProblems).toHaveBeenCalled();
  });

  it('says when the list could not be loaded', async () => {
    const api = { getPlaybackProblems: () => Promise.reject(new Error('x')) } as unknown as AdminApi;
    render(<PlaybackTab api={api} confirm={() => true} />);
    expect(await screen.findByText("Couldn't load the playback problems.")).toBeInTheDocument();
  });

  it('shows a long list in steps', async () => {
    show(Array.from({ length: 25 }, () => problem()));
    expect(await screen.findAllByText('Dune (2021)')).toHaveLength(20);
    fireEvent.click(screen.getByRole('button', { name: 'Show more' }));
    expect(screen.getAllByText('Dune (2021)')).toHaveLength(25);
  });
});

describe('playback model', () => {
  it('finds what keeps happening, whatever the browser version', () => {
    expect(
      patterns([
        problem(),
        problem({ Device: 'Chrome 144, Windows', Title: 'Heat (1995)' }),
        problem({ Device: 'Safari 26, Mac OS' }),
      ]),
    ).toMatchObject([
      { text: "The device's decoder failed · hevc · DirectPlay · Chrome, Windows", count: 2, titles: 2 },
    ]);
  });

  it('never calls a stall a decoder failure', () => {
    expect(advice(failure({ Kind: 'stall', Method: 'Transcode' }))).toContain('convert too slowly');
    expect(advice(failure({ Kind: 'stall' }))).toContain('Could be');
  });

  it('writes positions past an hour', () => {
    expect([clock(5), clock(605), clock(3725)]).toEqual(['0:05', '10:05', '1:02:05']);
  });
});
