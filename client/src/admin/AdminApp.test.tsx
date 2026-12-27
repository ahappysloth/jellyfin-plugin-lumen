import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/preact';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { AdminApi, LumenConfig, OptimizeStatus, SectionTypeDef, UpdateStatus } from './adminApi';
import { AdminApp } from './AdminApp';
import type { HealthReport } from './health/healthModel';

const types: SectionTypeDef[] = [
  { Type: 'ContinueWatching', DisplayName: 'Continue Watching', Parameters: [] },
  {
    Type: 'RecentlyAdded',
    DisplayName: 'Recently Added',
    Parameters: [
      {
        Name: 'libraryId',
        Label: 'Library (empty = all libraries)',
        Kind: 'Library',
        Required: false,
        DefaultValue: null,
        Min: null,
        Max: null,
      },
    ],
  },
  {
    Type: 'Genre',
    DisplayName: 'Genre rows',
    Description: 'A row per genre the viewer likes.',
    Parameters: [
      {
        Name: 'genreCount',
        Label: 'Number of genre rows',
        Kind: 'Integer',
        Required: false,
        DefaultValue: '3',
        Min: 1,
        Max: 6,
      },
    ],
  },
];

function config(): LumenConfig {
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
    HeroSource: 0,
    HeroCollectionId: null,
    HeroCount: 5,
    HeroIntervalSeconds: 8,
    TrailerPreview: true,
    TrailerDelaySeconds: 4,
    HeroWaitForTrailer: false,
    Sections: [
      { Id: 's1', Type: 'ContinueWatching', Enabled: true, Title: null, Params: [] },
      { Id: 's2', Type: 'Genre', Enabled: true, Title: null, Params: [{ Name: 'genreCount', Value: '3' }] },
    ],
  };
}

function health(overrides: Partial<HealthReport> = {}): HealthReport {
  return {
    CheckedAt: '2026-11-12T12:00:00Z',
    LumenVersion: '0.5.0',
    JellyfinVersion: '12.4.0',
    Checks: [],
    Devices: [],
    QuickConnectAddress: '',
    ...overrides,
  };
}

function update(overrides: Partial<UpdateStatus> = {}): UpdateStatus {
  return {
    Installed: '0.3.2',
    Latest: '0.3.3',
    Changelog: '\n### Added\n- Faster home page.\n\n### Fixed\n- The scrollbar stays\n  when a menu opens.',
    UpdateAvailable: true,
    ManifestReachable: true,
    ListedByJellyfin: true,
    RestartPending: false,
    ...overrides,
  };
}

/** Moves a home section one place, as a tap would: its handle picks it up, then its ↑ or ↓ button moves it. */
function move(name: string, direction: 'up' | 'down'): void {
  const handle = screen.getByRole('button', { name: `Move ${name}` });
  if (handle.getAttribute('aria-pressed') !== 'true') fireEvent.click(handle);
  fireEvent.click(screen.getByRole('button', { name: `Move ${name} ${direction}` }));
}

const optimizeIdle: OptimizeStatus = {
  Running: false,
  Paused: false,
  Current: null,
  Percent: null,
  Done: 0,
  Total: 0,
  Message: null,
  Totals: {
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
  },
  Recent: [],
};

function fakeApi(overrides: Partial<AdminApi> = {}): AdminApi {
  return {
    languages: vi.fn(async () => [
      { value: 'eng', label: 'English' },
      { value: 'spa', label: 'Spanish' },
    ]),
    applyTracks: vi.fn(async () => ({ Updated: 2 })),
    getConfig: vi.fn(async () => config()),
    saveConfig: vi.fn(async () => ({ ok: true as const })),
    reset: vi.fn(async () => undefined),
    getSectionTypes: vi.fn(async () => types),
    getHealth: vi.fn(async () => health()),
    getPlaybackProblems: vi.fn(async () => []),
    clearPlaybackProblems: vi.fn(async () => undefined),
    url: (path: string) => `http://jf.test/${path}`,
    fetch: vi.fn(() => Promise.reject(new TypeError('offline'))),
    getLibraries: vi.fn(async () => [{ id: 'lib1', name: 'Movies' }]),
    getCollections: vi.fn(async () => [{ id: 'col1', name: 'Holiday' }]),
    getPlaylists: vi.fn(async () => []),
    testSeerr: vi.fn(async () => ({ Ok: true, Version: '3.5.1', Error: null })),
    getSeerrUsers: vi.fn(async () => ({ JellyfinServerName: null, SameJellyfinServer: null, Unmapped: [] })),
    getPushStatus: vi.fn(async () => ({
      Devices: 0,
      Users: 0,
      Running: true,
      WebhookPath: 'Lumen/Push/Seerr',
    })),
    resetPushKeys: vi.fn(async () => ({
      Devices: 0,
      Users: 0,
      Running: true,
      WebhookPath: 'Lumen/Push/Seerr',
    })),
    serverUrl: vi.fn((path: string) => `https://jf.example/${path}`),
    testTrakt: vi.fn(async () => ({ Ok: true, TopMovie: 'Inception', Error: null })),
    checkForUpdates: vi.fn(async () => update()),
    installUpdate: vi.fn(async () => update({ UpdateAvailable: false, RestartPending: true })),
    restartServer: vi.fn(async () => undefined),
    serverState: vi.fn(async () => ({ up: true as const, restartPending: false })),
    getStorage: vi.fn(async () => ({ State: 'Computing' as const, Report: null, Error: null })),
    refreshStorage: vi.fn(async () => ({ State: 'Computing' as const, Report: null, Error: null })),
    getOptimizePreview: vi.fn(async () => ({ State: 'Computing' as const, Preview: null, Error: null })),
    getOptimizeStatus: vi.fn(async () => optimizeIdle),
    startOptimize: vi.fn(async () => ({ ok: true as const, status: optimizeIdle })),
    stopOptimize: vi.fn(async () => ({ ok: true as const, status: optimizeIdle })),
    undoOptimize: vi.fn(async () => ({ ok: true as const, status: optimizeIdle })),
    compareOptimized: vi.fn(),
    retryOptimize: vi.fn(async () => ({ ok: true as const, status: optimizeIdle })),
    redoOptimize: vi.fn(async () => ({ ok: true as const, status: optimizeIdle })),
    getOriginalsDue: vi.fn(async () => ({ Count: 0, Size: 0 })),
    deleteOptimizeOriginals: vi.fn(async () => ({ Deleted: 0, Freed: 0, Problems: [] })),
    holdReplacedOriginals: vi.fn(async () => ({ Deleted: 0, Freed: 0, Problems: [] })),
    keepHeldOriginals: vi.fn(async () => ({ ok: false as const, errors: [] })),
    ...overrides,
  };
}

// The open tab is remembered for a reload in sessionStorage: each test starts on Settings.
beforeEach(() => sessionStorage.clear());

describe('AdminApp updates', () => {
  it("checks on open from Jellyfin's Plugins page, installs the update and restarts Jellyfin", async () => {
    const api = fakeApi();
    const confirm = vi.fn(() => true);
    const reload = vi.fn();
    render(
      <AdminApp
        api={api}
        confirm={confirm}
        reload={reload}
        hash="#/configurationpage?name=Lumen&check=updates"
      />,
    );

    expect(await screen.findByText('Lumen 0.3.3 is available.')).toBeInTheDocument();
    // The release's CHANGELOG entry, as headings and items.
    expect(screen.getByRole('heading', { name: 'Added' })).toBeInTheDocument();
    expect(screen.getByText('The scrollbar stays when a menu opens.')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Install update' }));

    await waitFor(() => expect(api.installUpdate).toHaveBeenCalledWith('0.3.3'));
    expect(
      await screen.findByText(/Lumen 0.3.3 is installed. Restart Jellyfin to finish./),
    ).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Restart now' }));

    expect(confirm).toHaveBeenCalled();
    await waitFor(() => expect(api.restartServer).toHaveBeenCalled());
    expect(await screen.findByText(/Restarting Jellyfin/)).toBeInTheDocument();
    // Once Jellyfin is back (here at the first check), the page reloads to run the new version.
    await waitFor(() => expect(reload).toHaveBeenCalled(), { timeout: 4000 });
  }, 15_000); // several waits in a row: slow only under heavy parallel load

  it('checks only when asked, and says when Lumen is up to date', async () => {
    const api = fakeApi({
      checkForUpdates: vi.fn(async () =>
        update({ Latest: '0.3.2', UpdateAvailable: false, ListedByJellyfin: false }),
      ),
    });
    render(<AdminApp api={api} hash="#/configurationpage?name=Lumen" />);

    fireEvent.click(await screen.findByRole('button', { name: 'Check for updates' }));
    expect(api.checkForUpdates).toHaveBeenCalledTimes(1);
    expect(await screen.findByText(/Lumen 0.3.2 is the latest version./)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Install update' })).toBeNull();
    // Jellyfin can't auto-update Lumen without its repository.
    expect(screen.getByText(/Manage Repositories/)).toBeInTheDocument();
  });

  it('says so when the check fails', async () => {
    const api = fakeApi({ checkForUpdates: vi.fn(async () => Promise.reject(new Error('offline'))) });
    render(<AdminApp api={api} hash="#/configurationpage?name=Lumen&check=updates" />);

    expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't check for updates");
  });
});

describe('AdminApp', () => {
  it('never shows the Seerr key, keeps it on save, and sends a newly typed one', async () => {
    const api = fakeApi({
      getConfig: vi.fn(async () => ({
        ...config(),
        RequestsEnabled: true,
        SeerrUrl: 'http://seerr:5055',
        SeerrApiKeySet: true,
      })),
    });
    render(<AdminApp api={api} />);

    const key = await screen.findByLabelText('Seerr API key');
    expect(key).toHaveValue('');
    expect(key).toHaveAttribute('placeholder', '••••••••••••••••');
    await waitFor(() =>
      expect(key).toHaveAccessibleDescription('Saved. To replace it: Seerr → Settings → General'),
    );
    // Some other change: the key field left blank keeps the saved key.
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].SeerrApiKey ?? '').toBe('');

    fireEvent.input(screen.getByLabelText('Seerr API key'), { target: { value: 'new-key' } });
    // The hint describes the saved key, not the one being typed.
    await waitFor(() => expect(key).toHaveAccessibleDescription('Seerr → Settings → General'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(2));
    expect(vi.mocked(api.saveConfig).mock.calls[1]![0].SeerrApiKey).toBe('new-key');
  });

  it('toggles a switch with Enter, a remote’s OK, instead of saving the form', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);
    const toggle = await screen.findByRole('switch', { name: 'Replace the home screen' });
    const was = (toggle as HTMLInputElement).checked;
    expect(fireEvent.keyDown(toggle, { key: 'Enter' })).toBe(false); // not left to submit the form
    expect((toggle as HTMLInputElement).checked).toBe(!was);
    expect(api.saveConfig).not.toHaveBeenCalled();
  });

  it('saves letting hero trailers finish, offered only while trailer previews are on', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    const toggle = await screen.findByRole('switch', { name: /Let trailers finish before the next slide/ });
    expect(toggle).not.toBeChecked();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('switch', { name: /Play muted trailer previews/ }));
    expect(screen.queryByRole('switch', { name: /Let trailers finish/ })).toBeNull();
    fireEvent.click(screen.getByRole('switch', { name: /Play muted trailer previews/ }));
    expect(screen.getByRole('switch', { name: /Let trailers finish/ })).toBeChecked();

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].HeroWaitForTrailer).toBe(true);
  });

  it('saves using online trailers: off unless turned on, under trailer previews, saying what the browser loads', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    const toggle = await screen.findByRole('switch', {
      name: /Use online trailers when there's no local one \(IMDb, then YouTube\)/,
    });
    expect(toggle).not.toBeChecked(); // a server from before the setting doesn't say: off
    expect(
      screen.getByText(
        /loads the trailer from IMDb's video servers \(imdb-video\.media-imdb\.com\), or else YouTube's/,
      ),
    ).toBeInTheDocument();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('switch', { name: /Play muted trailer previews/ }));
    expect(screen.queryByRole('switch', { name: /Use online trailers/ })).toBeNull();
    fireEvent.click(screen.getByRole('switch', { name: /Play muted trailer previews/ }));
    expect(screen.getByRole('switch', { name: /Use online trailers/ })).toBeChecked();

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].YouTubeTrailers).toBe(true);
  });

  it("saves the web app speed-up, on when the server doesn't say", async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    const toggle = await screen.findByRole('switch', { name: /Load Jellyfin's web app faster/ });
    expect(toggle).toBeChecked();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].OptimizeWebClientFiles).toBe(false);
  });

  it("saves the home-screen name choice, off when the server doesn't say", async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    const toggle = await screen.findByRole('switch', { name: /Name the home-screen app after this server/ });
    expect(toggle).not.toBeChecked();
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].AppNameFromServer).toBe(true);
  });

  it("saves the public address for QR codes, and says when it isn't one", async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    const field = await screen.findByRole('textbox', { name: 'Public address for QR codes' });
    expect(field).toHaveValue('');
    fireEvent.input(field, { target: { value: 'jellyfin.example.com' } });
    expect(field).toHaveAttribute('aria-invalid', 'true');
    expect(field).toHaveAccessibleDescription(/http:\/\/ or https:\/\//);
    fireEvent.input(field, { target: { value: 'http://tv.tail1234.ts.net:8096/jf' } });
    expect(field).not.toHaveAttribute('aria-invalid');
    expect(field).toHaveAccessibleDescription(
      /QR codes will open: http:\/\/tv\.tail1234\.ts\.net:8096\/jf\/web\/#\/quickconnect$/,
    );
    // Copied from the address bar, with jellyfin-web's /web/: what the QR code opens shows it's dropped.
    fireEvent.input(field, { target: { value: 'http://tv.tail1234.ts.net:8096/jf/web/' } });
    expect(field).not.toHaveAttribute('aria-invalid');
    expect(field).toHaveAccessibleDescription(
      /open: http:\/\/tv\.tail1234\.ts\.net:8096\/jf\/web\/#\/quickconnect$/,
    );
    fireEvent.input(field, { target: { value: 'http://tv.tail1234.ts.net:8096/jf/web/#/home' } });
    expect(field).toHaveValue('http://tv.tail1234.ts.net:8096/jf/web/');
    expect(field).not.toHaveAttribute('aria-invalid');
    fireEvent.input(field, { target: { value: 'http://tv.tail1234.ts.net:8096/jf' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].QuickConnectAddress).toBe(
      'http://tv.tail1234.ts.net:8096/jf',
    );
  });

  it('tests the Seerr connection with the typed address and key', async () => {
    const api = fakeApi({
      testSeerr: vi.fn(async () => ({ Ok: false, Version: null, Error: 'Seerr rejected the API key.' })),
    });
    render(<AdminApp api={api} />);

    fireEvent.input(await screen.findByLabelText('Seerr address'), {
      target: { value: 'http://seerr:5055' },
    });
    fireEvent.input(screen.getByLabelText('Seerr API key'), { target: { value: 'k1' } });
    fireEvent.click(screen.getByRole('button', { name: 'Test connection' }));

    expect(await screen.findByText('Seerr rejected the API key.')).toBeInTheDocument();
    expect(api.testSeerr).toHaveBeenCalledWith('http://seerr:5055', 'k1');
  });

  it('saves a typed Trakt key, and removing the saved one sends the clear flag', async () => {
    const api = fakeApi({ getConfig: vi.fn(async () => ({ ...config(), TraktClientIdSet: true })) });
    render(<AdminApp api={api} />);

    const field = await screen.findByLabelText('Trakt API key');
    expect(field).toHaveAttribute('type', 'password');
    expect(field).toHaveAttribute('placeholder', '••••••••••••••••');
    fireEvent.click(screen.getByRole('button', { name: 'Remove key' }));
    expect(field).toHaveAttribute('placeholder', 'Paste the Client ID');
    expect(screen.getByText('The key will be removed when you save.')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0]).toMatchObject({
      TraktClientId: '',
      ClearTraktClientId: true,
    });
  });

  it('explains when Seerr is linked to a different Jellyfin server instead of suggesting an import', async () => {
    const api = fakeApi({
      getConfig: vi.fn(async () => ({
        ...config(),
        RequestsEnabled: true,
        SeerrUrl: 'http://seerr:5055',
        SeerrApiKeySet: true,
      })),
      getSeerrUsers: vi.fn(async () => ({
        JellyfinServerName: 'Main',
        SameJellyfinServer: false,
        Unmapped: [{ Id: 'u2', Name: 'kid' }],
      })),
    });
    render(<AdminApp api={api} />);

    expect(await screen.findByText('Seerr is linked to a different Jellyfin server')).toBeInTheDocument();
    expect(screen.getByText(/Seerr uses “Main”/)).toBeInTheDocument();
    expect(screen.queryByText('Users without a Seerr account')).toBeNull();
  });

  describe('notifications', () => {
    const withSeerr = (overrides: Partial<AdminApi> = {}) =>
      fakeApi({
        getConfig: vi.fn(async () => ({
          ...config(),
          RequestsEnabled: true,
          SeerrUrl: 'http://seerr:5055',
          SeerrApiKeySet: true,
        })),
        ...overrides,
      });

    it('stay out of the Requests card until Seerr is set up', async () => {
      const api = fakeApi();
      render(<AdminApp api={api} />);

      await screen.findByText('Requests');
      expect(api.getPushStatus).not.toHaveBeenCalled();
      expect(screen.queryByRole('button', { name: 'Reset notification keys' })).toBeNull();
    });

    it('show how many devices have them on and how the last one went', async () => {
      const api = withSeerr({
        getPushStatus: vi.fn(async () => ({
          Devices: 3,
          Users: 2,
          Running: true,
          LastSend: { At: '2026-11-12T18:00:00Z', Kind: 'ready', Sent: 2, Gone: 1, Rejected: 0, Failed: 0 },
          WebhookPath: 'Lumen/Push/Seerr',
          WebhookSecret: 'hook-secret',
        })),
      });
      render(<AdminApp api={api} />);

      expect(await screen.findByText('3 devices of 2 users have notifications on.')).toBeInTheDocument();
      expect(
        screen.getByText(
          /A “ready to watch” notification was sent to 2 devices \(.+\); 1 device couldn't be reached\./,
        ),
      ).toBeInTheDocument();
      // What Seerr's webhook needs: this server's address for it, and the secret.
      expect(screen.getByText('https://jf.example/Lumen/Push/Seerr')).toBeInTheDocument();
      expect(screen.getByText('hook-secret')).toBeInTheDocument();
    });

    it('say so when nothing was sent yet, or the last one failed, or the job is down', async () => {
      const api = withSeerr();
      const { unmount } = render(<AdminApp api={api} />);
      expect(await screen.findByText('No device has notifications on yet.')).toBeInTheDocument();
      expect(screen.getByText('Nothing has been sent since Jellyfin started.')).toBeInTheDocument();
      unmount();

      render(
        <AdminApp
          api={withSeerr({
            getPushStatus: vi.fn(async () => ({
              Devices: 1,
              Users: 1,
              Running: false,
              LastSend: {
                At: '2026-11-12T18:00:00Z',
                Kind: 'test',
                Sent: 0,
                Gone: 0,
                Rejected: 1,
                Failed: 0,
                Status: 403,
              },
              WebhookPath: 'Lumen/Push/Seerr',
            })),
          })}
        />,
      );
      expect(await screen.findByText('1 device of 1 user has notifications on.')).toBeInTheDocument();
      expect(
        screen.getByText(/A test wasn't delivered \(.+\): the push service refused it \(403\)\./),
      ).toBeInTheDocument();
      expect(screen.getByText('The notification job isn’t running. Restart Jellyfin.')).toBeInTheDocument();
    });

    it('reset the keys only after a confirmation, and show the new state', async () => {
      const confirm = vi.fn(() => false);
      const api = withSeerr({
        getPushStatus: vi.fn(async () => ({
          Devices: 2,
          Users: 1,
          Running: true,
          WebhookPath: 'Lumen/Push/Seerr',
          WebhookSecret: 'old-secret',
        })),
        resetPushKeys: vi.fn(async () => ({
          Devices: 0,
          Users: 0,
          Running: true,
          WebhookPath: 'Lumen/Push/Seerr',
          WebhookSecret: 'new-secret',
        })),
      });
      render(<AdminApp api={api} confirm={confirm} />);

      fireEvent.click(await screen.findByRole('button', { name: 'Reset notification keys' }));
      expect(confirm).toHaveBeenCalledWith(
        expect.stringContaining('Every device stops getting notifications'),
      );
      expect(api.resetPushKeys).not.toHaveBeenCalled();

      confirm.mockReturnValue(true);
      fireEvent.click(screen.getByRole('button', { name: 'Reset notification keys' }));

      expect(await screen.findByText('No device has notifications on yet.')).toBeInTheDocument();
      expect(screen.getByText('new-secret')).toBeInTheDocument();
      expect(screen.queryByText('old-secret')).toBeNull();
    });
  });

  it('lists users without a Seerr account once requests are set up', async () => {
    const api = fakeApi({
      getConfig: vi.fn(async () => ({
        ...config(),
        RequestsEnabled: true,
        SeerrUrl: 'http://seerr:5055',
        SeerrApiKeySet: true,
      })),
      getSeerrUsers: vi.fn(async () => ({
        JellyfinServerName: 'Home',
        SameJellyfinServer: true,
        Unmapped: [{ Id: 'u2', Name: 'kid' }],
      })),
    });
    render(<AdminApp api={api} />);

    expect(await screen.findByText('kid')).toBeInTheDocument();
    expect(screen.getByText('Users without a Seerr account')).toBeInTheDocument();
  });

  it('lists sections in order and saves a reordered list', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);

    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
    const saved = vi.mocked(api.saveConfig).mock.calls[0]![0];
    expect(saved.Sections.map((s) => s.Id)).toEqual(['s2', 's1']);
    expect(saved.HeroSource).toBe('RecentlyAdded');
    expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');
  });

  it('adds a section with defaults', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} newId={() => 'new1'} />);

    await screen.findByText('Genre rows');
    // Genre rows are already on the home screen, and once is enough: out of the list first.
    fireEvent.click(screen.getByRole('button', { name: 'Remove Genre rows' }));
    fireEvent.click(screen.getByRole('button', { name: /^Section type to add:/ }));
    fireEvent.click(screen.getByRole('option', { name: 'Genre rows' }));
    // The chosen type explains itself before it's added.
    expect(screen.getAllByText('A row per genre the viewer likes.').length).toBeGreaterThan(0);
    fireEvent.click(screen.getByRole('button', { name: 'Add' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].Sections[1]).toEqual({
      Id: 'new1',
      Type: 'Genre',
      Enabled: true,
      Title: null,
      Params: [{ Name: 'genreCount', Value: '3' }],
    });
  });

  it('offers a section type only useful once as "already added" while it is on the home screen', async () => {
    const api = fakeApi({
      getConfig: vi.fn(async () => ({
        ...config(),
        Sections: [
          ...config().Sections,
          { Id: 's3', Type: 'RecentlyAdded', Enabled: true, Title: null, Params: [] },
        ],
      })),
    });
    render(<AdminApp api={api} newId={() => 'new1'} />);
    await screen.findByText('Genre rows');
    const open = () => fireEvent.click(screen.getByRole('button', { name: /^Section type to add:/ }));

    open();
    const continueWatching = screen.getByRole('option', { name: 'Continue Watching (already added)' });
    expect(continueWatching).toHaveAttribute('aria-disabled', 'true');
    expect(screen.getByRole('option', { name: 'Genre rows (already added)' })).toHaveAttribute(
      'aria-disabled',
      'true',
    );
    // One that picks a library can be added again, for another library.
    expect(screen.getByRole('option', { name: 'Recently Added' })).not.toHaveAttribute('aria-disabled');
    fireEvent.click(continueWatching);
    expect(screen.getByRole('listbox')).toBeInTheDocument(); // still open: nothing was picked
    expect(screen.getByRole('button', { name: 'Add' })).toBeDisabled();
    fireEvent.click(screen.getByRole('option', { name: 'Recently Added' }));
    fireEvent.click(screen.getByRole('button', { name: 'Add' }));

    // Removed, it's addable again.
    fireEvent.click(screen.getByRole('button', { name: 'Remove Continue Watching' }));
    open();
    fireEvent.click(screen.getByRole('option', { name: 'Continue Watching' }));
    fireEvent.click(screen.getByRole('button', { name: 'Add' }));
    open();
    expect(screen.getByRole('option', { name: 'Continue Watching (already added)' })).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].Sections.map((s) => s.Type)).toEqual([
      'Genre',
      'RecentlyAdded',
      'RecentlyAdded',
      'ContinueWatching',
    ]);
  });

  it('still loads, edits and saves a config that already has a section twice', async () => {
    const twice = [
      { Id: 'a', Type: 'ContinueWatching', Enabled: true, Title: null, Params: [] },
      { Id: 'b', Type: 'ContinueWatching', Enabled: true, Title: 'Again', Params: [] },
    ];
    const api = fakeApi({ getConfig: vi.fn(async () => ({ ...config(), Sections: twice })) });
    render(<AdminApp api={api} />);
    await screen.findByText('Again');
    fireEvent.click(screen.getByRole('switch', { name: 'Show Again' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].Sections).toEqual([
      twice[0],
      { ...twice[1], Enabled: false },
    ]);
  });

  it('shows server validation errors', async () => {
    const api = fakeApi({
      saveConfig: vi.fn(async () => ({
        ok: false as const,
        errors: ['Accent color must look like #RRGGBB.'],
      })),
    });
    render(<AdminApp api={api} />);

    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('Accent color must look like #RRGGBB.');
  });

  it('sends back which settings it loaded, and keeps the changes with the reason when they have changed since', async () => {
    const stale =
      "Lumen's settings were changed somewhere else after this page loaded (another tab, or another admin). Reload the page to see them, then make your change again.";
    const api = fakeApi({
      getConfig: vi.fn(async () => ({ ...config(), SettingsRevision: 7 })),
      saveConfig: vi.fn(async () => ({ ok: false as const, errors: [stale] })),
    });
    const { container } = render(<AdminApp api={api} />);

    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(stale);
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].SettingsRevision).toBe(7);
    // Nothing was saved, and nothing the admin did is thrown away.
    expect(container.querySelector('.lmna-savebar')).toHaveClass('is-shown');
    expect(api.getConfig).toHaveBeenCalledTimes(1);
  });

  it('shows the collection picker only for the collection hero source', async () => {
    render(<AdminApp api={fakeApi()} />);

    await screen.findByText('Genre rows');
    expect(screen.queryByRole('button', { name: /^Collection:/ })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Source: Recently added' }));
    fireEvent.click(screen.getByRole('option', { name: 'A collection' }));
    expect(screen.getByRole('button', { name: 'Collection: (none)' })).toBeInTheDocument();
  });

  it('keeps password managers out of the Seerr fields', async () => {
    render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');

    const key = screen.getByLabelText('Seerr API key');
    expect(key).toHaveAttribute('autocomplete', 'new-password');
    expect(key).toHaveAttribute('data-1p-ignore', 'true');
    expect(screen.getByLabelText('Seerr address')).toHaveAttribute('autocomplete', 'off');
  });

  it('reports load failures', async () => {
    render(<AdminApp api={fakeApi({ getConfig: vi.fn(() => Promise.reject(new Error('x'))) })} />);

    expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't load Lumen settings");
  });

  describe('failure handling', () => {
    it('keeps the form when one lookup fails, and says which lists are missing', async () => {
      const api = fakeApi({
        getPlaylists: vi.fn(() => Promise.reject(new Error('x'))),
        getCollections: vi.fn(() => Promise.reject(new Error('x'))),
      });
      render(<AdminApp api={api} />);

      expect(await screen.findByText('Genre rows')).toBeInTheDocument();
      expect(
        screen.getByText(/Couldn't load the collections and playlists to choose from/),
      ).toBeInTheDocument();
      // Nothing to save: the save bar is down, and Save with it.
      expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    });

    it('says on the Optimize tab that the libraries could not be loaded, not that there are none', async () => {
      const api = fakeApi({ getLibraries: vi.fn(() => Promise.reject(new Error('x'))) });
      render(<AdminApp api={api} />);
      await screen.findByText('Genre rows');

      fireEvent.click(screen.getByRole('tab', { name: 'Optimize' }));
      const group = await screen.findByRole('group', { name: 'Libraries to optimize' });

      expect(group).toHaveTextContent('Couldn’t load the libraries to choose from');
      expect(group).not.toHaveTextContent('Jellyfin has no video libraries');
    });

    it('still fails the page when the section types fail', async () => {
      render(<AdminApp api={fakeApi({ getSectionTypes: vi.fn(() => Promise.reject(new Error('x'))) })} />);

      expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't load Lumen settings");
    });

    it('reports a save that throws', async () => {
      const api = fakeApi({ saveConfig: vi.fn(() => Promise.reject(new Error('x'))) });
      render(<AdminApp api={api} />);

      await screen.findByText('Genre rows');
      move('Continue Watching', 'down');
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));

      expect(await screen.findByRole('alert')).toHaveTextContent('Saving failed. Check the server log.');
      expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
    });

    it('says saved, not "Saving failed", when only the reload after a save fails', async () => {
      const getConfig = vi.fn(async () => config());
      const api = fakeApi({ getConfig });
      render(<AdminApp api={api} />);

      await screen.findByText('Genre rows');
      getConfig.mockRejectedValueOnce(new Error('x'));
      move('Continue Watching', 'down');
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));

      expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');
      expect(screen.getByText(/Settings saved, but they couldn't be reloaded/)).toBeInTheDocument();
      expect(screen.queryByRole('alert')).toBeNull();
      expect(api.saveConfig).toHaveBeenCalledTimes(1);
    });

    it('after a save it couldn’t reload, makes the next save from the settings that save made', async () => {
      const getConfig = vi.fn(async () => ({ ...config(), SettingsRevision: 7 }));
      const api = fakeApi({ getConfig });
      render(<AdminApp api={api} />);

      await screen.findByText('Genre rows');
      getConfig.mockRejectedValueOnce(new Error('x'));
      move('Continue Watching', 'down');
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');

      fireEvent.click(screen.getByRole('switch', { name: 'Replace the home screen' }));
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));

      await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(2));
      expect(vi.mocked(api.saveConfig).mock.calls.map(([sent]) => sent.SettingsRevision)).toEqual([7, 8]);
    });

    it('after a save it couldn’t reload, shows the keys as saved, and compares later changes with what was sent', async () => {
      const getConfig = vi.fn(async () => config());
      const api = fakeApi({ getConfig });
      const { container } = render(<AdminApp api={api} />);

      const key = await screen.findByLabelText('Seerr API key');
      getConfig.mockRejectedValueOnce(new Error('x'));
      fireEvent.input(key, { target: { value: 'new-key' } });
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');

      // The key is the server's now: the field is blank, and says one is saved.
      expect(key).toHaveValue('');
      expect(key).toHaveAttribute('placeholder', '••••••••••••••••');
      const toggle = screen.getByRole('switch', { name: 'Replace the home screen' });
      fireEvent.click(toggle);
      expect(container.querySelector('.lmna-savebar')).toHaveClass('is-shown');
      fireEvent.click(toggle);
      expect(screen.getByRole('status')).toHaveTextContent('');
    });

    it('does nothing when the reset is not confirmed', async () => {
      const api = fakeApi();
      render(<AdminApp api={api} confirm={() => false} />);

      await screen.findByText('Genre rows');
      fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));

      expect(api.reset).not.toHaveBeenCalled();
    });

    it('reloads the settings after a reset', async () => {
      const getConfig = vi.fn(async () => config());
      const api = fakeApi({ getConfig });
      render(<AdminApp api={api} confirm={() => true} />);

      await screen.findByText('Genre rows');
      getConfig.mockResolvedValueOnce({ ...config(), Sections: [] });
      fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));

      await waitFor(() => expect(screen.queryByText('Genre rows')).toBeNull());
      expect(api.reset).toHaveBeenCalledTimes(1);
      expect(screen.getByRole('button', { name: 'Reset to defaults' })).toBeEnabled();
      expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    });

    it('reports a failed reset and keeps the form', async () => {
      const api = fakeApi({ reset: vi.fn(() => Promise.reject(new Error('x'))) });
      render(<AdminApp api={api} confirm={() => true} />);

      await screen.findByText('Genre rows');
      fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));

      expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't reset the settings.");
      expect(screen.getByText('Genre rows')).toBeInTheDocument();
      expect(screen.getByRole('button', { name: 'Reset to defaults' })).toBeEnabled();
    });

    it('says the reset worked when only the reload after it fails', async () => {
      const getConfig = vi.fn(async () => config());
      render(<AdminApp api={fakeApi({ getConfig })} confirm={() => true} />);

      await screen.findByText('Genre rows');
      getConfig.mockRejectedValueOnce(new Error('x'));
      fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));

      expect(await screen.findByRole('alert')).toHaveTextContent(
        "Lumen settings were reset to their defaults, but they couldn't be reloaded.",
      );
    });
  });
});

describe('AdminApp save bar', () => {
  const bar = (container: Element): HTMLElement => container.querySelector<HTMLElement>('.lmna-savebar')!;
  const expectHidden = (container: Element): void => {
    expect(bar(container)).not.toHaveClass('is-shown');
    expect(bar(container)).toHaveAttribute('aria-hidden', 'true');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  };
  const expectShown = (container: Element): void => {
    expect(bar(container)).toHaveClass('is-shown');
    expect(bar(container)).not.toHaveAttribute('aria-hidden');
  };

  it('stays down with nothing to save, comes up with a change, says saved, then goes down again', async () => {
    let finishSave: () => void = () => undefined;
    const api = fakeApi({
      saveConfig: vi.fn(
        () => new Promise<{ ok: true }>((resolve) => (finishSave = () => resolve({ ok: true }))),
      ),
    });
    const { container } = render(<AdminApp api={api} savedFor={50} />);
    await screen.findByText('Genre rows');
    expectHidden(container);
    // Reset to defaults doesn't need the bar.
    expect(screen.getByRole('button', { name: 'Reset to defaults' })).toBeEnabled();

    move('Continue Watching', 'down');
    expectShown(container);
    expect(screen.getByRole('status')).toHaveTextContent('Unsaved changes');

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Saving…'));
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
    expectShown(container);

    finishSave();
    expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');
    expect(bar(container).querySelector('.lmn-icon, svg')).not.toBeNull();
    expectShown(container);
    // Nothing left to save.
    expect(bar(container).querySelector('button')).toBeNull();
    await waitFor(() => expectHidden(container));
  });

  it('stays up with the problem when a save fails', async () => {
    const api = fakeApi({
      saveConfig: vi.fn(async () => ({
        ok: false as const,
        errors: ['Accent color must look like #RRGGBB.', 'Hero count must be between 1 and 10.'],
      })),
    });
    const { container } = render(<AdminApp api={api} savedFor={20} />);
    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await screen.findByRole('alert');
    expect(bar(container)).toHaveTextContent(
      "2 problems need fixing. They're listed at the top of the page.",
    );
    // The alert at the top reads the problems out; the bar's live region doesn't repeat them.
    expect(screen.getByRole('status')).toHaveTextContent('');
    await new Promise((r) => setTimeout(r, 60));
    expectShown(container);
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
  });

  it('shows a failed reset next to Reset, not in the bar, when nothing was changed', async () => {
    const api = fakeApi({ reset: vi.fn(() => Promise.reject(new Error('x'))) });
    const { container } = render(<AdminApp api={api} confirm={() => true} />);
    await screen.findByText('Genre rows');
    fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));

    await screen.findByRole('alert');
    expectHidden(container);
    expect(container.querySelector('.lmna-reset')).toHaveTextContent(
      "Couldn't reset the settings. Check the server log.",
    );
  });

  it('shows a failed reset as a problem, not a success, right after a save', async () => {
    const api = fakeApi({ reset: vi.fn(() => Promise.reject(new Error('x'))) });
    const { container } = render(<AdminApp api={api} confirm={() => true} savedFor={10_000} />);
    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');

    fireEvent.click(screen.getByRole('button', { name: 'Reset to defaults' }));
    await screen.findByRole('alert');
    expect(bar(container)).toHaveTextContent("Couldn't reset the settings. Check the server log.");
    expect(bar(container).querySelector('.lmna-savebar__status--error')).not.toBeNull();
    expect(bar(container).querySelector('.lmna-savebar__status--ok')).toBeNull();
  });

  it('keeps its live region in the page while the bar is down', async () => {
    const { container } = render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');
    const status = screen.getByRole('status');
    expect(bar(container).contains(status)).toBe(false);
    move('Continue Watching', 'down');
    expect(screen.getByRole('status')).toBe(status);
    expect(status).toHaveTextContent('Unsaved changes');
  });

  it('removes its Ctrl+S listener once jellyfin-web has dropped the page', async () => {
    const remove = vi.spyOn(document, 'removeEventListener');
    const { container } = render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');
    container.remove(); // jellyfin-web drops old pages without unmounting
    fireEvent.keyDown(document, { key: 'x' });
    expect(remove).toHaveBeenCalledWith('keydown', expect.any(Function));
    remove.mockRestore();
  });

  it('puts focus on the heading when the bar goes down with focus in it', async () => {
    const { container } = render(<AdminApp api={fakeApi()} savedFor={20} />);
    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    const save = screen.getByRole('button', { name: 'Save' });
    save.focus();
    fireEvent.click(save);

    await waitFor(() => expectHidden(container));
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Lumen' })).toHaveFocus());
  });

  it('discards unsaved changes: the settings as loaded, the bar down and focus on the heading, nothing saved', async () => {
    const api = fakeApi();
    const { container } = render(<AdminApp api={api} />);
    await screen.findByText('Genre rows');
    const names = () =>
      [...container.querySelectorAll('.lmna-section__name')].map((n) => n.firstChild?.textContent);
    expect(names()).toEqual(['Continue Watching', 'Genre rows']);
    // No Discard with nothing to discard.
    expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull();

    move('Continue Watching', 'down');
    fireEvent.input(screen.getByLabelText('Seerr address'), { target: { value: 'http://typo' } });
    expect(names()).toEqual(['Genre rows', 'Continue Watching']);
    const discard = screen.getByRole('button', { name: 'Discard' });
    discard.focus();
    fireEvent.click(discard);

    expect(names()).toEqual(['Continue Watching', 'Genre rows']);
    expect(screen.getByLabelText('Seerr address')).toHaveValue('');
    expectHidden(container);
    expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull();
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Lumen' })).toHaveFocus());
    expect(api.saveConfig).not.toHaveBeenCalled();
  });

  it("discards a failed save's changes and its problems, back to what was last saved", async () => {
    const saveConfig = vi
      .fn<AdminApi['saveConfig']>()
      .mockResolvedValueOnce({ ok: true })
      .mockResolvedValueOnce({ ok: false, errors: ['Accent color must look like #RRGGBB.'] });
    // The server hands back what was saved.
    let stored = config();
    const api = fakeApi({
      getConfig: vi.fn(async () => stored),
      saveConfig: vi.fn(async (c: LumenConfig) => {
        const result = await saveConfig(c);
        if (result.ok) stored = c;
        return result;
      }),
    });
    const { container } = render(<AdminApp api={api} savedFor={10} />);
    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expectHidden(container));

    move('Genre rows', 'down');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByRole('alert');
    fireEvent.click(screen.getByRole('button', { name: 'Discard' }));

    expect(screen.queryByRole('alert')).toBeNull();
    expectHidden(container);
    // The order saved first, not the one loaded at the start.
    expect([...container.querySelectorAll('.lmna-section__label')].map((n) => n.textContent)).toEqual([
      'Genre rows',
      'Continue Watching',
    ]);
  });

  it('starts sections with state of their own afresh on Discard (a Seerr test result, a section type picked)', async () => {
    const { container } = render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');
    fireEvent.input(screen.getByLabelText('Seerr address'), { target: { value: 'http://seerr:5055' } });
    fireEvent.click(screen.getByRole('button', { name: 'Test connection' }));
    expect(await screen.findByText('Connected to Seerr 3.5.1')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /^Section type to add:/ }));
    fireEvent.click(screen.getByRole('option', { name: 'Recently Added' }));
    expect(screen.getByRole('button', { name: 'Add' })).toBeEnabled();

    fireEvent.click(screen.getByRole('button', { name: 'Discard' }));
    expectHidden(container);
    expect(screen.queryByText('Connected to Seerr 3.5.1')).toBeNull();
    expect(screen.getByRole('button', { name: /^Section type to add:/ })).toHaveAccessibleName(
      'Section type to add: Choose a section to add…',
    );
    expect(screen.getByRole('button', { name: 'Add' })).toBeDisabled();
  });

  it('saves on Ctrl+S or Cmd+S while the page is showing and there are changes', async () => {
    const api = fakeApi();
    const { container } = render(<AdminApp api={api} />);
    await screen.findByText('Genre rows');
    // jsdom has no layout: say the form is on screen (offsetParent is null for a hidden page).
    const form = container.querySelector('form')!;
    let onScreen = true;
    Object.defineProperty(form, 'offsetParent', { get: () => (onScreen ? document.body : null) });

    const clean = new KeyboardEvent('keydown', { key: 's', ctrlKey: true, bubbles: true, cancelable: true });
    document.dispatchEvent(clean);
    expect(clean.defaultPrevented).toBe(true); // not the browser's "Save page as"
    expect(api.saveConfig).not.toHaveBeenCalled();

    move('Continue Watching', 'down');
    onScreen = false; // another dashboard page is showing
    fireEvent.keyDown(document, { key: 's', ctrlKey: true });
    expect(api.saveConfig).not.toHaveBeenCalled();

    onScreen = true;
    fireEvent.keyDown(document, { key: 's', metaKey: true });
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(await screen.findByRole('status')).toHaveTextContent('Settings saved.');
  });
});

describe('AdminApp unsaved changes', () => {
  const shown = (container: Element): boolean =>
    container.querySelector('.lmna-savebar')!.classList.contains('is-shown');

  it('go away when a change is undone by hand: a switch, a section moved, a value typed and deleted', async () => {
    const { container } = render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');

    const toggle = screen.getByRole('switch', { name: 'Replace the home screen' });
    fireEvent.click(toggle);
    expect(shown(container)).toBe(true);
    fireEvent.click(toggle);
    expect(shown(container)).toBe(false);
    expect(screen.getByRole('status')).toHaveTextContent('');

    move('Continue Watching', 'down');
    expect(shown(container)).toBe(true);
    move('Continue Watching', 'up');
    expect(shown(container)).toBe(false);

    // The server sent no address at all; the field sends '' once emptied.
    const address = screen.getByLabelText('Seerr address');
    fireEvent.input(address, { target: { value: 'http://seerr:5055' } });
    expect(shown(container)).toBe(true);
    fireEvent.input(address, { target: { value: '' } });
    expect(shown(container)).toBe(false);
  });

  it('go away when a Seerr or Trakt key is typed and cleared again', async () => {
    const api = fakeApi({
      getConfig: vi.fn(async () => ({ ...config(), SeerrApiKeySet: true, TraktClientIdSet: true })),
    });
    const { container } = render(<AdminApp api={api} />);
    for (const label of ['Seerr API key', 'Trakt API key']) {
      const field = await screen.findByLabelText(label);
      fireEvent.input(field, { target: { value: 'secret' } });
      expect(shown(container)).toBe(true);
      fireEvent.input(field, { target: { value: '' } });
      expect(shown(container)).toBe(false);
    }
    // Removing the saved Trakt key is a change.
    fireEvent.click(screen.getByRole('button', { name: 'Remove key' }));
    expect(shown(container)).toBe(true);
  });

  it('leave Ctrl+S doing nothing once undone', async () => {
    const api = fakeApi();
    const { container } = render(<AdminApp api={api} />);
    await screen.findByText('Genre rows');
    Object.defineProperty(container.querySelector('form')!, 'offsetParent', { get: () => document.body });
    const toggle = screen.getByRole('switch', { name: 'Replace the home screen' });
    fireEvent.click(toggle);
    fireEvent.click(toggle);

    const key = new KeyboardEvent('keydown', { key: 's', ctrlKey: true, bubbles: true, cancelable: true });
    document.dispatchEvent(key);
    expect(key.defaultPrevented).toBe(true);
    await new Promise((r) => setTimeout(r, 20));
    expect(api.saveConfig).not.toHaveBeenCalled();
  });

  it('take a failed save’s problems with them when undone, but not a failed reset', async () => {
    const api = fakeApi({
      saveConfig: vi.fn(async () => ({
        ok: false as const,
        errors: ['Hero count must be between 1 and 10.'],
      })),
    });
    const { container } = render(<AdminApp api={api} />);
    await screen.findByText('Genre rows');
    const toggle = screen.getByRole('switch', { name: 'Replace the home screen' });
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByRole('alert');

    fireEvent.click(toggle);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(shown(container)).toBe(false);
  });
});

describe('AdminApp tabs', () => {
  const tab = (name: string): HTMLElement => screen.getByRole('tab', { name });

  it('opens on Settings, and measures storage only once Storage is first opened', async () => {
    const api = fakeApi();
    const onTab = vi.fn();
    render(<AdminApp api={api} onTab={onTab} />);
    await screen.findByText('Genre rows');

    expect(screen.getByRole('tablist', { name: 'Lumen' })).toHaveClass('focuscontainer-x');
    expect(tab('Settings')).toHaveAttribute('aria-selected', 'true');
    expect(tab('Settings')).toHaveAttribute('tabindex', '0');
    expect(tab('Storage')).toHaveAttribute('aria-selected', 'false');
    expect(tab('Storage')).toHaveAttribute('tabindex', '-1');
    expect(screen.getByRole('tabpanel')).toHaveAccessibleName('Settings');
    expect(screen.getByRole('button', { name: 'Reset to defaults' })).toBeInTheDocument();
    expect(screen.queryByRole('group', { name: 'Storage' })).toBeNull();
    expect(api.getStorage).not.toHaveBeenCalled();

    fireEvent.click(tab('Storage'));
    expect(onTab).toHaveBeenCalledWith('storage');
    expect(tab('Storage')).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('tabpanel')).toHaveAccessibleName('Storage');
    expect(screen.getByRole('group', { name: 'Storage' })).toBeInTheDocument();
    // Reset and the settings belong to the Settings tab.
    expect(screen.queryByRole('button', { name: 'Reset to defaults' })).toBeNull();
    expect(screen.queryByRole('group', { name: 'Home sections' })).toBeNull();
    await waitFor(() => expect(api.getStorage).toHaveBeenCalledTimes(1));

    // Back and forth: Storage stays as it was, rather than measuring again.
    fireEvent.click(tab('Settings'));
    expect(onTab).toHaveBeenLastCalledWith('settings');
    fireEvent.click(tab('Storage'));
    await new Promise((r) => setTimeout(r, 20));
    expect(api.getStorage).toHaveBeenCalledTimes(1);
  });

  it('opens the tab named in the URL', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} hash="#/configurationpage?name=Lumen&tab=storage" onTab={vi.fn()} />);
    await screen.findByRole('group', { name: 'Storage' });
    expect(tab('Storage')).toHaveAttribute('aria-selected', 'true');
    await waitFor(() => expect(api.getStorage).toHaveBeenCalledTimes(1));
  });

  it('reopens on the tab last open in this browser tab, without touching the URL', async () => {
    const hash = window.location.hash;
    const first = render(<AdminApp api={fakeApi()} hash="#/configurationpage?name=Lumen" />);
    await screen.findByText('Genre rows');
    fireEvent.click(tab('Storage'));
    first.unmount();
    expect(window.location.hash).toBe(hash);

    render(<AdminApp api={fakeApi()} hash="#/configurationpage?name=Lumen" />);
    await screen.findByRole('group', { name: 'Storage' });
    expect(tab('Storage')).toHaveAttribute('aria-selected', 'true');
  });

  it('moves between tabs with the arrows, Home and End, round from either end', async () => {
    const onTab = vi.fn();
    render(<AdminApp api={fakeApi()} onTab={onTab} />);
    await screen.findByText('Genre rows');
    tab('Settings').focus();

    fireEvent.keyDown(tab('Settings'), { key: 'ArrowRight' });
    expect(tab('Storage')).toHaveAttribute('aria-selected', 'true');
    expect(tab('Storage')).toHaveFocus();
    fireEvent.keyDown(tab('Storage'), { key: 'ArrowRight' });
    expect(tab('Optimize')).toHaveFocus();
    expect(tab('Optimize')).toHaveAttribute('aria-selected', 'true');
    fireEvent.keyDown(tab('Optimize'), { key: 'ArrowRight' });
    expect(tab('Playback')).toHaveFocus();
    fireEvent.keyDown(tab('Playback'), { key: 'ArrowRight' });
    expect(tab('Health')).toHaveFocus();
    fireEvent.keyDown(tab('Health'), { key: 'ArrowRight' });
    expect(tab('Settings')).toHaveFocus();
    fireEvent.keyDown(tab('Settings'), { key: 'ArrowLeft' });
    expect(tab('Health')).toHaveFocus();
    fireEvent.keyDown(tab('Health'), { key: 'Home' });
    expect(tab('Settings')).toHaveFocus();
    fireEvent.keyDown(tab('Settings'), { key: 'End' });
    expect(tab('Health')).toHaveFocus();
    expect(onTab).toHaveBeenLastCalledWith('health');
  });

  it('TV layout: the D-pad isn’t sent round from either end', async () => {
    document.documentElement.classList.add('layout-tv');
    try {
      render(<AdminApp api={fakeApi()} onTab={vi.fn()} />);
      await screen.findByText('Genre rows');
      // fireEvent says whether the event went on unhandled (not cancelled).
      expect(fireEvent.keyDown(tab('Settings'), { key: 'ArrowRight' })).toBe(false);
      expect(tab('Storage')).toHaveFocus();
      expect(fireEvent.keyDown(tab('Storage'), { key: 'ArrowDown' })).toBe(false);
      expect(tab('Storage')).toHaveFocus();
      expect(fireEvent.keyDown(tab('Storage'), { key: 'ArrowRight' })).toBe(false);
      expect(fireEvent.keyDown(tab('Optimize'), { key: 'ArrowRight' })).toBe(false);
      expect(fireEvent.keyDown(tab('Playback'), { key: 'ArrowRight' })).toBe(false);
      expect(tab('Health')).toHaveFocus();
      // Past the end it's jellyfin-web's: the event is left alone.
      expect(fireEvent.keyDown(tab('Health'), { key: 'ArrowRight' })).toBe(true);
      expect(tab('Health')).toHaveAttribute('aria-selected', 'true');
    } finally {
      document.documentElement.classList.remove('layout-tv');
    }
  });

  it('keeps unsaved changes, and the save bar, on the Storage tab', async () => {
    const api = fakeApi();
    const { container } = render(<AdminApp api={api} onTab={vi.fn()} />);
    await screen.findByText('Genre rows');
    move('Continue Watching', 'down');

    fireEvent.click(tab('Storage'));
    const bar = container.querySelector('.lmna-savebar')!;
    expect(bar).toHaveClass('is-shown');
    expect(bar).toHaveTextContent('Unsaved changes on the Settings tab');
    expect(screen.getByRole('status')).toHaveTextContent('Unsaved changes on the Settings tab');

    fireEvent.click(tab('Settings'));
    expect([...container.querySelectorAll('.lmna-section__label')].map((n) => n.textContent)).toEqual([
      'Genre rows',
      'Continue Watching',
    ]);
    expect(bar).toHaveTextContent('Unsaved changes');

    // Saved from Storage, all the same.
    fireEvent.click(tab('Storage'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].Sections[0]!.Id).toBe('s2');
  });

  it('closes Custom under Files to optimize on Discard, which puts its numbers back', async () => {
    render(<AdminApp api={fakeApi()} />);
    await screen.findByText('Genre rows');
    fireEvent.click(tab('Optimize'));
    fireEvent.click(await screen.findByRole('button', { name: /^Files to optimize/ }));
    fireEvent.click(screen.getByRole('option', { name: 'Custom…' }));
    fireEvent.input(screen.getByRole('spinbutton', { name: /^1080p/ }), { target: { value: '9' } });

    fireEvent.click(screen.getByRole('button', { name: 'Discard' }));

    expect(screen.queryByRole('spinbutton', { name: /^1080p/ })).toBeNull();
    expect(screen.getByRole('button', { name: /^Files to optimize/ })).toHaveTextContent('Recommended');
  });

  it("saves the optimizer's settings from the Optimize tab, and says where unsaved ones are", async () => {
    const movies = 'aaaaaaaa-0000-0000-0000-000000000001';
    const api = fakeApi({ getLibraries: vi.fn(async () => [{ id: movies, name: 'Movies' }]) });
    render(<AdminApp api={api} />);
    await screen.findByText('Genre rows');

    fireEvent.click(tab('Optimize'));
    expect(screen.getByRole('tabpanel')).toHaveAccessibleName('Optimize');
    expect(await screen.findByRole('group', { name: 'Optimize' })).toBeInTheDocument();
    await waitFor(() =>
      expect(api.getOptimizePreview).toHaveBeenCalledWith('hevc', [], 'standard', { hd: 8, uhd: 16 }),
    );
    fireEvent.click(screen.getByRole('switch', { name: /Optimize my library/ }));
    // The server's libraries are the ones to choose from; a library turned on is an optimizer setting like the rest.
    fireEvent.click(
      within(screen.getByRole('group', { name: 'Libraries to optimize' })).getByRole('switch', {
        name: /^Movies/,
      }),
    );
    fireEvent.click(screen.getByRole('button', { name: /^Quality/ }));
    fireEvent.click(screen.getByRole('option', { name: 'Higher' }));
    fireEvent.click(screen.getByRole('button', { name: /^Files to optimize/ }));
    fireEvent.click(screen.getByRole('option', { name: 'Only the largest files' }));

    // The changes are on this tab: the bar doesn't send the admin to another.
    expect(screen.getByRole('status')).toHaveTextContent(/^Unsaved changes$/);
    fireEvent.click(tab('Settings'));
    expect(screen.getByRole('status')).toHaveTextContent('Unsaved changes on the Optimize tab');
    fireEvent.click(tab('Storage'));
    expect(screen.getByRole('status')).toHaveTextContent('Unsaved changes on the Optimize tab');

    fireEvent.click(tab('Optimize'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(api.saveConfig).toHaveBeenCalledTimes(1));
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].OptimizeEnabled).toBe(true);
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].OptimizeQuality).toBe('higher');
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0]).toMatchObject({
      OptimizeHdMbps: 12,
      OptimizeUhdMbps: 25,
    });
    expect(vi.mocked(api.saveConfig).mock.calls[0]![0].OptimizeLibraries).toEqual([movies.replace(/-/g, '')]);
    // Nothing is started by saving: a run is the nightly task's, or Start's.
    expect(api.startOptimize).not.toHaveBeenCalled();
  });

  it('keeps the optimizer on its own tab: Storage only sums it up, with a way over', async () => {
    const api = fakeApi({
      getOptimizePreview: vi.fn(async () => ({
        State: 'Ready' as const,
        Error: null,
        Preview: {
          Codec: 'hevc',
          ComputedAt: '2026-01-01T00:00:00Z',
          Candidates: { Files: 12, Size: 3_000_000_000, EstimatedSize: 1_800_000_000 },
          Skipped: [],
          Libraries: [],
          Biggest: [],
        },
      })),
    });
    const onTab = vi.fn();
    render(<AdminApp api={api} onTab={onTab} />);
    await screen.findByText('Genre rows');
    // Nothing is asked of the optimizer until one of its two tabs is opened.
    expect(api.getOptimizePreview).not.toHaveBeenCalled();

    fireEvent.click(tab('Storage'));
    const summary = await screen.findByRole('group', { name: 'Optimize' });
    await waitFor(() => expect(summary).toHaveTextContent(/About 1[.,]2\sGB\s+to save from 12 files/));
    expect(summary).toHaveTextContent('The optimizer is off.');
    // The summary only reads: no switch, no Start, and the results aren't asked for.
    expect(within(summary).queryByRole('switch')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Start now' })).toBeNull();
    expect(api.getOptimizeStatus).not.toHaveBeenCalled();

    fireEvent.click(within(summary).getByRole('button', { name: 'Open Optimize' }));
    expect(onTab).toHaveBeenLastCalledWith('optimize');
    expect(tab('Optimize')).toHaveAttribute('aria-selected', 'true');
    expect(tab('Optimize')).toHaveFocus();
    expect(screen.getByRole('tabpanel')).toHaveAccessibleName('Optimize');
    expect(screen.getByRole('switch', { name: /Optimize my library/ })).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: 'Start now' })).toBeInTheDocument();
    // Storage isn't in the Optimize tab.
    expect(screen.queryByRole('group', { name: 'Storage' })).toBeNull();
  });

  it('asks for the Storage summary’s estimate again on coming back from Optimize', async () => {
    const api = fakeApi({
      getOptimizePreview: vi.fn(async () => ({ State: 'Ready' as const, Error: null, Preview: null })),
    });
    render(<AdminApp api={api} onTab={vi.fn()} />);
    await screen.findByText('Genre rows');

    fireEvent.click(tab('Storage'));
    await waitFor(() => expect(api.getOptimizePreview).toHaveBeenCalledTimes(1));
    fireEvent.click(tab('Optimize'));
    // The tab's own estimate.
    await waitFor(() => expect(api.getOptimizePreview).toHaveBeenCalledTimes(2));
    fireEvent.click(tab('Storage'));
    await waitFor(() => expect(api.getOptimizePreview).toHaveBeenCalledTimes(3));
  });

  it('TV layout: Down from the Optimize tab goes to its first control, and Up from there back to the tab', async () => {
    document.documentElement.classList.add('layout-tv');
    try {
      render(<AdminApp api={fakeApi()} onTab={vi.fn()} />);
      await screen.findByText('Genre rows');
      fireEvent.click(tab('Optimize'));
      tab('Optimize').focus();
      // While the estimate loads there's nothing to open above the main switch.
      const first = await screen.findByRole('switch', { name: /Optimize my library/ });

      expect(fireEvent.keyDown(tab('Optimize'), { key: 'ArrowDown' })).toBe(false);
      expect(first).toHaveFocus();
      expect(fireEvent.keyDown(first, { key: 'ArrowUp' })).toBe(false);
      expect(tab('Optimize')).toHaveFocus();
      // Only from the first control: further down, Up is jellyfin-web's.
      const format = screen.getByRole('button', { name: /^Format/ });
      format.focus();
      expect(fireEvent.keyDown(format, { key: 'ArrowUp' })).toBe(true);
      expect(format).toHaveFocus();
    } finally {
      document.documentElement.classList.remove('layout-tv');
    }
  });

  it('opens the Optimize tab from a link, without measuring storage', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} hash="#/configurationpage?name=Lumen&tab=optimize" onTab={vi.fn()} />);
    expect(await screen.findByRole('switch', { name: /Optimize my library/ })).toBeInTheDocument();
    expect(tab('Optimize')).toHaveAttribute('aria-selected', 'true');
    expect(api.getStorage).not.toHaveBeenCalled();
  });
});

describe('Health tab', () => {
  const tab = (name: RegExp | string): HTMLElement => screen.getByRole('tab', { name });
  const seerrDown = health({
    Checks: [
      {
        Id: 'requests.seerr',
        Group: 'Requests',
        Status: 'Problem',
        Title: 'Seerr connection',
        Message: "Lumen can't reach Seerr.",
        Fix: { Label: 'Open Requests settings', Kind: 'setting', Target: 'requests' },
      },
      {
        Id: 'server.customCss',
        Group: 'Server',
        Status: 'Warning',
        Title: 'Branding custom CSS',
        Message: 'Dashboard → Branding has custom CSS.',
        Fix: { Label: 'Open Branding', Kind: 'dashboard', Target: 'branding' },
      },
    ],
    Devices: [
      {
        Client: 'tv Mozilla/5.0 (Web0S) Chrome/68.0',
        ServerVersion: '12.4.0',
        FailedChecks: ['selector.upNext'],
        LastSeen: '2026-11-12T10:00:00Z',
      },
    ],
  });

  it('checks when the page opens, and marks the tab while something is a problem', async () => {
    const api = fakeApi({ getHealth: vi.fn(async () => seerrDown) });
    render(<AdminApp api={api} />);

    expect(await screen.findByRole('tab', { name: /^Health\s*1\s*problem$/ })).toBeInTheDocument();
    expect(api.getHealth).toHaveBeenCalledWith(false);
  });

  it('shows each row’s status in words, with its fix, grouped, and the devices in plain words', async () => {
    render(<AdminApp api={fakeApi({ getHealth: vi.fn(async () => seerrDown) })} />);
    fireEvent.click(await screen.findByRole('tab', { name: /^Health/ }));

    const requests = await screen.findByRole('group', { name: 'Requests (Seerr)' });
    expect(requests).toHaveTextContent("ProblemSeerr connectionLumen can't reach Seerr.");
    const server = screen.getByRole('group', { name: 'Server' });
    expect(server).toHaveTextContent('Warning');
    expect(screen.getByRole('link', { name: 'Open Branding' })).toHaveAttribute(
      'href',
      '#/dashboard/branding',
    );
    const devices = screen.getByRole('group', { name: 'Devices' });
    expect(devices).toHaveTextContent("Jellyfin's next-episode card changed.");
    expect(devices).toHaveTextContent('selector.upNext');
  });

  it('a settings fix opens the Settings tab at its card, focus on its first control', async () => {
    render(<AdminApp api={fakeApi({ getHealth: vi.fn(async () => seerrDown) })} />);
    fireEvent.click(await screen.findByRole('tab', { name: /^Health/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Open Requests settings' }));

    expect(tab('Settings')).toHaveAttribute('aria-selected', 'true');
    await waitFor(() =>
      expect(screen.getByRole('switch', { name: /Enable catalog browsing and requests/ })).toHaveFocus(),
    );
  });

  it('Run checks again asks for fresh checks', async () => {
    const api = fakeApi();
    render(<AdminApp api={api} />);
    fireEvent.click(await screen.findByRole('tab', { name: /^Health/ }));
    fireEvent.click(await screen.findByRole('button', { name: 'Run checks again' }));

    await waitFor(() => expect(api.getHealth).toHaveBeenLastCalledWith(true));
    expect(await screen.findByText(/^Everything checked is fine\./)).toBeInTheDocument();
  });

  it('says so when the checks can’t be loaded, without a badge', async () => {
    render(<AdminApp api={fakeApi({ getHealth: vi.fn(() => Promise.reject(new Error('x'))) })} />);
    fireEvent.click(await screen.findByRole('tab', { name: 'Health' }));

    expect(await screen.findByText("Couldn't run the checks. Try again in a moment.")).toBeInTheDocument();
  });

  it('Copy report copies a report without the Seerr address; where copying fails, it shows the text to copy', async () => {
    const copied: string[] = [];
    Object.defineProperty(window, 'isSecureContext', { value: true, configurable: true });
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText: vi.fn(async (t: string) => void copied.push(t)) },
      configurable: true,
    });
    try {
      const api = fakeApi({
        getHealth: vi.fn(async () => seerrDown),
        getConfig: vi.fn(async () => ({
          ...config(),
          RequestsEnabled: true,
          SeerrUrl: 'http://seerr.home.example:5055',
          SeerrApiKeySet: true,
        })),
      });
      render(<AdminApp api={api} />);
      fireEvent.click(await screen.findByRole('tab', { name: /^Health/ }));
      fireEvent.click(await screen.findByRole('button', { name: 'Copy report' }));

      expect(await screen.findByText(/^Report copied\./)).toBeInTheDocument();
      expect(copied[0]).toContain("- Problem: Seerr connection [requests.seerr]: Lumen can't reach Seerr.");
      expect(copied[0]).toContain('Seerr address set, API key set');
      expect(copied[0]).not.toContain('seerr.home.example');

      vi.mocked(navigator.clipboard.writeText).mockRejectedValue(new Error('denied'));
      fireEvent.click(screen.getByRole('button', { name: 'Copy report' }));
      expect(await screen.findByText(/Couldn't copy here/)).toBeInTheDocument();
      expect((screen.getByRole('textbox', { name: 'Health report' }) as HTMLTextAreaElement).value).toContain(
        'Lumen health report',
      );
    } finally {
      Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    }
  });
});

it('applies saved track defaults only after confirmation and blocks unsaved edits', async () => {
  const api = fakeApi({ getConfig: async () => ({ ...config(), SeedTrackDefaults: true }) });
  const confirm = vi.fn(() => false);
  render(<AdminApp api={api} confirm={confirm} />);
  await screen.findByRole('button', { name: 'Subtitles Off' });
  const apply = screen.getByText('Apply to existing accounts');
  expect(apply).toBeEnabled();
  fireEvent.click(apply);
  expect(confirm).toHaveBeenCalledOnce();
  expect(api.applyTracks).not.toHaveBeenCalled();
  confirm.mockReturnValue(true);
  fireEvent.click(apply);
  await screen.findByText('Updated 2 accounts.');
  expect(api.applyTracks).toHaveBeenCalledWith(4);
  fireEvent.click(screen.getByRole('button', { name: 'Audio English' }));
  fireEvent.click(screen.getByRole('option', { name: 'Spanish' }));
  expect(apply).toBeDisabled();
});

it('blocks bulk changes when a successful save could not reload the current version', async () => {
  const getConfig = vi.fn(async () => ({ ...config(), SeedTrackDefaults: true }));
  const api = fakeApi({ getConfig });
  render(<AdminApp api={api} />);
  await screen.findByRole('button', { name: 'Subtitles Off' });
  getConfig.mockRejectedValueOnce(new Error('offline'));
  move('Continue Watching', 'down');
  fireEvent.click(screen.getByRole('button', { name: 'Save' }));
  await screen.findByText(/Settings saved, but they couldn't be reloaded/);
  expect(screen.getByText('Apply to existing accounts')).toBeDisabled();
});

it('distinguishes a rejected settings version from a partial update', async () => {
  const api = fakeApi({
    getConfig: async () => ({ ...config(), SeedTrackDefaults: true }),
    applyTracks: async () => {
      throw new Response(null, { status: 409 });
    },
  });
  render(<AdminApp api={api} confirm={() => true} />);
  await screen.findByRole('button', { name: 'Subtitles Off' });
  fireEvent.click(screen.getByText('Apply to existing accounts'));
  await screen.findByText(/No accounts were updated/);
});

describe('AdminApp and the originals a save would have deleted', () => {
  const GB = 1e9;
  const on = { OptimizeEnabled: true, OptimizeLibraries: ['lib1'], OptimizeLocation: 'library' };
  /** The page with these settings saved, one of them changed through the Optimize tab, and Save pressed. */
  const saveWith = async (
    saved: Partial<LumenConfig>,
    change: () => void,
    overrides: Partial<AdminApi> = {},
    agree = false,
  ) => {
    const api = fakeApi({ getConfig: vi.fn(async () => ({ ...config(), ...saved })), ...overrides });
    const confirm = vi.fn<(message: string) => boolean>(() => agree);
    render(<AdminApp api={api} confirm={confirm} />);
    fireEvent.click(await screen.findByRole('tab', { name: 'Optimize' }));
    change();
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    return { api, confirm };
  };
  const choose = (name: string, option: string) => () => {
    const panel = screen.getByRole('tabpanel', { name: 'Optimize' });
    fireEvent.click(within(panel).getByRole('button', { name: new RegExp(`^${name}`) }));
    fireEvent.click(screen.getByRole('option', { name: option }));
  };
  const due = (Count: number) => ({ getOriginalsDue: vi.fn(async () => ({ Count, Size: Count * 9 * GB })) });

  it('says how many already are past the days chosen, and saves nothing unless that is agreed to', async () => {
    const { api, confirm } = await saveWith(on, choose('Originals', 'Delete after 7 days'), due(3));

    await waitFor(() => expect(confirm).toHaveBeenCalledTimes(1));
    expect(confirm.mock.calls[0]?.[0]).toBe(
      '3 kept originals are already older than 7 days (27 GB). The next run deletes them, and that can’t be undone: Undo stops working for those files. Save anyway?',
    );
    expect(api.getOriginalsDue).toHaveBeenCalledWith(7);
    // Still there to be saved or discarded.
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled());
    expect(screen.getByRole('button', { name: 'Discard' })).toBeEnabled();
    expect(api.saveConfig).not.toHaveBeenCalled();
  });

  it('saves once agreed to', async () => {
    const { api } = await saveWith(on, choose('Originals', 'Delete after 7 days'), due(1), true);

    await waitFor(() =>
      expect(api.saveConfig).toHaveBeenCalledWith(expect.objectContaining({ OptimizeOriginalsDays: 7 })),
    );
  });

  it('asks nothing when none is that old', async () => {
    const { api, confirm } = await saveWith(on, choose('Originals', 'Delete after 7 days'), due(0));

    await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
    expect(confirm).not.toHaveBeenCalled();
  });

  it('asks for fewer days, for turning the optimizer on, and for files going back in place of the originals', async () => {
    const cases: [Partial<LumenConfig>, () => void][] = [
      [{ ...on, OptimizeOriginalsDays: 30 }, choose('Originals', 'Delete after 7 days')],
      [
        { ...on, OptimizeEnabled: false, OptimizeOriginalsDays: 7 },
        () => fireEvent.click(screen.getByRole('switch', { name: /Optimize my library/ })),
      ],
      [
        { ...on, OptimizeLocation: 'folder', OptimizeFolder: '/media/optimized', OptimizeOriginalsDays: 7 },
        choose('Optimized files go', 'In place of the originals'),
      ],
    ];
    for (const [saved, change] of cases) {
      const { api, confirm } = await saveWith(saved, change, due(2));
      await waitFor(() => expect(confirm).toHaveBeenCalledTimes(1));
      expect(api.getOriginalsDue).toHaveBeenCalledWith(7);
      expect(api.saveConfig).not.toHaveBeenCalled();
      cleanup();
      sessionStorage.clear();
    }
  });

  it('doesn’t ask for more days, for keeping them, or for another setting', async () => {
    const saved = { ...on, OptimizeOriginalsDays: 30 };
    for (const change of [
      choose('Originals', 'Delete after 90 days'),
      choose('Originals', 'Keep until I delete them'),
      choose('Encoding method', 'Processor'),
    ]) {
      const { api, confirm } = await saveWith(saved, change, due(2));
      await waitFor(() => expect(api.saveConfig).toHaveBeenCalled());
      expect(api.getOriginalsDue).not.toHaveBeenCalled();
      expect(confirm).not.toHaveBeenCalled();
      cleanup();
      sessionStorage.clear();
    }
  });

  it('still asks when Jellyfin doesn’t say how many there are', async () => {
    const { api, confirm } = await saveWith(on, choose('Originals', 'Delete after 7 days'), {
      getOriginalsDue: vi.fn(async () => Promise.reject(new Error('offline'))),
    });

    await waitFor(() => expect(confirm).toHaveBeenCalledTimes(1));
    expect(confirm.mock.calls[0]?.[0]).toMatch(
      /couldn’t check which kept originals are already older than 7 days/,
    );
    expect(api.saveConfig).not.toHaveBeenCalled();
  });
});
