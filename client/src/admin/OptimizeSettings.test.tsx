import { fireEvent, render, screen, waitFor, within } from '@testing-library/preact';
import { useState } from 'preact/hooks';
import { describe, expect, it, vi } from 'vitest';
import type {
  AdminApi,
  LumenConfig,
  OptimizePreview,
  OptimizePreviewStatus,
  OptimizeResult,
  OptimizeStatus,
  Option,
} from './adminApi';
import { formatDateTime } from '../util/locale';
import { optimizeDirty, optimizeSettings, OptimizeSettings, skipLabel } from './OptimizeSettings';

/** Library ids as Jellyfin writes them: the page takes nothing else for one. */
const MOVIES = 'aaaaaaaa000000000000000000000001';
const SHOWS = 'bbbbbbbb000000000000000000000002';
const MUSIC = 'cccccccc000000000000000000000003';
const DASHED_MOVIES = 'AAAAAAAA-0000-0000-0000-000000000001';

const GB = 1_000_000_000;

function config(overrides: Partial<LumenConfig> = {}): LumenConfig {
  return {
    SchemaVersion: 1,
    ConfigVersion: 4,
    Enabled: true,
    HomeTakeover: true,
    DetailsTakeover: true,
    LibraryTakeover: true,
    StyleStockPages: true,
    StyleVideoPlayer: true,
    AccentColor: '#f5a524',
    HeroSource: 'RecentlyAdded',
    HeroCollectionId: null,
    HeroCount: 5,
    HeroIntervalSeconds: 8,
    TrailerPreview: true,
    TrailerDelaySeconds: 4,
    HeroWaitForTrailer: false,
    Sections: [],
    OptimizeEnabled: false,
    OptimizeCodec: 'hevc',
    OptimizeEncoder: 'auto',
    OptimizeQuality: 'standard',
    OptimizeOriginalsDays: 0,
    OptimizeLocation: 'library',
    OptimizeFolder: null,
    ...overrides,
  };
}

function preview(overrides: Partial<OptimizePreview> = {}): OptimizePreview {
  return {
    Codec: 'hevc',
    ComputedAt: '2026-12-01T10:00:00Z',
    Candidates: { Files: 120, Size: 900 * GB, EstimatedSize: 540 * GB },
    Skipped: [
      { Reason: 'AlreadyEfficient', Files: 300, Size: 800 * GB },
      { Reason: 'Hdr', Files: 12, Size: 400 * GB },
      { Reason: 'TooSmall', Files: 40, Size: 3 * GB },
    ],
    Libraries: [
      { Id: MOVIES, Name: 'Movies', Candidates: { Files: 80, Size: 700 * GB, EstimatedSize: 420 * GB } },
      { Id: SHOWS, Name: 'Shows', Candidates: { Files: 40, Size: 200 * GB, EstimatedSize: 120 * GB } },
    ],
    Biggest: [
      {
        Id: 'heat',
        Name: 'Heat (1995)',
        Size: 42 * GB,
        EstimatedSize: 25.2 * GB,
        Codec: 'H264',
        CodecName: 'h264',
        Resolution: '1080p',
        Bitrate: 33_000_000,
      },
    ],
    ...overrides,
  };
}

const ready = (p: OptimizePreview = preview()): OptimizePreviewStatus => ({
  State: 'Ready',
  Preview: p,
  Error: null,
});

function totals(overrides: Partial<OptimizeStatus['Totals']> = {}): OptimizeStatus['Totals'] {
  return {
    Files: 0,
    Saved: 0,
    Before: 0,
    After: 0,
    OriginalsKept: 0,
    OriginalsSize: 0,
    Copies: 0,
    CopiesSize: 0,
    Undoable: 0,
    Interrupted: 0,
    Retryable: 0,
    OriginalsSet: '',
    ...overrides,
  };
}

function status(overrides: Partial<OptimizeStatus> = {}): OptimizeStatus {
  return {
    Running: false,
    Paused: false,
    Current: null,
    Percent: null,
    Done: 0,
    Total: 0,
    Message: null,
    Totals: totals(),
    Recent: [],
    // The same scan as the preview's.
    ScannedAt: '2026-12-01T10:00:00Z',
    ...overrides,
  };
}

function result(overrides: Partial<OptimizeResult> = {}): OptimizeResult {
  return {
    Id: 'r1',
    ItemId: 'heat',
    Name: 'Heat (1995)',
    State: 'Done',
    SourceSize: 42 * GB,
    OptimizedSize: 24 * GB,
    Reason: null,
    At: '2026-12-02T03:00:00Z',
    CanUndo: true,
    OriginalKept: true,
    Retry: false,
    CanRetry: false,
    // A file of its own, unless the test says otherwise.
    File: overrides.Id ?? 'r1',
    Tries: 1,
    ...overrides,
  };
}

type OptimizeApi = Pick<
  AdminApi,
  | 'getOptimizePreview'
  | 'getOptimizeStatus'
  | 'startOptimize'
  | 'stopOptimize'
  | 'undoOptimize'
  | 'compareOptimized'
  | 'retryOptimize'
  | 'redoOptimize'
  | 'deleteOptimizeOriginals'
  | 'holdReplacedOriginals'
  | 'keepHeldOriginals'
>;

function fakeApi(overrides: Partial<OptimizeApi> = {}) {
  const api = {
    getOptimizePreview: vi.fn<AdminApi['getOptimizePreview']>(async () => ready()),
    getOptimizeStatus: vi.fn(async () => status()),
    startOptimize: vi.fn(async () => ({ ok: true as const, status: status({ Running: true }) })),
    stopOptimize: vi.fn(async () => ({ ok: true as const, status: status() })),
    undoOptimize: vi.fn<AdminApi['undoOptimize']>(async () => ({ ok: true as const, status: status() })),
    compareOptimized: vi.fn<AdminApi['compareOptimized']>(),
    retryOptimize: vi.fn<AdminApi['retryOptimize']>(async () => ({ ok: true as const, status: status() })),
    redoOptimize: vi.fn<AdminApi['redoOptimize']>(async () => ({ ok: true as const, status: status() })),
    deleteOptimizeOriginals: vi.fn<AdminApi['deleteOptimizeOriginals']>(async () => ({
      Deleted: 0,
      Freed: 0,
      Problems: [],
    })),
    holdReplacedOriginals: vi.fn<AdminApi['holdReplacedOriginals']>(async () => ({
      Deleted: 0,
      Freed: 0,
      Problems: [],
    })),
    keepHeldOriginals: vi.fn<AdminApi['keepHeldOriginals']>(async () => ({
      ok: true as const,
      status: status(),
    })),
    ...overrides,
  };
  return api as typeof api & AdminApi;
}

/** Holds the configuration as the settings page does, so a control's change shows. */
function Page({
  api,
  initial = config(),
  saved,
  libraries,
  librariesFailed,
  confirm = () => true,
  onUpdate,
  startWatchMs,
}: {
  api: AdminApi;
  initial?: LumenConfig;
  saved?: LumenConfig | null;
  libraries?: Option[];
  librariesFailed?: boolean;
  confirm?: (message: string) => boolean;
  onUpdate?: (patch: Partial<LumenConfig>) => void;
  startWatchMs?: number;
}) {
  const [current, setCurrent] = useState(initial);
  return (
    <OptimizeSettings
      api={api}
      config={current}
      saved={saved === undefined ? initial : saved}
      libraries={libraries}
      librariesFailed={librariesFailed}
      update={(patch) => {
        onUpdate?.(patch);
        setCurrent((c) => ({ ...c, ...patch }));
      }}
      busy={false}
      confirm={confirm}
      pollMs={5}
      startWatchMs={startWatchMs}
    />
  );
}

/** Picks an option from one of the card's dropdowns. */
function pick(dropdown: string, option: string): void {
  fireEvent.click(screen.getByRole('button', { name: new RegExp(`^${dropdown}`) }));
  fireEvent.click(screen.getByRole('option', { name: option }));
}

describe('OptimizeSettings preview', () => {
  it('says what optimizing would save, by library, with the biggest savings and what is left alone', async () => {
    const api = fakeApi();
    render(<Page api={api} />);

    const section = await screen.findByRole('region', { name: 'What you’d save' });
    expect(await within(section).findByText('About 360 GB')).toBeInTheDocument();
    expect(section).toHaveTextContent('from 120 files: 900 GB now, about 540 GB optimized');
    expect(section).toHaveTextContent('no file is read or changed');
    expect(api.getOptimizePreview).toHaveBeenCalledWith('hevc', [], 'standard', { hd: 8, uhd: 16 });

    const libraries = within(section).getByRole('list', { name: 'Savings by library' });
    expect(within(libraries).getByText('Movies').closest('li')).toHaveTextContent('about 280 GB · 80 files');
    expect(within(libraries).getByText('Shows').closest('li')).toHaveTextContent('about 80 GB · 40 files');

    const heat = within(section).getByRole('link', { name: 'Heat (1995)' });
    expect(heat).toHaveAttribute('href', '#/details?id=heat');
    expect(heat.closest('li')).toHaveTextContent('42 GB → about 25.2 GB');
    expect(heat.closest('li')).toHaveTextContent('H.264 · 1080p · 33 Mb/s');

    expect(within(section).getByText('352 files left as they are')).toBeInTheDocument();
    expect(within(section).getByText('Already HEVC or better').closest('li')).toHaveTextContent(
      '300 files · 800 GB',
    );
    expect(within(section).getByText('HDR and Dolby Vision')).toBeInTheDocument();
    expect(within(section).getByText('Under 200 MB')).toBeInTheDocument();
  });

  it('previews the format picked, before it is saved', async () => {
    const api = fakeApi({
      getOptimizePreview: vi.fn(async (codec?: string) =>
        ready(
          codec === 'h264'
            ? preview({ Codec: 'h264', Candidates: { Files: 3, Size: 10 * GB, EstimatedSize: 6 * GB } })
            : preview(),
        ),
      ),
    });
    const onUpdate = vi.fn();
    render(<Page api={api} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');

    pick('Format', 'H.264: plays on everything');

    expect(onUpdate).toHaveBeenCalledWith({ OptimizeCodec: 'h264' });
    expect(await screen.findByText('About 4 GB')).toBeInTheDocument();
    expect(api.getOptimizePreview).toHaveBeenLastCalledWith('h264', [], 'standard', { hd: 8, uhd: 16 });
    expect(screen.getByText(/Only older formats/)).toBeInTheDocument();
  });

  it('asks again while the server is still scanning', async () => {
    const answers: OptimizePreviewStatus[] = [
      { State: 'Computing', Preview: null, Error: null },
      { State: 'Computing', Preview: null, Error: null },
      ready(),
    ];
    const api = fakeApi({ getOptimizePreview: vi.fn(async () => answers.shift() ?? ready()) });
    render(<Page api={api} />);

    expect(await screen.findByText('Working it out…')).toBeInTheDocument();
    expect(await screen.findByText('About 360 GB')).toBeInTheDocument();
    expect(api.getOptimizePreview).toHaveBeenCalledTimes(3);
    await new Promise((r) => setTimeout(r, 30));
    expect(api.getOptimizePreview).toHaveBeenCalledTimes(3);
  });

  it('says so when there is nothing to optimize, or the libraries could not be read', async () => {
    const none = fakeApi({
      getOptimizePreview: vi.fn(async () =>
        ready(preview({ Candidates: { Files: 0, Size: 0, EstimatedSize: 0 }, Libraries: [], Biggest: [] })),
      ),
    });
    const { unmount } = render(<Page api={none} />);
    expect(await screen.findByText(/Nothing to optimize/)).toBeInTheDocument();
    expect(screen.getByText('352 files left as they are')).toBeInTheDocument();
    unmount();

    const failed = fakeApi({
      getOptimizePreview: vi.fn(async () => ({
        State: 'Failed' as const,
        Preview: null,
        Error: "Couldn't read the libraries. Try again in a moment.",
      })),
    });
    const second = render(<Page api={failed} />);
    expect(
      await screen.findByText("Couldn't read the libraries. Try again in a moment."),
    ).toBeInTheDocument();
    second.unmount();

    const offline = fakeApi({ getOptimizePreview: vi.fn(() => Promise.reject(new Error('offline'))) });
    render(<Page api={offline} />);
    expect(await screen.findByText(/Couldn’t work out the savings/)).toBeInTheDocument();
  });
});

describe('OptimizeSettings on what re-encoding changes', () => {
  it('says plainly that it is lossy, what is left alone, and what its checks do and don’t cover', async () => {
    // Before any answer from the server, and with the optimizer off: it's there to be read before turning it on.
    const api = fakeApi({ getOptimizePreview: vi.fn(() => new Promise<OptimizePreviewStatus>(() => {})) });
    render(<Page api={api} />);

    expect(screen.getByRole('group', { name: 'Optimize' })).toHaveTextContent(
      'Re-encoding loses some picture quality.',
    );
    const section = screen.getByRole('region', { name: 'What re-encoding changes' });
    expect(section).toHaveTextContent('It is lossy, not lossless.');
    expect(section).toHaveTextContent('can’t be known before it’s encoded');
    expect(section).toHaveTextContent('every audio track, the subtitles and the chapters are copied');
    expect(section).toHaveTextContent('Not checked: how the picture looks.');
    expect(section).toHaveTextContent('Until then Undo puts the original back');
    // Never a promise the optimizer can't keep.
    expect(section).not.toHaveTextContent(/visually|transparent|no visible|identical/i);
  });
});

describe('OptimizeSettings libraries', () => {
  const LIBRARIES: Option[] = [
    { id: MOVIES, name: 'Movies' },
    { id: SHOWS, name: 'Shows' },
    { id: MUSIC, name: 'Music videos' },
  ];
  const library = (name: string): HTMLElement => screen.getByRole('switch', { name: new RegExp(`^${name}`) });

  it('lists every library, off until it is turned on, with what each would save', async () => {
    const api = fakeApi();
    render(<Page api={api} libraries={LIBRARIES} />);
    await screen.findByText('About 360 GB');

    const group = screen.getByRole('group', { name: 'Libraries to optimize' });
    expect(within(group).getAllByRole('switch')).toHaveLength(3);
    expect(library('Movies')).not.toBeChecked();
    expect(library('Movies').closest('label')).toHaveTextContent('About 280 GB to save · 80 files');
    expect(library('Shows').closest('label')).toHaveTextContent('About 80 GB to save · 40 files');
    expect(library('Music videos').closest('label')).toHaveTextContent('Nothing to optimize right now');
    expect(group).toHaveTextContent('A library you add to Jellyfin later stays off');
    // With none turned on the preview is of every library.
    expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [], 'standard', { hd: 8, uhd: 16 });
  });

  it('lists them by name, leaving out those without video unless one was chosen', async () => {
    const names = () =>
      within(screen.getByRole('group', { name: 'Libraries to optimize' }))
        .getAllByRole('switch')
        .map((s) => s.closest('label')!.querySelector('.lmna-switch__text > span')?.textContent);
    const libraries: Option[] = [
      { id: SHOWS, name: 'Real Shows', type: 'tvshows' },
      { id: '11111111111111111111111111111111', name: 'Songs', type: 'music' },
      { id: '22222222222222222222222222222222', name: 'Audiobooks', type: 'books' },
      { id: MUSIC, name: 'Concerts', type: 'musicvideos' },
      { id: MOVIES, name: 'Real Films', type: 'movies' },
      { id: '33333333333333333333333333333333', name: 'Mixed', type: null },
      { id: '44444444444444444444444444444444', name: 'New kind', type: 'holograms' },
    ];
    const { unmount } = render(<Page api={fakeApi()} libraries={libraries} />);
    await screen.findByText('About 360 GB');
    expect(names()).toEqual(['Concerts', 'Mixed', 'New kind', 'Real Films', 'Real Shows']);
    unmount();

    // Not taken for one that has left Jellyfin.
    render(
      <Page
        api={fakeApi()}
        libraries={libraries}
        initial={config({ OptimizeLibraries: ['11111111111111111111111111111111'] })}
      />,
    );
    await screen.findByText('About 360 GB');
    expect(names()).toEqual(['Concerts', 'Mixed', 'New kind', 'Real Films', 'Real Shows', 'Songs']);
    // Turned off, it stays to be turned on again until that's saved.
    fireEvent.click(library('Songs'));
    expect(library('Songs')).not.toBeChecked();
  });

  it('writes the libraries turned on to the configuration, and asks what those would save', async () => {
    const onUpdate = vi.fn();
    const api = fakeApi();
    render(<Page api={api} libraries={LIBRARIES} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');

    fireEvent.click(library('Shows'));
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [SHOWS], 'standard', {
        hd: 8,
        uhd: 16,
      }),
    );
    fireEvent.click(library('Movies'));
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [MOVIES, SHOWS], 'standard', {
        hd: 8,
        uhd: 16,
      }),
    );
    fireEvent.click(library('Shows'));
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [MOVIES], 'standard', {
        hd: 8,
        uhd: 16,
      }),
    );

    // Written the one way the server stores them, in one order: put back as it was, a choice is the saved one again.
    expect(onUpdate.mock.calls.map((c) => c[0])).toEqual([
      { OptimizeLibraries: [SHOWS] },
      { OptimizeLibraries: [MOVIES, SHOWS] },
      { OptimizeLibraries: [MOVIES] },
    ]);
    expect(library('Movies')).toBeChecked();
    expect(library('Shows')).not.toBeChecked();
  });

  it.each([
    ['A1B2C3D4-E5F6-0718-293A-4B5C6D7E8F90'],
    ['  a1b2c3d4e5f60718293a4b5c6d7e8f90 '],
    ['a1b2c3d4-e5f6-0718-293a-4b5c6d7e8f90', 'A1B2C3D4E5F60718293A4B5C6D7E8F90'],
  ])('shows a library on however its id was written (%s), and turns all of it off', async (...stored) => {
    // The server gives the chosen ids one way; one it works in must never show as off, or stay chosen once off.
    const onUpdate = vi.fn();
    render(
      <Page
        api={fakeApi()}
        libraries={[{ id: 'a1b2c3d4-e5f6-0718-293a-4b5c6d7e8f90', name: 'Movies' }]}
        initial={config({ OptimizeLibraries: stored })}
        onUpdate={onUpdate}
      />,
    );
    await screen.findByText('About 360 GB');

    expect(library('Movies')).toBeChecked();
    expect(screen.getAllByRole('switch', { name: /^(Movies|A library no longer)/ })).toHaveLength(1);
    fireEvent.click(library('Movies'));

    expect(onUpdate).toHaveBeenCalledWith({ OptimizeLibraries: [] });
  });

  it('shows a chosen library that Jellyfin no longer has, so it can be turned off', async () => {
    const onUpdate = vi.fn();
    const gone = 'dddddddd000000000000000000000004';
    render(
      <Page
        api={fakeApi()}
        libraries={LIBRARIES}
        initial={config({ OptimizeEnabled: true, OptimizeLibraries: [gone] })}
        onUpdate={onUpdate}
      />,
    );
    await screen.findByText('About 360 GB');
    const left = (): HTMLElement | null =>
      screen.queryByRole('switch', { name: /^A library no longer in Jellyfin \(dddddddd\)/ });
    const nothing = /No library that’s turned on is in Jellyfin any more/;

    expect(left()).toBeChecked();
    expect(screen.getByText(nothing)).toBeInTheDocument();
    fireEvent.click(library('Movies'));
    expect(screen.queryByText(nothing)).toBeNull();
    fireEvent.click(left()!);

    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeLibraries: [MOVIES] });
    expect(left()).toBeNull();
  });

  it('lists under the total only the libraries the total is of', async () => {
    // Three libraries have files to optimize, so with two turned on there is one to leave out.
    const each = [
      { Id: MOVIES, Name: 'Movies', Candidates: { Files: 80, Size: 700 * GB, EstimatedSize: 420 * GB } },
      { Id: SHOWS, Name: 'Shows', Candidates: { Files: 40, Size: 200 * GB, EstimatedSize: 120 * GB } },
      { Id: MUSIC, Name: 'Music videos', Candidates: { Files: 5, Size: 20 * GB, EstimatedSize: 10 * GB } },
    ];
    // As the server answers: the total is of the libraries asked for (all of them when none is), each library's own
    // figures are there either way.
    const api = fakeApi({
      getOptimizePreview: vi.fn(async (_codec?: string, asked: string[] = []) => {
        const counted = each.filter((l) => asked.length === 0 || asked.includes(l.Id));
        const sum = (of: (c: (typeof each)[number]['Candidates']) => number): number =>
          counted.reduce((n, l) => n + of(l.Candidates), 0);
        return ready(
          preview({
            Libraries: each,
            Candidates: {
              Files: sum((c) => c.Files),
              Size: sum((c) => c.Size),
              EstimatedSize: sum((c) => c.EstimatedSize),
            },
          }),
        );
      }),
    });
    render(<Page api={api} libraries={LIBRARIES} />);
    const section = await screen.findByRole('region', { name: 'What you’d save' });
    // The libraries listed under the total, once the total shown is the one for the libraries on now.
    const listed = async (total: string): Promise<string[]> => {
      await within(section).findByText(total);
      return within(section)
        .queryAllByRole('listitem')
        .map((li) => li.firstElementChild?.textContent ?? '')
        .filter((name) => LIBRARIES.some((l) => l.name === name));
    };

    // None on: the total is of every library.
    expect(await listed('About 370 GB')).toEqual(['Movies', 'Shows', 'Music videos']);
    fireEvent.click(library('Movies'));
    // One on: the total is that library's, and its row below says the same.
    expect(await listed('About 280 GB')).toEqual([]);
    fireEvent.click(library('Shows'));
    expect(await listed('About 360 GB')).toEqual(['Movies', 'Shows']);
    fireEvent.click(library('Music videos'));
    expect(await listed('About 370 GB')).toEqual(['Movies', 'Shows', 'Music videos']);
    fireEvent.click(library('Movies'));
    expect(await listed('About 90 GB')).toEqual(['Shows', 'Music videos']);
  });

  it('says the libraries could not be loaded, rather than that there are none or that a chosen one is gone', async () => {
    render(
      <Page
        api={fakeApi()}
        libraries={[]}
        librariesFailed
        initial={config({ OptimizeEnabled: true, OptimizeLibraries: [MOVIES] })}
      />,
    );
    await screen.findByText('About 360 GB');
    const group = screen.getByRole('group', { name: 'Libraries to optimize' });

    expect(group).toHaveTextContent('Couldn’t load the libraries to choose from. The saved choice is kept');
    expect(group).not.toHaveTextContent('Jellyfin has no video libraries');
    expect(within(group).queryAllByRole('switch')).toHaveLength(0);
    expect(group).not.toHaveTextContent('Turn on at least one library');
  });

  it('says there are no libraries when Jellyfin has none, or none it gave an id', async () => {
    const { unmount } = render(
      <Page api={fakeApi()} libraries={[{ id: undefined as unknown as string, name: 'Odd' }]} />,
    );
    await screen.findByText('About 360 GB');
    expect(screen.queryByRole('switch', { name: /^Odd/ })).toBeNull();
    expect(screen.getByRole('group', { name: 'Libraries to optimize' })).toHaveTextContent(
      'Jellyfin has no video libraries to choose from.',
    );
    unmount();

    render(<Page api={fakeApi()} libraries={[]} />);
    await screen.findByText('About 360 GB');

    expect(screen.getByRole('group', { name: 'Libraries to optimize' })).toHaveTextContent(
      'Jellyfin has no video libraries to choose from.',
    );
  });

  it('says nothing is to optimize in the libraries turned on, when other libraries have files that are', async () => {
    const api = fakeApi({
      getOptimizePreview: vi.fn(async () =>
        ready(
          preview({
            Candidates: { Files: 0, Size: 0, EstimatedSize: 0 },
            Biggest: [],
            Skipped: [{ Reason: 'OtherLibrary', Files: 80, Size: 700 * GB }],
          }),
        ),
      ),
    });
    render(<Page api={api} libraries={LIBRARIES} initial={config({ OptimizeLibraries: [MUSIC] })} />);

    expect(await screen.findByText('Nothing to optimize in the libraries turned on.')).toBeInTheDocument();
    expect(screen.queryByText(/every video is already small/)).toBeNull();
  });

  it('says to turn a library on when the optimizer is on with none', async () => {
    render(<Page api={fakeApi()} libraries={LIBRARIES} initial={config({ OptimizeEnabled: true })} />);
    await screen.findByText('About 360 GB');
    const note = /Turn on at least one library/;

    expect(screen.getByText(note)).toBeInTheDocument();
    fireEvent.click(library('Movies'));
    expect(screen.queryByText(note)).toBeNull();
    fireEvent.click(library('Movies'));
    fireEvent.click(screen.getByRole('switch', { name: /Optimize my library/ }));
    expect(screen.queryByText(note)).toBeNull();
  });

  it('does not show the numbers for other libraries as those for the ones turned on now', async () => {
    let answer: (value: OptimizePreviewStatus) => void = () => undefined;
    const later = new Promise<OptimizePreviewStatus>((resolve) => (answer = resolve));
    const api = fakeApi({
      getOptimizePreview: vi.fn(async (_codec?: string, libraries?: string[]) =>
        libraries?.length ? later : ready(),
      ),
    });
    render(<Page api={api} libraries={LIBRARIES} />);
    await screen.findByText('About 360 GB');

    fireEvent.click(library('Shows'));

    const section = screen.getByRole('region', { name: 'What you’d save' });
    await waitFor(() => expect(section).not.toHaveTextContent('About 360 GB'));
    expect(section).toHaveAttribute('aria-busy', 'true');

    answer({
      State: 'Ready',
      Error: null,
      Preview: preview({
        Candidates: { Files: 40, Size: 200 * GB, EstimatedSize: 120 * GB },
        Skipped: [{ Reason: 'OtherLibrary', Files: 80, Size: 700 * GB }],
      }),
    });
    expect(await within(section).findByText('About 80 GB')).toBeInTheDocument();
    expect(section).toHaveTextContent('In a library that isn’t turned on below');
  });
});

describe('OptimizeSettings choices', () => {
  it('starts off, on HEVC, automatic, keeping originals, in the library', async () => {
    render(<Page api={fakeApi()} />);
    await screen.findByText('About 360 GB');

    expect(screen.getByRole('switch', { name: /Optimize my library/ })).not.toBeChecked();
    expect(screen.getByRole('button', { name: /^Format/ })).toHaveTextContent('HEVC (H.265): smallest files');
    expect(screen.getByRole('button', { name: /^Encoding method/ })).toHaveTextContent('Automatic');
    expect(screen.getByRole('button', { name: /^Originals/ })).toHaveTextContent('Keep until I delete them');
    expect(screen.getByRole('button', { name: /^Optimized files go/ })).toHaveTextContent(
      'In place of the originals',
    );
    expect(screen.queryByRole('textbox', { name: 'Folder' })).toBeNull();
  });

  it('writes each choice to the configuration', async () => {
    const onUpdate = vi.fn();
    render(<Page api={fakeApi()} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');

    fireEvent.click(screen.getByRole('switch', { name: /Optimize my library/ }));
    pick('Encoding method', 'Graphics card');
    expect(screen.queryByText(/covers originals you already keep/)).toBeNull();
    pick('Originals', 'Delete after 30 days');
    expect(screen.getByText(/covers originals you already keep/)).toBeInTheDocument();
    // Space use rises first either way, and stops short of filling the disk.
    expect(screen.getByText(/The original is what Undo puts back.*extra space.*5% free/)).toBeInTheDocument();
    pick('Optimized files go', 'In another folder');
    fireEvent.input(screen.getByRole('textbox', { name: 'Folder' }), {
      target: { value: '/media/optimized' },
    });

    expect(onUpdate.mock.calls.map((c) => c[0])).toEqual([
      { OptimizeEnabled: true },
      { OptimizeEncoder: 'hardware' },
      { OptimizeOriginalsDays: 30 },
      { OptimizeLocation: 'folder' },
      { OptimizeFolder: '/media/optimized' },
    ]);
    // In another folder nothing is moved out of the library, so there are no originals to keep or delete.
    expect(screen.getByRole('button', { name: /^Originals/ })).toBeDisabled();
    expect(screen.getByText(/Your library isn’t touched.*extra space.*5% free/)).toBeInTheDocument();
  });

  it('says what each quality costs, and works out the savings again for the one picked', async () => {
    const onUpdate = vi.fn();
    const answers: ((status: OptimizePreviewStatus) => void)[] = [];
    const api = fakeApi({
      getOptimizePreview: vi.fn((_codec?: string, _libraries?: string[], quality?: string) =>
        quality === 'highest'
          ? new Promise<OptimizePreviewStatus>((resolve) => answers.push(resolve))
          : Promise.resolve(ready()),
      ),
    });
    render(<Page api={api} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');
    expect(screen.getByText(/^Smallest files.*on the processor.*out of 100/)).toBeInTheDocument();

    pick('Quality', 'Highest: biggest files');

    expect(onUpdate).toHaveBeenCalledWith({ OptimizeQuality: 'highest' });
    expect(screen.getByText(/^Biggest files.*out of 100.*can be redone under Activity/)).toBeInTheDocument();
    // The numbers for Standard aren't shown for Highest while its own are worked out.
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [], 'highest', { hd: 8, uhd: 16 }),
    );
    expect(screen.queryByText('About 360 GB')).toBeNull();
    answers[0]!(ready(preview({ Candidates: { Files: 120, Size: 900 * GB, EstimatedSize: 800 * GB } })));
    expect(await screen.findByText('About 100 GB')).toBeInTheDocument();
  });

  it('picks large files unless told otherwise, and works out the savings again for another choice', async () => {
    const onUpdate = vi.fn();
    const answers: ((status: OptimizePreviewStatus) => void)[] = [];
    const api = fakeApi({
      getOptimizePreview: vi.fn((_codec?: string, _libraries?: string[], _quality?: string, limits?) =>
        limits?.hd === 8
          ? Promise.resolve(ready())
          : new Promise<OptimizePreviewStatus>((resolve) => answers.push(resolve)),
      ),
    });
    render(<Page api={api} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');
    expect(screen.getByRole('button', { name: /^Files to optimize/ })).toHaveTextContent('Recommended');
    expect(
      screen.getByText(/^Video over 8 Mbps at 1080p, 16 at 4K, or 4 at 720p and smaller/),
    ).toBeInTheDocument();
    expect(screen.queryByRole('spinbutton')).toBeNull();

    pick('Files to optimize', 'Only the largest files');

    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeHdMbps: 12, OptimizeUhdMbps: 25 });
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenLastCalledWith('hevc', [], 'standard', { hd: 12, uhd: 25 }),
    );
    // The last choice's numbers aren't shown for this one while its own are worked out.
    expect(screen.queryByText('About 360 GB')).toBeNull();
    answers[0]!(ready(preview({ Candidates: { Files: 40, Size: 500 * GB, EstimatedSize: 300 * GB } })));
    expect(await screen.findByText('About 200 GB')).toBeInTheDocument();

    pick('Files to optimize', 'Any file that would shrink');
    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeHdMbps: 0, OptimizeUhdMbps: 0 });
  });

  it('takes data rates of your own under Custom, which stays open while they pass another choice’s', async () => {
    const onUpdate = vi.fn();
    render(<Page api={fakeApi()} onUpdate={onUpdate} />);
    await screen.findByText('About 360 GB');

    // Nothing is changed by looking: the fields start at the choice that was there.
    pick('Files to optimize', 'Custom…');
    expect(onUpdate).not.toHaveBeenCalled();
    const hd = screen.getByRole('spinbutton', { name: /^1080p/ });
    const uhd = screen.getByRole('spinbutton', { name: /^4K/ });
    expect(hd).toHaveValue(8);
    expect(uhd).toHaveValue(16);

    fireEvent.input(hd, { target: { value: '12' } });
    fireEvent.input(uhd, { target: { value: '25' } });
    expect(onUpdate).toHaveBeenCalledWith({ OptimizeHdMbps: 12 });
    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeUhdMbps: 25 });
    expect(uhd).toBeInTheDocument();

    // The server takes 0 to 200.
    fireEvent.input(hd, { target: { value: '5000' } });
    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeHdMbps: 200 });
    fireEvent.input(hd, { target: { value: '-3' } });
    expect(onUpdate).toHaveBeenLastCalledWith({ OptimizeHdMbps: 0 });

    pick('Files to optimize', 'Recommended: large files');
    expect(screen.queryByRole('spinbutton')).toBeNull();
  });

  it('shows saved data rates that are no choice of its own as Custom', async () => {
    render(<Page api={fakeApi()} initial={config({ OptimizeHdMbps: 10, OptimizeUhdMbps: 16 })} />);
    await screen.findByText('About 360 GB');

    expect(screen.getByRole('button', { name: /^Files to optimize/ })).toHaveTextContent('Custom');
    const hd = screen.getByRole('spinbutton', { name: /^1080p/ });
    expect(hd).toHaveValue(10);

    // On the way to another number it can be another choice's: the field being typed in stays.
    fireEvent.input(hd, { target: { value: '8' } });
    expect(hd).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^Files to optimize/ })).toHaveTextContent('Custom');
  });

  it('says so when it is the data rate that leaves nothing to optimize', async () => {
    const none = preview({
      Candidates: { Files: 0, Size: 0, EstimatedSize: 0 },
      Skipped: [{ Reason: 'WithinLimit', Files: 3, Size: 9 * GB }],
    });
    render(<Page api={fakeApi({ getOptimizePreview: vi.fn(async () => ready(none)) })} />);

    expect(await screen.findByText(/^Nothing to optimize over the data rate/)).toBeInTheDocument();
    expect(screen.getByText('Not over the data rate chosen under Files to optimize')).toBeInTheDocument();
  });

  it('gives no measured numbers for an encoder or format nobody measured', async () => {
    render(<Page api={fakeApi()} />);
    await screen.findByText('About 360 GB');

    pick('Encoding method', 'Graphics card');
    expect(screen.getByText(/^Smallest files/)).not.toHaveTextContent('out of 100');

    pick('Encoding method', 'Processor');
    expect(screen.getByText(/^Smallest files/)).toHaveTextContent('out of 100');

    pick('Format', 'H.264: plays on everything');
    expect(screen.getByText(/^Smallest files/)).not.toHaveTextContent('out of 100');
  });

  it('asks again where files go when the saved choice is one it doesn’t know', async () => {
    const onUpdate = vi.fn();
    render(<Page api={fakeApi()} initial={config({ OptimizeLocation: 'moon' })} onUpdate={onUpdate} />);

    expect(screen.getByRole('button', { name: /^Optimized files go/ })).toHaveTextContent('Choose where…');
    expect(screen.getByText(/nothing is optimized until you choose again and save/)).toBeInTheDocument();

    pick('Optimized files go', 'In place of the originals');

    expect(onUpdate).toHaveBeenCalledWith({ OptimizeLocation: 'library' });
    expect(screen.queryByText(/until you choose again and save/)).toBeNull();
    await screen.findByText('About 360 GB');
  });

  it('says until when an original is kept, only where it would otherwise be deleted for its age', async () => {
    const until = '2026-12-20T12:00:00Z';
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () => status({ Recent: [result({ KeptUntil: until })] })),
    });
    const on = { OptimizeEnabled: true, OptimizeLibraries: [MOVIES] };
    const { unmount } = render(<Page api={api} initial={config({ ...on, OptimizeOriginalsDays: 30 })} />);
    expect(
      await screen.findByText(new RegExp(`original kept until at least ${formatDateTime(new Date(until))}`)),
    ).toBeInTheDocument();
    unmount();

    render(<Page api={api} initial={config(on)} />);
    await screen.findByRole('button', { name: 'Undo Heat (1995)' });
    expect(screen.queryByText(/kept until at least/)).toBeNull();
  });

  it('says which originals kept from before stay, when optimized files now go to another folder', async () => {
    const folder = config({
      OptimizeLocation: 'folder',
      OptimizeFolder: '/media/optimized',
      OptimizeOriginalsDays: 30,
    });
    const withTotals = (kept: number, held: number) =>
      fakeApi({
        getOptimizeStatus: vi.fn(async () =>
          status({
            Message: `${kept} kept, ${held} held`,
            Totals: totals({
              Files: kept,
              OriginalsKept: kept,
              OriginalsSize: kept * 9 * GB,
              OriginalsHeld: held,
              OriginalsHeldSize: held * 9 * GB,
              OriginalsHeldUntil: held ? '2026-12-25T02:00:00Z' : null,
            }),
          }),
        ),
      });
    const hint = async (kept: number, held: number) => {
      const { unmount } = render(<Page api={withTotals(kept, held)} initial={folder} />);
      await screen.findByText(`${kept} kept, ${held} held`);
      const text = screen.getByText(/so there’s nothing to delete\./).textContent;
      expect(screen.getByRole('button', { name: /^Originals/ })).toBeDisabled();
      unmount();
      return text;
    };

    const plain = 'In another folder the originals stay in your library, so there’s nothing to delete.';
    expect(await hint(0, 0)).toBe(plain);
    expect(await hint(2, 0)).toBe(`${plain} The ones kept from before stay until you delete them yourself.`);
    // One that's held is deleted when its day is over, as its own notice says: not one that stays.
    expect(await hint(1, 1)).toBe(plain);
    expect(await hint(3, 1)).toBe(
      `${plain} The ones kept from before stay until you delete them yourself, apart from those already set to be deleted.`,
    );
  });

  it('keeps a number of days it does not offer itself', async () => {
    render(<Page api={fakeApi()} initial={config({ OptimizeOriginalsDays: 14 })} />);
    await screen.findByText('About 360 GB');

    expect(screen.getByRole('button', { name: /^Originals/ })).toHaveTextContent('Delete after 14 days');
  });
});

describe('OptimizeSettings activity', () => {
  it('starts only once the optimizer is on and saved', async () => {
    const api = fakeApi();
    const { unmount } = render(<Page api={api} />);
    const start = await screen.findByRole('button', { name: 'Start now' });
    expect(start).toBeDisabled();
    expect(screen.getByText('Turn the optimizer on and save to start it.')).toBeInTheDocument();

    // Turned on here, but the server still has it off.
    fireEvent.click(screen.getByRole('switch', { name: /Optimize my library/ }));
    expect(screen.getByRole('button', { name: 'Start now' })).toBeDisabled();
    unmount();

    // On and saved, then changed: the run would use the saved settings, not the ones showing.
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} />);
    expect(await screen.findByRole('button', { name: 'Start now' })).toBeEnabled();
    pick('Encoding method', 'Processor');
    expect(screen.getByRole('button', { name: 'Start now' })).toBeDisabled();
    expect(screen.getByText('Save your changes first.')).toBeInTheDocument();
    expect(api.startOptimize).not.toHaveBeenCalled();
  });

  it('starts a run, shows how far it has got, and stops it', async () => {
    const running = status({ Running: true, Current: 'Heat (1995)', Percent: 42.4, Done: 2, Total: 120 });
    const getStatus = vi.fn(async () => status());
    const api = fakeApi({
      startOptimize: vi.fn(async () => ({ ok: true as const, status: running })),
      getOptimizeStatus: getStatus,
      stopOptimize: vi.fn(async () => ({
        ok: true as const,
        status: status({ Message: 'Stopped. The file it was working on was left as it was.' }),
      })),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Start now' }));
    getStatus.mockResolvedValue(running);

    expect(await screen.findByText('Optimizing Heat (1995) · file 3 of 120')).toBeInTheDocument();
    expect(screen.getByRole('progressbar', { name: 'Optimizing Heat (1995)' })).toHaveAttribute(
      'aria-valuenow',
      '42',
    );
    // No pace to go on yet (the server then leaves the field out): no guess at the time left.
    expect(screen.queryByText(/left for this file/)).not.toBeInTheDocument();
    expect(screen.getByRole('progressbar')).not.toHaveAttribute('aria-valuetext');
    // Asked again while it runs.
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(2));

    getStatus.mockResolvedValue({ ...running, Percent: 50, SecondsLeft: 4200 });
    // Out of what's read aloud as it changes: the bar's own value carries it for whoever asks.
    expect(await screen.findByText('about 1 hr 10 min left for this file')).toHaveAttribute(
      'aria-hidden',
      'true',
    );
    expect(screen.getByRole('progressbar')).toHaveAttribute(
      'aria-valuetext',
      '50%, about 1 hr 10 min left for this file',
    );
    getStatus.mockResolvedValue({ ...running, Percent: 84, SecondsLeft: 0 });
    expect(await screen.findByText('< 1 min left for this file')).toBeInTheDocument();
    // Between files there's no file for it to be about.
    getStatus.mockResolvedValue({ ...running, Current: null, SecondsLeft: 4200 });
    await waitFor(() => expect(screen.queryByText(/left for this file/)).not.toBeInTheDocument());
    getStatus.mockResolvedValue({ ...running, Percent: 50, SecondsLeft: 4200 });
    expect(await screen.findByText(/left for this file/)).toBeInTheDocument();
    // Waiting for playback isn't the file's pace: nothing to say.
    getStatus.mockResolvedValue({ ...running, Paused: true, SecondsLeft: 4200 });
    await waitFor(() => expect(screen.queryByText(/left for this file/)).not.toBeInTheDocument());
    getStatus.mockResolvedValue(running);

    fireEvent.click(screen.getByRole('button', { name: 'Stop' }));
    expect(
      await screen.findByText('Stopped. The file it was working on was left as it was.'),
    ).toBeInTheDocument();
    expect(api.stopOptimize).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('button', { name: 'Start now' })).toBeInTheDocument();
  });

  it('waits for playback, and says so', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () => status({ Running: true, Paused: true, Done: 0, Total: 4 })),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} />);

    expect(await screen.findByText('Waiting for playback to end · file 1 of 4')).toBeInTheDocument();
    expect(screen.queryByRole('progressbar')).toBeNull();
  });

  it("shows the server's reason when it refuses", async () => {
    const api = fakeApi({
      startOptimize: vi.fn(async () => ({
        ok: false as const,
        errors: ['Turn the optimizer on and save, then start it.'],
      })),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Start now' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Turn the optimizer on and save, then start it.',
    );
  });

  it('lists what it did: sizes for a saving, the reason for none, and Undo while the original is kept', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Message: '1 file optimized, 1 kept as they were (no saving).',
          Totals: totals({
            Files: 1,
            Saved: 18 * GB,
            Before: 42 * GB,
            After: 24 * GB,
            OriginalsKept: 1,
            OriginalsSize: 42 * GB,
            Undoable: 1,
          }),
          Recent: [
            result(),
            result({
              Id: 'r2',
              ItemId: 'ronin',
              Name: 'Ronin (1998)',
              State: 'NoSaving',
              SourceSize: 9 * GB,
              OptimizedSize: 9.4 * GB,
              Reason: 'New version was larger.',
              CanUndo: false,
              OriginalKept: false,
            }),
            result({
              Id: 'r3',
              Name: 'Thief (1981)',
              CanUndo: false,
              OriginalKept: false,
              Quality: 'highest',
            }),
          ],
        }),
      ),
    });
    const confirm = vi.fn(() => true);
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} confirm={confirm} />);

    expect(await screen.findByText('1 file optimized, 1 kept as they were (no saving).')).toBeInTheDocument();
    expect(screen.getByText('1 file optimized').parentElement).toHaveTextContent(
      '1 file optimized 42 GB before, 24 GB after. This counts only the files Lumen has optimized, not your whole library.',
    );
    const results = screen.getByRole('list', { name: 'Latest results' });
    const heat = within(results).getByRole('link', { name: 'Heat (1995)' }).closest('li')!;
    expect(heat).toHaveTextContent('42 GB → 24 GB');
    expect(heat).toHaveTextContent('Optimized');
    const ronin = within(results).getByRole('link', { name: 'Ronin (1998)' }).closest('li')!;
    expect(ronin).toHaveTextContent('Kept original');
    expect(ronin).toHaveTextContent('New version was larger.');
    expect(within(ronin).queryByRole('button')).toBeNull();
    const thief = within(results).getByRole('link', { name: 'Thief (1981)' }).closest('li')!;
    expect(thief).toHaveTextContent('original deleted');
    expect(thief).toHaveTextContent('highest quality');
    expect(within(thief).queryByRole('button')).toBeNull();

    fireEvent.click(within(heat).getByRole('button', { name: 'Undo Heat (1995)' }));
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Put the original of “Heat (1995)” back?'));
    await waitFor(() => expect(api.undoOptimize).toHaveBeenCalledWith('r1'));
  });

  it('compares a result with its original while that is there: kept, or the library’s own file', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Recent: [
            result(),
            result({ Id: 'copy', Name: 'Ronin (1998)', OriginalKept: false }),
            result({ Id: 'deleted', Name: 'Thief (1981)', OriginalKept: false, CanUndo: false }),
            result({ Id: 'failed', Name: 'Tenet (2020)', State: 'Failed', CanUndo: false }),
          ],
        }),
      ),
    });
    render(<Page api={api} />);

    const compare = await screen.findByRole('button', { name: 'Compare Heat (1995) with its original' });
    expect(screen.getAllByRole('button', { name: /^Compare / })).toHaveLength(2);
    fireEvent.click(compare);
    expect(api.compareOptimized).toHaveBeenCalledWith('r1', compare);
    fireEvent.click(screen.getByRole('button', { name: 'Compare Ronin (1998) with its original' }));
    expect(api.compareOptimized).toHaveBeenCalledWith('copy', expect.anything());
  });

  it('makes a file again at the saved quality, asking first, where the server says it can', async () => {
    const running = status({ Running: true, Message: 'Waiting for Jellyfin to notice that it is back' });
    const getStatus = vi.fn(async () =>
      status({ Recent: [result({ CanRedo: true }), result({ Id: 'r2', File: 'r2', Name: 'Ronin (1998)' })] }),
    );
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      redoOptimize: vi.fn(async () => ({ ok: true as const, status: running })),
    });
    const confirm = vi.fn(() => false);
    render(
      <Page
        api={api}
        initial={config({ OptimizeEnabled: true, OptimizeQuality: 'highest' })}
        confirm={confirm}
      />,
    );

    const redo = await screen.findByRole('button', { name: 'Redo at Highest: Heat (1995)' });
    expect(redo).toHaveTextContent('Redo at Highest');
    expect(screen.getAllByRole('button', { name: /^Redo / })).toHaveLength(1);
    fireEvent.click(redo);
    expect(confirm).toHaveBeenCalledWith(
      expect.stringMatching(/again at Highest quality\?.*optimized file is deleted/),
    );
    expect(api.redoOptimize).not.toHaveBeenCalled();

    confirm.mockReturnValue(true);
    fireEvent.click(redo);
    await waitFor(() => expect(api.redoOptimize).toHaveBeenCalledWith('r1'));
    expect(await screen.findByText('Waiting for Jellyfin to notice that it is back…')).toBeInTheDocument();
  });

  it('offers Redo only for what is saved: not with changes waiting, and asked again after a save', async () => {
    const getStatus = vi.fn(async () => status({ Recent: [result({ CanRedo: true })] }));
    const api = fakeApi({ getOptimizeStatus: getStatus });
    const on = config({ OptimizeEnabled: true });
    const { rerender } = render(<Page api={api} initial={on} saved={on} />);
    expect(await screen.findByRole('button', { name: 'Redo at Standard: Heat (1995)' })).toBeEnabled();

    pick('Quality', 'Higher');
    expect(screen.getByRole('button', { name: 'Redo at Standard: Heat (1995)' })).toBeDisabled();

    const asked = getStatus.mock.calls.length;
    rerender(<Page api={api} initial={on} saved={{ ...on, OptimizeQuality: 'higher' }} />);
    expect(screen.getByRole('button', { name: 'Redo at Higher: Heat (1995)' })).toBeEnabled();
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(asked));
  });

  it('asks for the results again when an action is refused, since the page may be behind', async () => {
    const getStatus = vi.fn(async () => status({ Recent: [result()] }));
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      undoOptimize: vi.fn(async () => ({
        ok: false as const,
        errors: ['The original couldn’t be moved back.'],
      })),
    });
    render(<Page api={api} confirm={() => true} />);

    const undo = await screen.findByRole('button', { name: 'Undo Heat (1995)' });
    const asked = getStatus.mock.calls.length;
    fireEvent.click(undo);

    expect(await screen.findByRole('alert')).toHaveTextContent('couldn’t be moved back');
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(asked));
  });

  it('leaves everything alone when Undo is not confirmed', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () => status({ Recent: [result()] })),
    });
    render(<Page api={api} confirm={() => false} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Undo Heat (1995)' }));

    expect(api.undoOptimize).not.toHaveBeenCalled();
  });

  it('deletes kept originals only after asking, and says what was freed and what was kept', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Totals: totals({
            Files: 3,
            Saved: 30 * GB,
            OriginalsKept: 3,
            OriginalsSize: 80 * GB,
            OriginalsSet: 'A1B2',
          }),
          Recent: [result()],
        }),
      ),
      deleteOptimizeOriginals: vi.fn(async () => ({
        Deleted: 2,
        Freed: 60 * GB,
        Problems: ['Ronin (1998): The optimized file is changed or no smaller, so its original was kept.'],
      })),
    });
    const confirm = vi.fn(() => false);
    render(<Page api={api} confirm={confirm} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete kept originals…' }));
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Delete 3 kept originals (80 GB)?'));
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('can’t be undone'));
    expect(api.deleteOptimizeOriginals).not.toHaveBeenCalled();

    confirm.mockReturnValue(true);
    fireEvent.click(screen.getByRole('button', { name: 'Delete kept originals…' }));

    expect(await screen.findByText('Deleted 2 originals, freeing 60 GB.')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('Ronin (1998): The optimized file is changed');
    // Which originals the admin agreed to goes with the request.
    expect(api.deleteOptimizeOriginals).toHaveBeenCalledWith('A1B2', 0);
  });

  const replacedOne = {
    Id: 'r1',
    Name: 'Ronin (1998)',
    File: '/media/films/Ronin (1998)/Ronin (1998) 1080p.mkv',
    Size: 20 * GB,
    Seen: 'P1',
  };
  const replacedTwo = {
    Id: 'h1',
    Name: 'Ronin (1998)',
    File: '/media/films/Ronin (1998)/Ronin (1998) 4K.mkv',
    Size: 20 * GB,
    Seen: 'P2',
  };
  const keptStatus = (kept: number) =>
    vi.fn(async () =>
      status({
        Totals: totals({
          Files: kept,
          OriginalsKept: kept,
          OriginalsSize: kept * 20 * GB,
          OriginalsSet: 'A1B2',
        }),
      }),
    );

  it('names every original of a file since replaced before deleting it, and holds exactly those for a day once agreed', async () => {
    const deleteReplaced = vi.fn(async () => ({
      Deleted: 0,
      Freed: 0,
      Problems: [],
      Held: 2,
      HeldSize: 40 * GB,
    }));
    const api = fakeApi({
      getOptimizeStatus: keptStatus(4),
      deleteOptimizeOriginals: vi.fn(async () => ({
        Deleted: 2,
        Freed: 40 * GB,
        Problems: [],
        Replaced: [replacedOne, replacedTwo],
        ReplacedMore: 3,
      })),
      holdReplacedOriginals: deleteReplaced,
    });
    const confirm = vi.fn<(message: string) => boolean>(() => true);
    render(<Page api={api} confirm={confirm} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete kept originals…' }));

    expect(
      await screen.findByText(
        'Deleted 2 originals, freeing 40 GB. 2 originals (40 GB) will be deleted in a day, unless you keep them after all.',
      ),
    ).toBeInTheDocument();
    expect(confirm).toHaveBeenCalledTimes(2);
    const asked = confirm.mock.calls[1]![0];
    // Two versions of one film are told apart by their files.
    expect(asked).toContain(
      'Ronin (1998)\n    /media/films/Ronin (1998)/Ronin (1998) 1080p.mkv\n' +
        'Ronin (1998)\n    /media/films/Ronin (1998)/Ronin (1998) 4K.mkv',
    );
    expect(asked).toContain('replaced or changed in your library');
    expect(asked).toContain('Delete these originals too (40 GB)?');
    expect(asked).toContain(
      'They’re kept one more day first, and “Keep them after all” on this page stops it until then.',
    );
    expect(asked).toContain(
      '3 more like these are asked about when you choose “Delete kept originals” again.',
    );
    // What was named is what's sent, as it was given.
    expect(deleteReplaced).toHaveBeenCalledWith([replacedOne, replacedTwo]);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('keeps the original of a file since replaced when that is not agreed to, and says so', async () => {
    const api = fakeApi({
      getOptimizeStatus: keptStatus(2),
      deleteOptimizeOriginals: vi.fn(async () => ({
        Deleted: 0,
        Freed: 0,
        Problems: [],
        Replaced: [replacedOne, replacedTwo],
      })),
    });
    const confirm = vi.fn().mockReturnValueOnce(true).mockReturnValueOnce(false);
    render(<Page api={api} confirm={confirm} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete kept originals…' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      '2 originals were kept: their files were replaced or changed in your library.',
    );
    expect(api.holdReplacedOriginals).not.toHaveBeenCalled();
  });

  it('asks about the replaced files after the ones just kept, then starts over past the last', async () => {
    const replacedLast = {
      Id: 'x1',
      Name: 'Heat (1995)',
      File: '/media/films/Heat.mkv',
      Size: GB,
      Seen: 'P3',
    };
    const deleteOriginals = vi
      .fn<AdminApi['deleteOptimizeOriginals']>()
      .mockResolvedValueOnce({
        Deleted: 0,
        Freed: 0,
        Problems: [],
        Replaced: [replacedOne, replacedTwo],
        ReplacedMore: 1,
      })
      .mockResolvedValue({ Deleted: 0, Freed: 0, Problems: [], Replaced: [replacedLast], ReplacedMore: 0 });
    const api = fakeApi({ getOptimizeStatus: keptStatus(3), deleteOptimizeOriginals: deleteOriginals });
    // Yes to the total, no to the named ones, each time.
    const confirm = vi.fn<(message: string) => boolean>((message) => message.startsWith('Delete 3 kept'));
    render(<Page api={api} confirm={confirm} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete kept originals…' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(
      '2 originals were kept: their files were replaced or changed in your library. 1 more like these is asked about when you choose “Delete kept originals” again.',
    );
    expect(deleteOriginals).toHaveBeenLastCalledWith('A1B2', 0);

    fireEvent.click(screen.getByRole('button', { name: 'Delete kept originals…' }));
    await waitFor(() => expect(deleteOriginals).toHaveBeenLastCalledWith('A1B2', 2));
    await waitFor(() =>
      expect(confirm.mock.calls.at(-1)![0]).toContain('Heat (1995)\n    /media/films/Heat.mkv'),
    );
    expect(await screen.findByRole('alert')).toHaveTextContent(/^1 original was kept: its file was replaced/);

    fireEvent.click(screen.getByRole('button', { name: 'Delete kept originals…' }));
    await waitFor(() => expect(deleteOriginals).toHaveBeenCalledTimes(3));
    expect(deleteOriginals).toHaveBeenLastCalledWith('A1B2', 0);
  });

  it('still says what the first request deleted when the one for the replaced files fails', async () => {
    const getStatus = keptStatus(3);
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      deleteOptimizeOriginals: vi.fn(async () => ({
        Deleted: 2,
        Freed: 40 * GB,
        Problems: [],
        Replaced: [replacedOne],
      })),
      holdReplacedOriginals: vi.fn(async () => {
        throw new Error('network');
      }),
    });
    render(<Page api={api} confirm={() => true} />);

    const button = await screen.findByRole('button', { name: 'Delete kept originals…' });
    const before = getStatus.mock.calls.length;
    fireEvent.click(button);

    expect(await screen.findByText('Deleted 2 originals, freeing 40 GB.')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('didn’t answer about the replaced files');
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(before));
  });

  it('shows the originals held to be deleted apart, and keeps them after all on asking', async () => {
    const heldStatus = (held: number) =>
      status({
        Totals: totals({
          Files: 3,
          OriginalsKept: 3,
          OriginalsSize: 60 * GB,
          OriginalsSet: 'A1B2',
          OriginalsHeld: held,
          OriginalsHeldSize: held * 20 * GB,
          OriginalsHeldUntil: held ? '2026-12-25T02:00:00Z' : null,
        }),
      });
    const keep = vi.fn<AdminApi['keepHeldOriginals']>(async () => ({
      ok: true as const,
      status: heldStatus(0),
    }));
    const api = fakeApi({ getOptimizeStatus: vi.fn(async () => heldStatus(2)), keepHeldOriginals: keep });
    const confirm = vi.fn<(message: string) => boolean>(() => false);
    render(<Page api={api} confirm={confirm} />);

    const button = await screen.findByRole('button', { name: 'Keep them after all' });
    expect(
      screen.getByText(/in 2 originals you agreed to delete though their files were replaced/),
    ).toHaveTextContent(
      /Each is deleted a day after you agreed to it, the first at the first run after .*2026.* only if the files there now are still the same/,
    );
    // The ones held aren't asked about again.
    fireEvent.click(screen.getByRole('button', { name: 'Delete kept originals…' }));
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Delete 1 kept original (20 GB)?'));

    fireEvent.click(button);

    await waitFor(() => expect(screen.queryByRole('button', { name: 'Keep them after all' })).toBeNull());
    expect(keep).toHaveBeenCalledTimes(1);
  });

  it('offers nothing more to delete when every kept original is already held', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Totals: totals({
            Files: 1,
            OriginalsKept: 1,
            OriginalsSize: 20 * GB,
            OriginalsHeld: 1,
            OriginalsHeldSize: 20 * GB,
            OriginalsHeldUntil: '2026-12-25T02:00:00Z',
          }),
        }),
      ),
    });
    render(<Page api={api} />);

    expect(await screen.findByRole('button', { name: 'Keep it after all' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Delete kept originals…' })).toBeNull();
  });

  it('deletes nothing and asks again when the kept originals changed since the page loaded', async () => {
    const getStatus = vi.fn(async () =>
      status({ Totals: totals({ Files: 3, OriginalsKept: 3, OriginalsSize: 80 * GB }) }),
    );
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      deleteOptimizeOriginals: vi.fn(async () => null),
    });
    render(<Page api={api} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete kept originals…' }));
    getStatus.mockResolvedValue(
      status({ Totals: totals({ Files: 4, OriginalsKept: 4, OriginalsSize: 95 * GB }) }),
    );

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The kept originals have changed since this page loaded. Check the new total and confirm again.',
    );
    expect(screen.queryByText(/^Deleted/)).toBeNull();
    expect(
      await screen.findByText(/4 originals are still kept.*Deleting them frees 95 GB/),
    ).toBeInTheDocument();
  });

  it('offers Try again for a file that failed or saved nothing, and says when it will be', async () => {
    const tried = result({
      Id: 'r2',
      Name: 'Ronin (1998)',
      State: 'NoSaving',
      Reason: 'New version was larger.',
      CanUndo: false,
      OriginalKept: false,
      CanRetry: true,
    });
    const cutShort = result({
      Id: 'r3',
      Name: 'Thief (1981)',
      State: 'Failed',
      Reason: 'The run stopped before this file was finished.',
      CanUndo: false,
      OriginalKept: false,
      Retry: true,
    });
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () => status({ Recent: [tried, cutShort] })),
      retryOptimize: vi.fn(async () => ({
        ok: true as const,
        status: status({ Recent: [{ ...tried, Retry: true, CanRetry: false }, cutShort] }),
      })),
    });
    render(<Page api={api} />);

    // A file that's in line again isn't shown as a failure, and needs no asking.
    const thief = (await screen.findByRole('link', { name: 'Thief (1981)' })).closest('li')!;
    expect(thief).toHaveTextContent(/Will be tried again.*Original untouched/);
    expect(thief).not.toHaveTextContent('Failed');
    expect(within(thief).queryByRole('button')).toBeNull();

    const previews = vi.mocked(api.getOptimizePreview).mock.calls.length;
    fireEvent.click(screen.getByRole('button', { name: 'Try again: Ronin (1998)' }));

    await waitFor(() => expect(api.retryOptimize).toHaveBeenCalledWith('r2'));
    // What's left to save takes it in again.
    await waitFor(() =>
      expect(vi.mocked(api.getOptimizePreview).mock.calls.length).toBeGreaterThan(previews),
    );
    const ronin = screen.getByRole('link', { name: 'Ronin (1998)' }).closest('li')!;
    await waitFor(() => expect(ronin).toHaveTextContent(/Will be tried again.*Last time: kept original/));
    expect(screen.queryByRole('button', { name: 'Try again: Ronin (1998)' })).toBeNull();
  });

  it('lists every result that can still be undone once asked, however old', async () => {
    const old = result({ Id: 'old', Name: 'Alien (1979)' });
    const getStatus = vi.fn(async (all?: boolean) =>
      status({
        Totals: totals({ Files: 30, OriginalsKept: 30, Undoable: 30 }),
        Recent: all ? [result(), old] : [result()],
        More: all ? 0 : 29,
      }),
    );
    const api = fakeApi({ getOptimizeStatus: getStatus });
    render(<Page api={api} />);

    expect(screen.queryByRole('link', { name: 'Alien (1979)' })).toBeNull();
    fireEvent.click(
      await screen.findByRole('button', {
        name: 'Show 29 older files',
      }),
    );

    expect(await screen.findByRole('button', { name: 'Undo Alien (1979)' })).toBeInTheDocument();
    expect(getStatus).toHaveBeenLastCalledWith(true);
    expect(screen.queryByRole('button', { name: /^Show/ })).toBeNull();
  });

  it('lists older results that can be tried again once asked', async () => {
    const old = result({
      Id: 'old',
      Name: 'Alien (1979)',
      State: 'NoSaving',
      CanUndo: false,
      OriginalKept: false,
      CanRetry: true,
    });
    const getStatus = vi.fn(async (all?: boolean) =>
      status({
        Totals: totals({ Files: 1, OriginalsKept: 1, Undoable: 1, Retryable: 1 }),
        Recent: all ? [result(), old] : [result()],
        More: all ? 0 : 1,
      }),
    );
    render(<Page api={fakeApi({ getOptimizeStatus: getStatus })} />);

    fireEvent.click(
      await screen.findByRole('button', {
        name: 'Show 1 older file',
      }),
    );

    expect(await screen.findByRole('button', { name: 'Try again: Alien (1979)' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Show/ })).toBeNull();
  });

  it('goes on asking after Start until the run Jellyfin queued has begun', async () => {
    const running = status({ Running: true, Current: 'Heat (1995)', Percent: 1, Done: 0, Total: 3 });
    const getStatus = vi.fn(async () => status());
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      // Jellyfin has only queued the task: nothing is running yet.
      startOptimize: vi.fn(async () => ({ ok: true as const, status: status() })),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} startWatchMs={2000} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Start now' }));
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(2));
    getStatus.mockResolvedValue(running);

    expect(await screen.findByText('Optimizing Heat (1995) · file 1 of 3')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeInTheDocument();
  });

  it('stops asking a while after a Start that nothing came of', async () => {
    const getStatus = vi.fn(async () => status());
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      startOptimize: vi.fn(async () => ({ ok: true as const, status: status() })),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} startWatchMs={40} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Start now' }));
    await waitFor(() => expect(getStatus.mock.calls.length).toBeGreaterThan(1));
    await new Promise((resolve) => setTimeout(resolve, 120));
    const asked = getStatus.mock.calls.length;
    await new Promise((resolve) => setTimeout(resolve, 60));

    expect(getStatus.mock.calls.length).toBe(asked);
  });

  it('keeps asking through a failed request during a run, and says the status may be out of date', async () => {
    const running = status({ Running: true, Current: 'Heat (1995)', Percent: 10, Done: 0, Total: 3 });
    const getStatus = vi.fn(async () => running);
    render(
      <Page api={fakeApi({ getOptimizeStatus: getStatus })} initial={config({ OptimizeEnabled: true })} />,
    );
    expect(await screen.findByText('Optimizing Heat (1995) · file 1 of 3')).toBeInTheDocument();

    getStatus.mockRejectedValue(new Error('network'));

    expect(
      await screen.findByText(/Couldn’t refresh the optimizer’s status.*Trying again/),
    ).toBeInTheDocument();
    expect(screen.getByText('Optimizing Heat (1995) · file 1 of 3')).toBeInTheDocument();

    // The server answers again: the run has ended.
    getStatus.mockResolvedValue(status({ Message: 'Optimized 3 files.' }));

    expect(await screen.findByText('Optimized 3 files.')).toBeInTheDocument();
    expect(screen.queryByText(/Couldn’t refresh/)).toBeNull();
    expect(screen.getByRole('button', { name: 'Start now' })).toBeInTheDocument();
  });

  it('labels a failed file the admin marked the same as one a run was cut short on', async () => {
    const marked = result({
      State: 'Failed',
      Reason: 'FFmpeg couldn’t encode the file: out of memory',
      CanUndo: false,
      OriginalKept: false,
      Retry: true,
    });
    render(<Page api={fakeApi({ getOptimizeStatus: vi.fn(async () => status({ Recent: [marked] })) })} />);

    const row = within(await screen.findByRole('list', { name: 'Latest results' })).getByRole('listitem');
    expect(row).toHaveTextContent(
      /Will be tried again.*Original untouched · FFmpeg couldn’t encode the file/,
    );
    expect(row).not.toHaveTextContent('Not finished');
  });

  it('says how the disk stands now and after the originals go, counted one way, and when they go', async () => {
    const said = async (
      overrides: Partial<OptimizeStatus['Totals']>,
      settings: Partial<LumenConfig> = {},
      running = false,
    ) => {
      // Four files of 10 GB, each 6 GB once optimized.
      const all = totals({ Files: 4, Before: 40 * GB, After: 24 * GB, Saved: 16 * GB, ...overrides });
      const api = fakeApi({
        getOptimizeStatus: vi.fn(async () => status({ Totals: all, Running: running })),
      });
      const { unmount } = render(<Page api={api} initial={config(settings)} />);
      const text = (await screen.findByText(/so far$|more in use for now$/)).parentElement!.textContent;
      unmount();
      return text;
    };
    const kept = { OriginalsKept: 4, OriginalsSize: 40 * GB };
    const stay =
      '24 GB more in use for now 4 originals are still kept next to the optimized versions. Deleting them frees 40 GB, and these files then take 16 GB less than before optimizing. They stay until you delete them.';

    expect(await said(kept)).toBe(stay);
    // A number of days counts only while the optimizer is on and puts files in place: otherwise no run deletes any.
    expect(await said(kept, { OptimizeOriginalsDays: 30 })).toBe(stay);
    expect(
      await said(kept, { OptimizeEnabled: true, OptimizeOriginalsDays: 30, OptimizeLocation: 'folder' }),
    ).toBe(stay);
    expect(await said(kept, { OptimizeEnabled: true, OptimizeOriginalsDays: 30 })).toMatch(
      /by itself 30 days after its file was optimized, at the next run, unless that file has been replaced since or the list below says the original is kept longer\.$/,
    );
    // Deleted, the files take what was said they would.
    expect(await said({})).toBe('16 GB saved so far The originals have been deleted.');
    // One of four still kept: 40 GB before, 24 + 10 GB now.
    expect(await said({ OriginalsKept: 1, OriginalsSize: 10 * GB })).toBe(
      '6 GB saved so far 1 original is still kept next to the optimized version. Deleting it frees 10 GB, and these files then take 16 GB less than before optimizing. It stays until you delete it.',
    );
    // Those held to be deleted have a notice of their own, and still take up their space.
    const held = (n: number) => ({
      OriginalsHeld: n,
      OriginalsHeldSize: n * 10 * GB,
      OriginalsHeldUntil: '2026-12-25T02:00:00Z',
    });
    expect(await said({ ...kept, ...held(1) })).toMatch(
      /^24 GB more in use for now 3 originals are.*frees 30 GB, and these files then take 6 GB less/,
    );
    expect(await said({ ...kept, ...held(3) })).toMatch(
      /1 original is still kept.*Deleting it frees 10 GB\. It/,
    );
    expect(await said({ ...kept, ...held(4) })).toBe(
      '24 GB more in use for now The originals still kept are set to be deleted, as said below.',
    );
    // An interrupted file's original may still be there.
    expect(await said({ Interrupted: 1 })).toBe('16 GB saved so far ');
    // A run counts none as interrupted while it's going, so nothing is claimed then either.
    expect(await said({}, {}, true)).toBe('16 GB saved so far ');
    // Two originals of 8 GB still kept: exactly what the files took before.
    expect(await said({ OriginalsKept: 2, OriginalsSize: 16 * GB })).toMatch(
      /^No change in space so far 2 originals are/,
    );
  });

  it('shows a file tried several times once, by how it stands now, with the earlier attempts under it', async () => {
    const failed = result({
      Id: 'a1',
      File: 'a',
      State: 'Failed',
      Reason: 'FFmpeg stopped responding.',
      CanUndo: false,
      OriginalKept: false,
    });
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({ Recent: [result({ Id: 'a3', File: 'a', Tries: 9 }), { ...failed, Id: 'a2' }, failed] }),
      ),
    });
    render(<Page api={api} />);

    const list = await screen.findByRole('list', { name: 'Latest results' });
    expect(within(list).getAllByRole('link', { name: 'Heat (1995)' })).toHaveLength(1);
    // It failed before and is optimized now: nothing about it is left to deal with.
    expect(screen.queryByRole('heading', { name: 'Needs attention' })).toBeNull();
    expect(within(list).getByText('Optimized')).toBeInTheDocument();
    expect(within(list).getAllByRole('button', { name: /^(Undo|Try again)/ })).toHaveLength(1);
    const history = within(list).getByText('8 earlier attempts').closest('details')!;
    expect(history.open).toBe(false);
    expect(history.querySelectorAll('li')).toHaveLength(3);
    expect(history).toHaveTextContent('Only the latest attempts are shown');
    expect(history).toHaveTextContent(/Failed · 42 GB · Original untouched · FFmpeg stopped responding\./);
  });

  it('puts a file that failed first, apart, unless it will be tried again by itself', async () => {
    const none = { CanUndo: false, OriginalKept: false };
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Recent: [
            result(),
            result({ ...none, Id: 'r2', Name: 'Ronin (1998)', State: 'Failed', Retry: true }),
            result({ ...none, Id: 'r3', Name: 'Thief (1981)', State: 'Failed', CanRetry: true }),
            result({ ...none, Id: 'r4', Name: 'Alien (1979)', State: 'NoSaving', CanRetry: true }),
          ],
        }),
      ),
    });
    render(<Page api={api} />);

    const attention = await screen.findByRole('list', { name: 'Needs attention' });
    expect(
      within(attention)
        .getAllByRole('link')
        .map((a) => a.textContent),
    ).toEqual(['Thief (1981)']);
    expect(attention.compareDocumentPosition(screen.getByRole('list', { name: 'Latest results' }))).toBe(
      Node.DOCUMENT_POSITION_FOLLOWING,
    );
    fireEvent.click(within(attention).getByRole('button', { name: 'Try again: Thief (1981)' }));
    await waitFor(() => expect(api.retryOptimize).toHaveBeenCalledWith('r3'));
  });

  it('leaves out of Needs attention a failed file that has since gone, and puts in one whose earlier Undo was cut off', async () => {
    const none = { CanUndo: false, OriginalKept: false };
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Recent: [
            result({ ...none, Id: 'r1', State: 'Failed', Gone: true }),
            result({ ...none, Id: 'r2', File: 'b', Name: 'Ronin (1998)', State: 'NoSaving', Tries: 2 }),
            result({ Id: 'r3', File: 'b', Name: 'Ronin (1998)', State: 'Swapping', CanUndo: false }),
            // Waiting a week, which Try again ends: nothing the admin has to do.
            result({ ...none, Id: 'r4', Name: 'Thief (1981)', State: 'Failed', Retry: true, CanRetry: true }),
          ],
        }),
      ),
    });
    render(<Page api={api} />);

    const attention = await screen.findByRole('list', { name: 'Needs attention' });
    expect(
      within(attention)
        .getAllByRole('link')
        .map((a) => a.textContent),
    ).toEqual(['Ronin (1998)']);
    // What needs it is in the earlier attempt, so that's in view.
    expect(attention.querySelector('details')!.open).toBe(true);
    const latest = screen.getByRole('list', { name: 'Latest results' });
    expect(within(latest).getByRole('link', { name: 'Heat (1995)' }).closest('li')).toHaveTextContent(
      /Failed.*has since left your library or been replaced/,
    );
    expect(within(latest).getByRole('button', { name: 'Try again: Thief (1981)' })).not.toHaveClass(
      'lmna-btn--primary',
    );
  });

  it('gives a TV remote a stop on each earlier attempt', async () => {
    const recent = [
      result({ Id: 'a2', File: 'a', Tries: 2 }),
      result({ Id: 'a1', File: 'a', CanUndo: false }),
    ];
    const api = fakeApi({ getOptimizeStatus: vi.fn(async () => status({ Recent: recent })) });
    const { unmount } = render(<Page api={api} />);
    // The text beside the buttons: a stop around them would keep the remote from getting to them.
    const attempt = async () =>
      (await screen.findByText('1 earlier attempt')).closest('details')!.querySelector('li > div')!;
    expect(await attempt()).not.toHaveAttribute('tabindex');
    unmount();

    document.documentElement.classList.add('layout-tv');
    try {
      render(<Page api={api} />);
      expect(await attempt()).toHaveClass('focusable');
      expect(await attempt()).toHaveAttribute('tabindex', '0');
    } finally {
      document.documentElement.classList.remove('layout-tv');
    }
  });

  it('shows the earlier attempts from the start when one of them can still be undone', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Recent: [
            result({
              Id: 'new',
              File: 'a',
              Tries: 2,
              State: 'NoSaving',
              CanUndo: false,
              OriginalKept: false,
            }),
            result({ Id: 'old', File: 'a' }),
          ],
        }),
      ),
    });
    render(<Page api={api} />);

    const history = (await screen.findByText('1 earlier attempt')).closest('details')!;
    expect(history.open).toBe(true);
    fireEvent.click(within(history).getByRole('button', { name: 'Undo Heat (1995)' }));
    await waitFor(() => expect(api.undoOptimize).toHaveBeenCalledWith('old'));
  });

  it('keeps an opened history open when the file moves to the other list', async () => {
    const none = { File: 'a', CanUndo: false, OriginalKept: false, State: 'Failed' as const };
    const before = [
      result({ ...none, Id: 'a2', Tries: 2, CanRetry: true }),
      result({ ...none, Id: 'a1', Tries: 2 }),
    ];
    const after = [{ ...before[0]!, Retry: true, CanRetry: false }, before[1]!];
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () => status({ Recent: before })),
      retryOptimize: vi.fn(async () => ({ ok: true as const, status: status({ Recent: after }) })),
    });
    render(<Page api={api} />);

    const history = (await screen.findByText('1 earlier attempt')).closest('details')!;
    expect(history.open).toBe(false);
    history.open = true;
    fireEvent(history, new Event('toggle'));
    fireEvent.click(screen.getByRole('button', { name: 'Try again: Heat (1995)' }));

    const latest = await screen.findByRole('list', { name: 'Latest results' });
    expect(screen.queryByRole('list', { name: 'Needs attention' })).toBeNull();
    expect(within(latest).getByText('1 earlier attempt').closest('details')!.open).toBe(true);
  });

  it('asks for the results again when a scan ends, which can show that a file has gone', async () => {
    const failed = result({ State: 'Failed', CanUndo: false, OriginalKept: false });
    const getStatus = vi.fn(async () => status({ Recent: [failed] }));
    const getPreview = vi.fn<AdminApi['getOptimizePreview']>(async () => ({
      State: 'Computing',
      Preview: preview(),
      Error: null,
    }));
    render(<Page api={fakeApi({ getOptimizeStatus: getStatus, getOptimizePreview: getPreview })} />);
    await screen.findByRole('list', { name: 'Needs attention' });
    await waitFor(() => expect(getPreview.mock.calls.length).toBeGreaterThan(1));
    expect(getStatus).toHaveBeenCalledTimes(1);

    getStatus.mockResolvedValue(
      status({ Recent: [{ ...failed, Gone: true }], ScannedAt: '2026-12-01T11:00:00Z' }),
    );
    getPreview.mockResolvedValue(ready(preview({ ComputedAt: '2026-12-01T11:00:00Z' })));

    expect(await screen.findByRole('list', { name: 'Latest results' })).toBeInTheDocument();
    expect(screen.queryByRole('list', { name: 'Needs attention' })).toBeNull();
    expect(getStatus).toHaveBeenCalledTimes(2);
  });

  it('asks for the results again when a scan was over before the first answer, and only once', async () => {
    // Compared with an older scan, or none: the preview's was done by the time it answered.
    const getStatus = vi.fn(async () => status({ ScannedAt: null }));
    render(<Page api={fakeApi({ getOptimizeStatus: getStatus })} />);
    await waitFor(() => expect(getStatus).toHaveBeenCalledTimes(2));
    await new Promise((done) => setTimeout(done, 50));
    expect(getStatus).toHaveBeenCalledTimes(2);
  });

  it('keeps the older files listed when they were asked for while an action was under way', async () => {
    const old = result({ Id: 'old', Name: 'Alien (1979)' });
    const getStatus = vi.fn(async (all?: boolean) =>
      status({ Recent: all ? [result(), old] : [result()], More: all ? 0 : 1 }),
    );
    let answer: () => void = () => {};
    const undone = new Promise<void>((done) => (answer = done));
    const api = fakeApi({
      getOptimizeStatus: getStatus,
      undoOptimize: vi.fn(async () => {
        await undone;
        return { ok: true as const, status: status({ Recent: [result()], More: 1 }) };
      }),
    });
    render(<Page api={api} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Undo Heat (1995)' }));
    fireEvent.click(screen.getByRole('button', { name: 'Show 1 older file' }));
    await screen.findByRole('link', { name: 'Alien (1979)' });
    answer();

    await waitFor(() => expect(getStatus).toHaveBeenCalledTimes(3));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Undo Heat (1995)' })).toBeEnabled());
    expect(screen.getByRole('link', { name: 'Alien (1979)' })).toBeInTheDocument();
  });

  it('asks for the results once when the last scan is still good', async () => {
    const api = fakeApi();
    render(<Page api={api} />);
    await screen.findByText(/^About/);
    await new Promise((done) => setTimeout(done, 50));
    expect(api.getOptimizeStatus).toHaveBeenCalledTimes(1);
  });

  it('counts copies made in another folder apart from space saved', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Totals: totals({ Copies: 2, CopiesSize: 10 * GB, Undoable: 2 }),
          Recent: [result({ OriginalKept: false })],
        }),
      ),
    });
    const confirm = vi.fn(() => false);
    render(<Page api={api} confirm={confirm} />);

    expect((await screen.findByText('2 files')).parentElement).toHaveTextContent(
      '2 files copied to the other folder, optimized (10 GB). Nothing is saved until',
    );
    expect(screen.queryByText(/This counts only|in use for now|saved so far/)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Delete kept originals…' })).toBeNull();

    // Undo of a copy deletes the copy, and says the library's file stays.
    fireEvent.click(screen.getByRole('button', { name: 'Undo Heat (1995)' }));
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('The file in your library isn’t touched.'));
  });

  it('lets a run be started with the optimizer off, to put right a file that was interrupted', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Message: '1 file was interrupted part-way and will be put right at the next run.',
          Totals: totals({ Interrupted: 1 }),
          Recent: [result({ State: 'Swapping', CanUndo: false, OriginalKept: false })],
        }),
      ),
    });
    render(<Page api={api} />);

    expect(await screen.findByText(/interrupted part-way/)).toBeInTheDocument();
    expect(
      within(screen.getByRole('list', { name: 'Needs attention' }))
        .getByRole('link', { name: 'Heat (1995)' })
        .closest('li'),
    ).toHaveTextContent(/Interrupted.*Put right at the next run/);
    const start = screen.getByRole('button', { name: 'Start now' });
    expect(start).toBeEnabled();
    fireEvent.click(start);
    await waitFor(() => expect(api.startOptimize).toHaveBeenCalledTimes(1));
  });

  it('offers no Start while a run is under way, and no Undo or delete either', async () => {
    const api = fakeApi({
      getOptimizeStatus: vi.fn(async () =>
        status({
          Running: true,
          Current: 'Heat (1995)',
          Percent: 5,
          Total: 2,
          Totals: totals({ Files: 1, Saved: GB, OriginalsKept: 1, OriginalsSize: 2 * GB }),
          Recent: [result()],
        }),
      ),
    });
    render(<Page api={api} initial={config({ OptimizeEnabled: true })} />);

    expect(await screen.findByRole('button', { name: 'Stop' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Start now' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Undo Heat (1995)' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Delete kept originals…' })).toBeDisabled();
  });
});

describe('optimizer settings model', () => {
  it('reads a server without the settings, or with a value it no longer offers, as the defaults', () => {
    const bare = config();
    delete bare.OptimizeEnabled;
    delete bare.OptimizeCodec;
    delete bare.OptimizeEncoder;
    delete bare.OptimizeQuality;
    delete bare.OptimizeHdMbps;
    delete bare.OptimizeUhdMbps;
    delete bare.OptimizeOriginalsDays;
    delete bare.OptimizeLocation;
    delete bare.OptimizeFolder;
    const defaults = {
      enabled: false,
      codec: 'hevc',
      encoder: 'auto',
      quality: 'standard',
      limits: { hd: 8, uhd: 16 },
      days: 0,
      location: 'library',
      folder: '',
      libraries: [],
    };

    expect(optimizeSettings(bare)).toEqual(defaults);
    expect(
      optimizeSettings(
        config({
          OptimizeCodec: 'vp9',
          OptimizeEncoder: 'magic',
          OptimizeQuality: 'perfect',
          OptimizeOriginalsDays: -3,
        }),
      ),
    ).toEqual(defaults);
  });

  it('takes a place for optimized files it doesn’t know for none, not for the library', () => {
    expect(optimizeSettings(config({ OptimizeLocation: 'moon' })).location).toBe('');
    // Choosing the library then is a change to save.
    expect(optimizeDirty(config({ OptimizeLocation: 'library' }), config({ OptimizeLocation: 'moon' }))).toBe(
      true,
    );
  });

  it('is unsaved only when an optimizer setting differs', () => {
    const saved = config();

    expect(optimizeDirty(config(), saved)).toBe(false);
    expect(optimizeDirty(config({ HeroCount: 9, OptimizeFolder: '' }), saved)).toBe(false);
    expect(optimizeDirty(config({ OptimizeEnabled: true }), saved)).toBe(true);
    expect(optimizeDirty(config({ OptimizeOriginalsDays: 7 }), saved)).toBe(true);
    expect(optimizeDirty(config({ OptimizeQuality: 'higher' }), saved)).toBe(true);
    expect(optimizeDirty(config({ OptimizeLibraries: [MOVIES] }), saved)).toBe(true);
    // The same libraries, listed another way, are the same choice; what is no id is no choice.
    expect(
      optimizeDirty(
        config({ OptimizeLibraries: [SHOWS.toUpperCase(), DASHED_MOVIES, MOVIES, 'junk'] }),
        config({ OptimizeLibraries: [MOVIES, SHOWS] }),
      ),
    ).toBe(false);
    expect(optimizeDirty(config({ OptimizeLibraries: ['junk', ''] }), saved)).toBe(false);
    expect(optimizeDirty(config(), null)).toBe(true);
  });

  it('names each reason a file is left alone', () => {
    expect(skipLabel('AlreadyEfficient', 'hevc')).toBe('Already HEVC or better');
    expect(skipLabel('AlreadyEfficient', 'h264')).toBe('Already H.264 or better');
    expect(skipLabel('TriedBefore', 'hevc')).toMatch(/Tried before/);
    expect(skipLabel('ProgramStream', 'hevc')).toMatch(/DVD-style files/);
    expect(skipLabel('OtherLibrary', 'hevc')).toMatch(/isn’t turned on/);
    expect(skipLabel('SomethingNew', 'hevc')).toBe('SomethingNew');
  });
});
