import { fireEvent, render, screen, waitFor } from '@testing-library/preact';
import { describe, expect, it, vi } from 'vitest';
import type { AdminApi, LumenConfig, OptimizePreviewStatus, Option } from './adminApi';
import { OptimizeSummary } from './OptimizeSummary';

const MOVIES = 'aaaaaaaa000000000000000000000001';
const SHOWS = 'bbbbbbbb000000000000000000000002';
const GB = 1_000_000_000;

const saved = (overrides: Partial<LumenConfig> = {}): LumenConfig =>
  ({ OptimizeEnabled: false, OptimizeCodec: 'hevc', ...overrides }) as LumenConfig;

const ready = (files: number, size = 0, estimated = 0, codec = 'hevc'): OptimizePreviewStatus => ({
  State: 'Ready',
  Error: null,
  Preview: {
    Codec: codec,
    ComputedAt: '2026-12-01T10:00:00Z',
    Candidates: { Files: files, Size: size, EstimatedSize: estimated },
    Skipped: [],
    Libraries: [],
    Biggest: [],
  },
});

const LIBRARIES: Option[] = [
  { id: 'AAAAAAAA-0000-0000-0000-000000000001', name: 'Movies' },
  { id: SHOWS, name: 'Shows' },
];

function show(
  config: LumenConfig,
  answer: () => Promise<OptimizePreviewStatus>,
  props: { libraries?: Option[]; librariesFailed?: boolean; active?: boolean } = {},
) {
  const getOptimizePreview = vi.fn(answer);
  const onOpen = vi.fn();
  const api = { getOptimizePreview } as unknown as AdminApi;
  const element = (more: typeof props = {}) => (
    <OptimizeSummary
      api={api}
      saved={config}
      libraries={LIBRARIES}
      onOpen={onOpen}
      pollMs={5}
      {...props}
      {...more}
    />
  );
  const view = render(element());
  return { getOptimizePreview, onOpen, ...view, set: (more: typeof props) => view.rerender(element(more)) };
}

describe('OptimizeSummary', () => {
  it('says the optimizer is off and what every library would save, and opens the Optimize tab', async () => {
    const { getOptimizePreview, onOpen } = show(saved(), async () => ready(12, 3 * GB, 2 * GB));

    const card = screen.getByRole('group', { name: 'Optimize' });
    await waitFor(() => expect(card).toHaveTextContent(/About 1\sGB\s+to save from 12 files/));
    expect(card).not.toHaveTextContent('in the libraries turned on');
    expect(card).toHaveTextContent('The optimizer is off.');
    expect(getOptimizePreview).toHaveBeenCalledWith('hevc', [], 'standard', { hd: 8, uhd: 16 });

    fireEvent.click(screen.getByRole('button', { name: 'Open Optimize' }));
    expect(onOpen).toHaveBeenCalledTimes(1);
  });

  it('asks for the saved format, quality, data rates and libraries, and says the estimate is for those', async () => {
    const { getOptimizePreview } = show(
      saved({
        OptimizeEnabled: true,
        OptimizeCodec: 'h264',
        OptimizeQuality: 'highest',
        OptimizeHdMbps: 12,
        OptimizeUhdMbps: 25,
        OptimizeLibraries: [MOVIES, SHOWS],
      }),
      async () => ready(4, 8 * GB, 5 * GB, 'h264'),
    );

    const card = screen.getByRole('group', { name: 'Optimize' });
    await waitFor(() =>
      expect(card).toHaveTextContent(/About 3\sGB\s+to save from 4 files in the libraries turned on/),
    );
    expect(card).toHaveTextContent('The optimizer is on for 2 libraries.');
    expect(getOptimizePreview).toHaveBeenCalledWith('h264', [MOVIES, SHOWS], 'highest', { hd: 12, uhd: 25 });
  });

  it('counts one library as one', async () => {
    show(saved({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES] }), async () => ready(1, 2 * GB, GB));
    expect(await screen.findByText('The optimizer is on for 1 library.')).toBeInTheDocument();
  });

  it('says so when there is nothing to optimize', async () => {
    show(saved(), async () => ready(0));
    expect(await screen.findByText('Nothing to optimize right now.')).toBeInTheDocument();
    expect(screen.queryByText(/About/)).toBeNull();
  });

  it('says nothing is left in the libraries turned on, when it is only those that were asked about', async () => {
    show(saved({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES] }), async () => ready(0));
    expect(
      await screen.findByText('Nothing to optimize right now in the libraries turned on.'),
    ).toBeInTheDocument();
  });

  it('waits for a scan under way, asking again until the numbers are in', async () => {
    let calls = 0;
    const { getOptimizePreview } = show(saved(), async () =>
      ++calls < 3 ? { State: 'Computing', Preview: null, Error: null } : ready(2, 4 * GB, 3 * GB),
    );

    expect(await screen.findByText('Working out what could be saved…')).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByRole('group', { name: 'Optimize' })).toHaveTextContent(/About 1\sGB/),
    );
    expect(getOptimizePreview).toHaveBeenCalledTimes(3);
    expect(screen.queryByText('Working out what could be saved…')).toBeNull();
  });

  it('asks again when its tab is shown again, since a run elsewhere changes what is left', async () => {
    let left = 12;
    const { getOptimizePreview, set } = show(saved(), async () => ready(left, left * GB, 0));
    const card = screen.getByRole('group', { name: 'Optimize' });
    await waitFor(() => expect(card).toHaveTextContent(/About 12\sGB\s+to save from 12 files/));

    // Off to the Optimize tab, where a run finishes two files.
    set({ active: false });
    left = 10;
    await new Promise((r) => setTimeout(r, 20));
    expect(getOptimizePreview).toHaveBeenCalledTimes(1);

    set({ active: true });
    await waitFor(() => expect(card).toHaveTextContent(/About 10\sGB\s+to save from 10 files/));
    expect(getOptimizePreview).toHaveBeenCalledTimes(2);
  });

  it('asks nothing while its tab is hidden, even with a scan under way', async () => {
    const { getOptimizePreview, set } = show(saved(), async () => ({
      State: 'Computing',
      Preview: null,
      Error: null,
    }));
    await waitFor(() => expect(getOptimizePreview.mock.calls.length).toBeGreaterThan(1));

    set({ active: false });
    await new Promise((r) => setTimeout(r, 20));
    const asked = getOptimizePreview.mock.calls.length;
    await new Promise((r) => setTimeout(r, 40));
    expect(getOptimizePreview).toHaveBeenCalledTimes(asked);
  });

  it('tries again on coming back after a request that failed', async () => {
    let fail = true;
    const { set } = show(saved(), () =>
      fail ? Promise.reject(new Error('x')) : Promise.resolve(ready(3, 5 * GB, 4 * GB)),
    );
    await waitFor(() => expect(screen.queryByText('Working out what could be saved…')).toBeNull());
    expect(screen.queryByText(/About/)).toBeNull();

    fail = false;
    set({ active: false });
    set({ active: true });
    expect(await screen.findByText(/About 1\sGB/)).toBeInTheDocument();
  });

  it('stops waiting when the scan was stopped without numbers', async () => {
    const { getOptimizePreview } = show(saved(), async () => ({
      State: 'Ready',
      Preview: null,
      Error: null,
    }));
    await waitFor(() => expect(getOptimizePreview).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByText('Working out what could be saved…')).toBeNull());
    expect(screen.getByRole('group', { name: 'Optimize' }).querySelector('[aria-busy]')).toBeNull();
    expect(screen.queryByText(/About/)).toBeNull();
    expect(screen.getByRole('button', { name: 'Open Optimize' })).toBeEnabled();
  });

  it('doesn’t promise freed space when optimized files go in another folder', async () => {
    show(
      saved({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES], OptimizeLocation: 'folder' }),
      async () => ready(4, 8 * GB, 5 * GB),
    );
    const card = screen.getByRole('group', { name: 'Optimize' });
    await waitFor(() => expect(card).toHaveTextContent(/About 3\sGB\s+smaller from 4 files/));
    expect(card).not.toHaveTextContent('to save');
    expect(card).toHaveTextContent('no space is freed until you switch to the new ones yourself');
  });

  it('says nothing is optimized while where files go isn’t a choice it knows', async () => {
    show(saved({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES], OptimizeLocation: 'moon' }), async () =>
      ready(1, 2 * GB, GB),
    );
    expect(await screen.findByText(/where optimized files go isn’t one Lumen knows/)).toBeInTheDocument();
  });

  it('counts only chosen libraries that are still in Jellyfin', async () => {
    const gone = 'dddddddd000000000000000000000009';
    const { set } = show(saved({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES, gone] }), async () =>
      ready(1, 2 * GB, GB),
    );
    expect(await screen.findByText('The optimizer is on for 1 library.')).toBeInTheDocument();

    set({ libraries: [] });
    expect(
      screen.getByText(
        'The optimizer is on, but no library turned on for it is in Jellyfin any more, so nothing is optimized.',
      ),
    ).toBeInTheDocument();

    // Not knowing which libraries exist isn't knowing that none do.
    set({ libraries: [], librariesFailed: true });
    expect(screen.getByText('The optimizer is on for 2 libraries.')).toBeInTheDocument();
  });

  it.each([
    ['the request fails', () => Promise.reject(new Error('x'))],
    [
      'the scan failed',
      async (): Promise<OptimizePreviewStatus> => ({ State: 'Failed', Preview: null, Error: 'x' }),
    ],
  ])('gives no number when %s, and still leads to the Optimize tab', async (_name, answer) => {
    const { getOptimizePreview } = show(saved(), answer);

    await waitFor(() => expect(getOptimizePreview).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByText('Working out what could be saved…')).toBeNull());
    expect(screen.queryByText(/About/)).toBeNull();
    expect(screen.getByText('The optimizer is off.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Open Optimize' })).toBeEnabled();
  });
});
