import { openCompareDialog } from '../views/compare/CompareDialog';
import type { JellyfinApiClient } from '../compat/jellyfin';
import { languages, type Languages } from '../components/TrackDefaults';
import type { HealthReport } from './health/healthModel';
import type { PlaybackProblem } from './playback/playbackModel';
import { restartServer, serverState, type ServerState } from './restart';

export interface SectionParamDef {
  Name: string;
  Label: string;
  Kind: string;
  Required: boolean;
  DefaultValue: string | null;
  Min: number | null;
  Max: number | null;
}

export interface SectionTypeDef {
  Type: string;
  DisplayName: string;
  /** One sentence: what the section shows (absent from older servers). */
  Description?: string;
  Parameters: SectionParamDef[];
}

export interface SectionDef {
  Id: string;
  Type: string;
  Enabled: boolean;
  Title: string | null;
  Params: { Name: string; Value: string }[];
}

export interface LumenConfig {
  SeedTrackDefaults?: boolean;
  DefaultAudio?: string | null;
  DefaultSubtitles?: string | null;
  RememberAudio?: boolean;
  /** The library optimizer (absent from servers before it existed: off, HEVC, automatic, originals kept, in the library). */
  OptimizeEnabled?: boolean;
  /** "hevc" or "h264". */
  OptimizeCodec?: string;
  /** "auto", "hardware" (graphics card) or "software" (processor). */
  OptimizeEncoder?: string;
  /** 'standard', 'higher' or 'highest'. */
  OptimizeQuality?: string;
  /** The rate 1080p video must be over to be optimized, in Mbps (half of it for 720p and smaller); 0 for any. */
  OptimizeHdMbps?: number;
  /** The same for 4K. */
  OptimizeUhdMbps?: number;
  /** Days an original is kept after its file is optimized; 0 keeps it until an admin deletes it. */
  OptimizeOriginalsDays?: number;
  /** "library" (in place of the originals) or "folder". */
  OptimizeLocation?: string;
  OptimizeFolder?: string | null;
  /** The ids of the libraries the optimizer may work in; none (or absent), it optimizes nothing. */
  OptimizeLibraries?: string[];
  SchemaVersion: number;
  ConfigVersion: number;
  /**
   * Which settings these are: it goes up when they're saved or reset. Sent back as loaded, so the server can refuse a
   * save from a page that has missed a change.
   */
  SettingsRevision?: number;
  Enabled: boolean;
  HomeTakeover: boolean;
  DetailsTakeover: boolean;
  LibraryTakeover: boolean;
  StyleStockPages: boolean;
  StyleVideoPlayer: boolean;
  /** jellyfin-web's built files served precompressed, hash-checked ones cached for a week (absent from older servers: on). */
  OptimizeWebClientFiles?: boolean;
  AccentColor: string;
  /** A home-screen install takes the server's name instead of "Lumen" (absent from older servers: off). */
  AppNameFromServer?: boolean;
  /**
   * "Public address for QR codes": where phones reach the server, for Quick Connect's QR code on the sign-in page. Empty
   * or absent: the address the signing-in device uses.
   */
  QuickConnectAddress?: string | null;
  /** Jellyfin may serialize the enum as a name or a number; normalizeConfig converts it to a name. */
  HeroSource: string | number;
  HeroCollectionId: string | null;
  HeroCount: number;
  HeroIntervalSeconds: number;
  TrailerPreview: boolean;
  TrailerDelaySeconds: number;
  HeroWaitForTrailer: boolean;
  /** Absent from servers before the setting existed: off. */
  YouTubeTrailers?: boolean;
  Sections: SectionDef[];
  RequestsEnabled?: boolean;
  SeerrUrl?: string | null;
  /** Never sent by the server; set only when the admin types a new key. Empty on save keeps the stored key. */
  SeerrApiKey?: string | null;
  SeerrApiKeySet?: boolean;
  ImageCacheMb?: number;
  /** The Trakt key for the Top 10 rows: write-only like SeerrApiKey (empty on save keeps the stored one). */
  TraktClientId?: string | null;
  TraktClientIdSet?: boolean;
  /** Set to remove the stored Trakt key on save. */
  ClearTraktClientId?: boolean;
}

export interface TraktTestResult {
  Ok: boolean;
  /** This week's most watched movie, as proof the key works. */
  TopMovie: string | null;
  Error: string | null;
}

export interface SeerrTestResult {
  Ok: boolean;
  Version: string | null;
  Error: string | null;
  /** The Jellyfin server Seerr is linked to; SameJellyfinServer is null when unknown. */
  JellyfinServerName?: string | null;
  SameJellyfinServer?: boolean | null;
}

export interface SeerrUsers {
  JellyfinServerName: string | null;
  SameJellyfinServer: boolean | null;
  Unmapped: UnmappedUser[];
}

export interface UnmappedUser {
  Id: string;
  Name: string;
}

export interface Option {
  id: string;
  name: string;
  /** What a library holds, as Jellyfin has it ("movies", "music"); absent for a mixed one. */
  type?: string | null;
}

/** Lumen against its latest release (UpdateStatusDto). */
export interface UpdateStatus {
  Installed: string;
  Latest: string | null;
  Changelog: string | null;
  UpdateAvailable: boolean;
  ManifestReachable: boolean;
  ListedByJellyfin: boolean;
  RestartPending: boolean;
}

/** One slice of a storage breakdown (StorageBucketDto). */
export interface StorageBucket {
  Key: string;
  /** Bytes, over the files whose size is known. */
  Size: number;
  Files: number;
  /** Files without a size (.strm and other remote files). */
  UnknownSizeFiles: number;
}

/** Sizes and file counts by codec and resolution (StorageBreakdownDto). */
export interface StorageBreakdown {
  Size: number;
  Files: number;
  UnknownSizeFiles: number;
  /** H264, HEVC, AV1, Other, Unknown, in that order. */
  Codecs: StorageBucket[];
  /** SD, 720p, 1080p, 4K, Unknown, in that order. */
  Resolutions: StorageBucket[];
  Hdr: StorageBucket;
  H264AtLeast1080p: StorageBucket;
}

export interface StorageMovie {
  Id: string;
  Name: string;
  Year: number | null;
  Size: number;
  Files: number;
  Codec: string;
  /** ffprobe's name for the codec (vp9), for "Other". */
  CodecName: string | null;
  Resolution: string;
  Width: number | null;
  Height: number | null;
  /** Bits per second. */
  Bitrate: number | null;
  /** HDR10, HDR10+, Dolby Vision, HLG or HDR; null for SDR. */
  Hdr: string | null;
}

export interface StorageSeries {
  Id: string;
  Name: string;
  Episodes: number;
  Size: number;
  Files: number;
  /** Largest first; only the codecs it has. */
  Codecs: StorageBucket[];
}

/** Where the space goes (StorageReportDto). */
export interface StorageReport {
  ComputedAt: string;
  Seconds: number;
  Totals: StorageBreakdown;
  Libraries: { Id: string; Name: string; CollectionType: string | null; Storage: StorageBreakdown }[];
  BiggestMovies: StorageMovie[];
  BiggestSeries: StorageSeries[];
}

/** The storage report, or where its scan has got to (StorageStatusDto). */
export interface StorageStatus {
  /** Computing: a scan is running, and Report is the previous one (if any). */
  State: 'Ready' | 'Computing' | 'Failed';
  Report: StorageReport | null;
  Error: string | null;
}

/** Files that would be re-encoded, added up (OptimizeTotalDto). */
export interface OptimizeTotal {
  Files: number;
  Size: number;
  EstimatedSize: number;
}

/** One file that would be re-encoded (OptimizeCandidateDto). */
export interface OptimizeCandidate {
  Id: string;
  Name: string;
  Size: number;
  EstimatedSize: number;
  Codec: string;
  CodecName: string | null;
  Resolution: string;
  Bitrate: number | null;
}

/** What optimizing would do: an estimate from Jellyfin's database (OptimizePreviewDto). */
export interface OptimizePreview {
  Codec: string;
  ComputedAt: string;
  Candidates: OptimizeTotal;
  /** The files left alone, by reason (an OptimizeSkip name). */
  Skipped: { Reason: string; Files: number; Size: number }[];
  Libraries: { Id: string; Name: string; Candidates: OptimizeTotal }[];
  Biggest: OptimizeCandidate[];
}

/** The preview, or where the scan behind it has got to (OptimizePreviewStatusDto). */
export interface OptimizePreviewStatus {
  State: 'Ready' | 'Computing' | 'Failed';
  Preview: OptimizePreview | null;
  Error: string | null;
}

/** What became of one file (OptimizeResultDto). */
export interface OptimizeResult {
  Id: string;
  ItemId: string;
  Name: string;
  /** 'Swapping' is a swap that was interrupted and hasn't been put right yet. */
  State: 'Done' | 'NoSaving' | 'Failed' | 'Undone' | 'Swapping';
  SourceSize: number;
  OptimizedSize: number;
  Reason: string | null;
  At: string;
  CanUndo: boolean;
  OriginalKept: boolean;
  /** The file is going to be tried again. */
  Retry: boolean;
  /** An admin can ask for it to be tried again. */
  CanRetry: boolean;
  /** Until when "Delete after" leaves its original alone, however old it is; left out when only its age counts. */
  KeptUntil?: string | null;
  /** Stands for the library file: the same on every try of one file. */
  File: string;
  /** How many tries of that file there have been, listed or not. */
  Tries: number;
  /** A file with its original in place has since left the library, or another has taken its place: nothing is left to try again. */
  Gone?: boolean;
  /** The quality it was re-encoded at, as OptimizeQuality has it. */
  Quality?: string;
  /** It can be made again from its kept original, at the quality saved now. */
  CanRedo?: boolean;
}

/** The data rates (Mbps) video must be over for the optimizer to pick a file; 0 for any. */
export interface OptimizeLimits {
  hd: number;
  uhd: number;
}

/** What the optimizer is doing and has done (OptimizeStatusDto). */
export interface OptimizeStatus {
  Running: boolean;
  /** Waiting for playback to end before the next file. */
  Paused: boolean;
  Current: string | null;
  Percent: number | null;
  /** About how long the file being optimized still has; left out when the server can't say yet. */
  SecondsLeft?: number | null;
  Done: number;
  Total: number;
  /** How the last run ended; during a run, what it's waiting for before its first file. */
  Message: string | null;
  Totals: {
    /** Files optimized in their place in the library, and how much less they take once their originals are deleted. */
    Files: number;
    Saved: number;
    /** The bytes of those files' originals, kept or not, and of their optimized versions. */
    Before: number;
    After: number;
    OriginalsKept: number;
    OriginalsSize: number;
    /** Optimized copies made in another folder, and the space they take. */
    Copies: number;
    CopiesSize: number;
    /** Results that can still be undone, listed or not. */
    Undoable: number;
    /** Swaps that were interrupted and are put right at the next run. */
    Interrupted: number;
    /** Results that can be marked to be tried again, listed or not. */
    Retryable: number;
    /** Stands for exactly the originals kept now and not yet held: sent back with a request to delete them all. */
    OriginalsSet: string;
    /**
     * Of the kept originals, those held to be deleted: agreed to though their file was since replaced, and kept one
     * more day in which that can be taken back. With their bytes, and from when the first of them may go.
     */
    OriginalsHeld?: number;
    OriginalsHeldSize?: number;
    OriginalsHeldUntil?: string | null;
  };
  /** The latest files with the last tries of each, a file's newest try first; then older files that were interrupted,
   * failed or wait to be tried again. */
  Recent: OptimizeResult[];
  /** How many older files aren't listed though they can still be undone, or are to be tried again. */
  More?: number;
  /** When the library scan these results were compared with finished; null before the first. */
  ScannedAt?: string | null;
}

/** An optimizer action: the status after it, or why the server refused it. */
export type OptimizeAction = { ok: true; status: OptimizeStatus } | { ok: false; errors: string[] };

/** Kept originals already past a number of days. */
export interface OriginalsDue {
  Count: number;
  Size: number;
}

/** What deleting originals did (OptimizeDeletedDto). */
export interface OptimizeDeleted {
  Deleted: number;
  Freed: number;
  Problems: string[];
  /** Originals kept because another file is now where the optimized one was: asked about by name, apart. */
  Replaced?: OptimizeReplaced[] | null;
  /** How many of those come after the ones named here. */
  ReplacedMore?: number;
  /** Originals of replaced files now held to be deleted a day from now, and their bytes. */
  Held?: number;
  HeldSize?: number;
}

/** A kept original whose optimized file was since replaced in the library (OptimizeReplacedDto). */
export interface OptimizeReplaced {
  Id: string;
  Name?: string | null;
  /** Where its file is in the library: tells two versions of one title apart. */
  File?: string | null;
  Size: number;
  /** Which file was in the library when the admin was asked; sent back as given. */
  Seen: string;
}

/** How one notification went (PushSendReport): on how many devices each way, and the push service's last complaint. */
export interface PushSendReport {
  At: string;
  /** "ready" (a request became ready to watch) or "test". */
  Kind: string;
  Sent: number;
  Gone: number;
  Rejected: number;
  Failed: number;
  Status?: number | null;
}

/** Push notifications on this server (PushAdminStatusDto). */
export interface PushAdminStatus {
  Devices: number;
  Users: number;
  /** The job that sends them is running. */
  Running: boolean;
  /** Absent when nothing was sent since Jellyfin started. */
  LastSend?: PushSendReport | null;
  /** Seerr's webhook, relative to the server's address. */
  WebhookPath: string;
  /** What Seerr sends as its Authorization Header; absent while Seerr isn't set up. */
  WebhookSecret?: string | null;
}

export type SaveResult = { ok: true } | { ok: false; errors: string[] };

export interface AdminApi {
  languages(): Promise<Languages>;
  applyTracks(version: number): Promise<{ Updated: number }>;
  getConfig(): Promise<LumenConfig>;
  saveConfig(config: LumenConfig): Promise<SaveResult>;
  reset(): Promise<void>;
  getSectionTypes(): Promise<SectionTypeDef[]>;
  /** The Health tab's server-side checks and device reports; `refresh` runs every check again (nothing cached). */
  getHealth(refresh: boolean): Promise<HealthReport>;
  /** What the Playback tab lists, newest first. */
  getPlaybackProblems(): Promise<PlaybackProblem[]>;
  clearPlaybackProblems(): Promise<void>;
  /** The server's URL for an API path (the Health tab's browser-side checks fetch it themselves). */
  url(path: string, params?: Record<string, unknown>): string;
  /** A plain fetch, for those checks: they read raw headers, which ApiClient's ajax doesn't give. */
  fetch(url: string, init?: RequestInit): Promise<Response>;
  getLibraries(): Promise<Option[]>;
  getCollections(): Promise<Option[]>;
  getPlaylists(): Promise<Option[]>;
  testSeerr(url: string, apiKey: string): Promise<SeerrTestResult>;
  getSeerrUsers(): Promise<SeerrUsers>;
  getPushStatus(): Promise<PushAdminStatus>;
  /** Replaces the notification keys and the webhook secret; every device's subscription is dropped. */
  resetPushKeys(): Promise<PushAdminStatus>;
  /** A server path as an address, as this browser reaches the server. */
  serverUrl(path: string): string;
  /** Checks a Trakt key (the stored one when empty) without saving it. */
  testTrakt(clientId: string): Promise<TraktTestResult>;
  checkForUpdates(): Promise<UpdateStatus>;
  installUpdate(version: string): Promise<UpdateStatus>;
  restartServer(): Promise<void>;
  /** The cached storage report; the server starts a scan when there's none or it's stale. */
  getStorage(): Promise<StorageStatus>;
  /** Scans again now (unless a scan is running). */
  refreshStorage(): Promise<StorageStatus>;
  /** What optimizing to a codec (the saved one when absent) would save. Read-only; starts a storage scan if needed. */
  /** With `libraries`, the preview is for those rather than the saved ones; for every library when it's empty. */
  getOptimizePreview(
    codec?: string,
    libraries?: string[],
    quality?: string,
    limits?: OptimizeLimits,
  ): Promise<OptimizePreviewStatus>;
  /** The status; with `all`, every result that can still be undone is listed, not only the latest. */
  getOptimizeStatus(all?: boolean): Promise<OptimizeStatus>;
  /** Starts a run now (refused until the optimizer is turned on and saved). */
  startOptimize(): Promise<OptimizeAction>;
  stopOptimize(): Promise<OptimizeAction>;
  /** Puts a finished file's original back. */
  undoOptimize(id: string): Promise<OptimizeAction>;
  /** Opens a result's "Compare with original"; focus goes back to `from` as it closes. */
  compareOptimized(id: string, from: Element | null): void;
  /** Marks a file that failed, saved nothing or was put back to be tried again at the next run. */
  retryOptimize(id: string): Promise<OptimizeAction>;
  /** Puts a finished file's original back and starts a run that makes it again, at the quality saved now. */
  redoOptimize(id: string): Promise<OptimizeAction>;
  /** The kept originals already older than `days`: what the next run would delete with that number saved. */
  getOriginalsDue(days: number): Promise<OriginalsDue>;
  /**
   * Deletes every kept original, given the status's `OriginalsSet` for the ones the admin was shown and agreed to.
   * Null when those are no longer the ones kept: nothing was deleted, and the admin is to be asked again.
   * `skipReplaced` is how many originals of replaced files the admin was already asked about and kept: the answer
   * names the ones after those.
   */
  deleteOptimizeOriginals(set: string, skipReplaced?: number): Promise<OptimizeDeleted | null>;
  /**
   * Holds the originals the admin agreed to by name, to be deleted a day from now: each only if its library file is
   * still the one they saw, then and when the day is up.
   */
  holdReplacedOriginals(agreed: OptimizeReplaced[]): Promise<OptimizeDeleted>;
  /** Keeps after all every original that is held to be deleted. */
  keepHeldOriginals(): Promise<OptimizeAction>;
  /**
   * Where a restart has got to: 'down' while Jellyfin doesn't answer; 'up' when it answers, with whether it still has
   * a restart pending (it does until it has actually restarted).
   */
  serverState(): Promise<ServerState>;
}

/** What the preview is asked for with no library turned on: the server reads an empty value as an absent one. */
const NO_LIBRARIES = 'none';

export const isResponse = (value: unknown): value is Response =>
  typeof value === 'object' && value !== null && 'status' in value && 'json' in value;

export function createAdminApi(client: JellyfinApiClient): AdminApi {
  const getJson = async <T>(path: string, params?: Record<string, unknown>): Promise<T> =>
    (await client.ajax({ type: 'GET', url: client.getUrl(path, params), dataType: 'json' })) as T;

  const items = async (type: string): Promise<Option[]> => {
    const result = await getJson<{ Items: { Id: string; Name: string }[] }>('Items', {
      userId: client.getCurrentUserId() ?? undefined,
      includeItemTypes: type,
      recursive: true,
      sortBy: 'SortName',
    });
    return result.Items.map((i) => ({ id: i.Id, name: i.Name }));
  };

  /** An optimizer action: a 4xx with the server's reasons is an answer, anything else a failure. */
  const optimizeAction = async (path: string): Promise<OptimizeAction> => {
    try {
      const status = (await client.ajax({
        type: 'POST',
        url: client.getUrl(path),
        dataType: 'json',
      })) as OptimizeStatus;
      return { ok: true, status };
    } catch (error) {
      if (isResponse(error) && (error.status === 400 || error.status === 409)) {
        const body = (await error.json()) as { Errors?: string[] };
        return { ok: false, errors: body.Errors ?? ["Jellyfin wouldn't do that."] };
      }
      if (isResponse(error) && error.status === 404) {
        return { ok: false, errors: ["That result isn't in Lumen's history any more."] };
      }
      throw error;
    }
  };

  return {
    languages: () => languages(client),
    applyTracks: async (version) =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Tracks/Apply', { version }),
        dataType: 'json',
      })) as { Updated: number },
    getConfig: () => getJson('Lumen/Admin/Config'),
    async saveConfig(config) {
      try {
        await client.ajax({
          type: 'POST',
          url: client.getUrl('Lumen/Admin/Config'),
          data: JSON.stringify(config),
          contentType: 'application/json',
        });
        return { ok: true };
      } catch (error) {
        // jellyfin-web's ajax rejects with the Response for status >= 400. 400 is a setting the server won't take;
        // 409 is settings that were changed somewhere else after this page loaded them. Nothing was saved either way.
        if (isResponse(error) && (error.status === 400 || error.status === 409)) {
          const body = (await error.json()) as { Errors?: string[] };
          return {
            ok: false,
            errors:
              body.Errors ??
              (error.status === 409
                ? ['The settings were changed somewhere else after this page loaded. Reload the page.']
                : ['The configuration is invalid.']),
          };
        }
        throw error;
      }
    },
    async reset() {
      await client.ajax({ type: 'POST', url: client.getUrl('Lumen/Admin/Config/Reset') });
    },
    getSectionTypes: () => getJson('Lumen/Admin/SectionTypes'),
    getHealth: (refresh) => getJson('Lumen/Admin/Health', refresh ? { refresh: true } : undefined),
    getPlaybackProblems: () => getJson('Lumen/Admin/PlaybackProblems'),
    async clearPlaybackProblems() {
      await client.ajax({ type: 'DELETE', url: client.getUrl('Lumen/Admin/PlaybackProblems') });
    },
    url: (path, params) => client.getUrl(path, params),
    fetch: (url, init) => window.fetch(url, init),
    getLibraries: async () =>
      (
        await getJson<{ Name: string; ItemId: string; CollectionType?: string | null }[]>(
          'Library/VirtualFolders',
        )
      ).map((f) => ({
        id: f.ItemId,
        name: f.Name,
        type: f.CollectionType,
      })),
    getCollections: () => items('BoxSet'),
    getPlaylists: () => items('Playlist'),
    testSeerr: async (url, apiKey) =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Seerr/Test'),
        data: JSON.stringify({ Url: url, ApiKey: apiKey || null }),
        contentType: 'application/json',
        dataType: 'json',
      })) as SeerrTestResult,
    getSeerrUsers: () => getJson('Lumen/Admin/Seerr/Users'),
    getPushStatus: () => getJson('Lumen/Admin/Push'),
    resetPushKeys: async () =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Push/ResetKeys'),
        dataType: 'json',
      })) as PushAdminStatus,
    serverUrl: (path) => client.getUrl(path),
    testTrakt: async (clientId) =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Trakt/Test'),
        data: JSON.stringify({ ClientId: clientId || null }),
        contentType: 'application/json',
        dataType: 'json',
      })) as TraktTestResult,
    checkForUpdates: () => getJson('Lumen/Admin/Updates'),
    installUpdate: async (version) =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Updates/Install'),
        data: JSON.stringify({ Version: version }),
        contentType: 'application/json',
        dataType: 'json',
      })) as UpdateStatus,
    restartServer: () => restartServer(client),
    getStorage: () => getJson('Lumen/Admin/Storage'),
    refreshStorage: async () =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Storage/Refresh'),
        dataType: 'json',
      })) as StorageStatus,
    getOptimizePreview: (codec, libraries, quality, limits) =>
      getJson(
        'Lumen/Admin/Optimize/Preview',
        codec || libraries || quality || limits
          ? {
              ...(codec ? { codec } : {}),
              ...(quality ? { quality } : {}),
              ...(limits ? { hdMbps: limits.hd, uhdMbps: limits.uhd } : {}),
              ...(libraries ? { libraries: libraries.join(',') || NO_LIBRARIES } : {}),
            }
          : undefined,
      ),
    getOptimizeStatus: (all) => getJson('Lumen/Admin/Optimize/Status', all ? { all: true } : undefined),
    startOptimize: () => optimizeAction('Lumen/Admin/Optimize/Start'),
    stopOptimize: () => optimizeAction('Lumen/Admin/Optimize/Stop'),
    compareOptimized: (id, from) => openCompareDialog(client, id, from),
    undoOptimize: (id) => optimizeAction(`Lumen/Admin/Optimize/Results/${encodeURIComponent(id)}/Undo`),
    retryOptimize: (id) => optimizeAction(`Lumen/Admin/Optimize/Results/${encodeURIComponent(id)}/Retry`),
    redoOptimize: (id) => optimizeAction(`Lumen/Admin/Optimize/Results/${encodeURIComponent(id)}/Redo`),
    getOriginalsDue: (days) => getJson('Lumen/Admin/Optimize/Originals/Due', { days }),
    keepHeldOriginals: () => optimizeAction('Lumen/Admin/Optimize/Originals/Keep'),
    holdReplacedOriginals: async (agreed) =>
      (await client.ajax({
        type: 'POST',
        url: client.getUrl('Lumen/Admin/Optimize/Originals/HoldReplaced'),
        data: JSON.stringify(agreed),
        contentType: 'application/json',
        dataType: 'json',
      })) as OptimizeDeleted,
    deleteOptimizeOriginals: async (set, skipReplaced) => {
      try {
        return (await client.ajax({
          type: 'POST',
          url: client.getUrl(
            'Lumen/Admin/Optimize/Originals/Delete',
            skipReplaced ? { set, skipReplaced } : { set },
          ),
          dataType: 'json',
        })) as OptimizeDeleted;
      } catch (error) {
        if (isResponse(error) && error.status === 409) return null;
        throw error;
      }
    },
    serverState: () => serverState(client),
  };
}
