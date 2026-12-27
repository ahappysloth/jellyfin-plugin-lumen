import { useEffect, useRef, useState } from 'preact/hooks';
import { detailsHash, getLayout } from '../compat/jellyfin';
import { Dropdown } from '../components/Dropdown';
import { formatDateTime, formatNumber, formatTimeLeft } from '../util/locale';
import type {
  AdminApi,
  LumenConfig,
  Option,
  OptimizeAction,
  OptimizeLimits,
  OptimizePreview,
  OptimizePreviewStatus,
  OptimizeResult,
  OptimizeStatus,
} from './adminApi';
import { libraryKey, libraryKeys } from './configModel';
import { Card, Field, inputValue, NumberField, Switch } from './controls';
import { fileCodecLabel, formatBitrate, formatBytes, formatFiles, resolutionLabel } from './storageFormat';

/** How often the card asks again while a scan or a run is under way. */
export const POLL_MS = 2000;

/** How long after Start the card keeps asking: Jellyfin answers before the run it queued has begun. */
export const START_WATCH_MS = 15_000;

export type Codec = 'hevc' | 'h264';
type Encoder = 'auto' | 'hardware' | 'software';
type Quality = 'standard' | 'higher' | 'highest';
type Location = 'library' | 'folder' | '';

/** The kinds of library Jellyfin reads no video in. Any other is offered, one Lumen doesn't know too. */
const WITHOUT_VIDEO: ReadonlySet<string> = new Set(['music', 'books', 'boxsets', 'playlists']);

/**
 * The optimizer's settings as the card shows them: a server without them, or with a value it no longer offers, gets the
 * defaults. Not so where files go: read as "in place of the originals", a value nobody here knows would have files
 * replaced and originals deleted, so it's '' (nothing chosen) and the optimizer stops at it too.
 */
export function optimizeSettings(config: LumenConfig): {
  enabled: boolean;
  codec: Codec;
  encoder: Encoder;
  quality: Quality;
  limits: OptimizeLimits;
  days: number;
  location: Location;
  folder: string;
  libraries: string[];
} {
  return {
    enabled: !!config.OptimizeEnabled,
    codec: config.OptimizeCodec === 'h264' ? 'h264' : 'hevc',
    encoder:
      config.OptimizeEncoder === 'hardware' || config.OptimizeEncoder === 'software'
        ? config.OptimizeEncoder
        : 'auto',
    quality: qualityOf(config.OptimizeQuality),
    limits: {
      hd: mbps(config.OptimizeHdMbps ?? RECOMMENDED.hd),
      uhd: mbps(config.OptimizeUhdMbps ?? RECOMMENDED.uhd),
    },
    days: Math.max(0, config.OptimizeOriginalsDays ?? 0),
    location: locationOf(config.OptimizeLocation ?? 'library'),
    folder: config.OptimizeFolder ?? '',
    libraries: libraryKeys(config.OptimizeLibraries),
  };
}

function qualityOf(value: string | undefined): Quality {
  return value === 'higher' || value === 'highest' ? value : 'standard';
}

const RECOMMENDED: OptimizeLimits = { hd: 8, uhd: 16 };

/** The highest data rate the server takes (OptimizeSettings.MaxMbps). */
const MAX_MBPS = 200;

function mbps(value: number): number {
  return Math.min(MAX_MBPS, Math.max(0, Math.trunc(value)));
}

function locationOf(value: string): Location {
  return value === 'folder' || value === 'library' ? value : '';
}

/** Whether the optimizer's settings differ from the saved ones: Start waits for a save, and the save bar says where. */
export function optimizeDirty(config: LumenConfig, saved: LumenConfig | null): boolean {
  return !saved || JSON.stringify(optimizeSettings(config)) !== JSON.stringify(optimizeSettings(saved));
}

/** After how many days a run deletes originals by itself; Infinity when it never does. */
function deletesAfter(config: LumenConfig): number {
  const { enabled, location, days } = optimizeSettings(config);
  return enabled && location === 'library' && days > 0 ? days : Infinity;
}

/**
 * Asked before a save: whether the admin agrees to what it would have the next run delete. The days count from when
 * each file was optimized, so choosing them, fewer of them, or turning on what makes them count (the optimizer,
 * optimized files in place of the originals) takes in the originals already kept that long.
 */
export async function agreesToDelete(
  api: AdminApi,
  confirm: (message: string) => boolean,
  config: LumenConfig,
  saved: LumenConfig | null,
): Promise<boolean> {
  const days = deletesAfter(config);
  if (!saved || days >= deletesAfter(saved)) return true;
  const than = `older than ${formatNumber(days)} ${days === 1 ? 'day' : 'days'}`;
  let due;
  try {
    due = await api.getOriginalsDue(days);
  } catch {
    return confirm(
      `Lumen couldn’t check which kept originals are already ${than}. The next run deletes any that are, and that can’t be undone: Undo stops working for those files. Save anyway?`,
    );
  }
  if (due.Count === 0) return true;
  const one = due.Count === 1;
  return confirm(
    `${formatNumber(due.Count)} kept ${one ? 'original is' : 'originals are'} already ${than} (${formatBytes(due.Size)}). ` +
      `The next run deletes ${one ? 'it' : 'them'}, and that can’t be undone: Undo stops working for ${one ? 'that file' : 'those files'}. Save anyway?`,
  );
}

const CODEC_OPTIONS: { value: Codec; label: string }[] = [
  { value: 'hevc', label: 'HEVC (H.265): smallest files' },
  { value: 'h264', label: 'H.264: plays on everything' },
];

const ENCODER_OPTIONS: { value: Encoder; label: string }[] = [
  { value: 'auto', label: 'Automatic' },
  { value: 'hardware', label: 'Graphics card' },
  { value: 'software', label: 'Processor' },
];

const ENCODER_HINTS: Record<Encoder, string> = {
  auto: 'Uses the graphics card Jellyfin transcodes with when it works, and the processor when it doesn’t.',
  hardware:
    'Fast, with slightly bigger files. Needs hardware acceleration set up under Dashboard → Playback → Transcoding.',
  software: 'Slow, with the smallest files. Works on any server.',
};

const QUALITY_OPTIONS: { value: Quality; label: string }[] = [
  { value: 'standard', label: 'Standard: smallest files' },
  { value: 'higher', label: 'Higher' },
  { value: 'highest', label: 'Highest: biggest files' },
];

const QUALITY_NAMES: Record<Quality, string> = {
  standard: 'Standard',
  higher: 'Higher',
  highest: 'Highest',
};

const QUALITY_HINTS: Record<Quality, string> = {
  standard: 'Smallest files, with a little detail lost.',
  higher: 'Bigger files than Standard, with less detail lost.',
  highest: 'Biggest files, with the least detail lost. More files come out no smaller and stay as they are.',
};

/** What each quality came to on real films and episodes: H.264 to HEVC on the processor, the picture scored by VMAF. */
const QUALITY_MEASURED: Record<Quality, string> = {
  standard: 'In tests on the processor, 25–75% smaller, with a picture score of about 93 out of 100.',
  higher: 'In tests on the processor, 5–65% smaller, with a picture score of about 94 out of 100.',
  highest: 'In tests on the processor, up to 55% smaller, with a picture score of about 95 out of 100.',
};

function qualityHint({
  quality,
  codec,
  encoder,
}: {
  quality: Quality;
  codec: Codec;
  encoder: Encoder;
}): string {
  return [
    QUALITY_HINTS[quality],
    // The other combinations weren't measured, so they get no numbers.
    codec === 'hevc' && encoder !== 'hardware' ? QUALITY_MEASURED[quality] : null,
    'Used for files optimized from now on. Once saved, files already made in this format can be redone under Activity, while their original is kept.',
  ]
    .filter(Boolean)
    .join(' ');
}

type Pick = 'recommended' | 'biggest' | 'more' | 'any' | 'custom';

const PICKS: Record<Exclude<Pick, 'custom'>, OptimizeLimits> = {
  recommended: RECOMMENDED,
  biggest: { hd: 12, uhd: 25 },
  more: { hd: 5, uhd: 10 },
  any: { hd: 0, uhd: 0 },
};

const PICK_OPTIONS: { value: Pick; label: string }[] = [
  { value: 'recommended', label: 'Recommended: large files' },
  { value: 'biggest', label: 'Only the largest files' },
  { value: 'more', label: 'Medium and large files' },
  { value: 'any', label: 'Any file that would shrink' },
  { value: 'custom', label: 'Custom…' },
];

function pickOf({ hd, uhd }: OptimizeLimits): Pick {
  const found = Object.entries(PICKS).find(([, limits]) => limits.hd === hd && limits.uhd === uhd);
  return found ? (found[0] as Pick) : 'custom';
}

const PICK_HINTS: Record<Pick, string> = {
  recommended: 'Smaller files already stream well, and re-encoding them costs detail for little space.',
  biggest: 'Fewer files are touched, and each one saves the most.',
  more: 'Saves more space, and takes longer.',
  any: 'Saves the most space, takes the longest, and costs some detail even in files that are already small.',
  custom: 'You choose the data rate a video must be over.',
};

function pickHint(pick: Pick, { hd, uhd }: OptimizeLimits): string {
  // Custom's own fields say the numbers.
  if (pick === 'custom' || pick === 'any') return PICK_HINTS[pick];
  return `Video over ${formatNumber(hd)} Mbps at 1080p, ${formatNumber(uhd)} at 4K, or ${formatNumber(hd / 2)} at 720p and smaller. ${PICK_HINTS[pick]}`;
}

const CODEC_HINTS: Record<Codec, string> = {
  hevc: 'H.264 and older video is re-encoded. Most devices from the last few years play HEVC; Jellyfin converts it for the rest.',
  h264: 'Only older formats (MPEG-2, MPEG-4, VC-1) are re-encoded. Everything plays H.264.',
};

const KEEP_DAYS = [0, 7, 30, 90];

const LOCATION_OPTIONS: { value: Location; label: string }[] = [
  { value: 'library', label: 'In place of the originals' },
  { value: 'folder', label: 'In another folder' },
];

const NO_LOCATION = { value: '' as const, label: 'Choose where…', disabled: true };

/** Why files are left alone, in the page's words (OptimizeSkip). */
export function skipLabel(reason: string, codec: string): string {
  switch (reason) {
    case 'NoFile':
      return 'No file Jellyfin can measure (.strm, remote)';
    case 'NotProbed':
      return 'Not read by Jellyfin yet';
    case 'Hdr':
      return 'HDR and Dolby Vision';
    case 'Interlaced':
      return 'Interlaced video';
    case 'ProgramStream':
      return 'DVD-style files (VOB, MPG) and disc images';
    case 'TooSmall':
      return 'Under 200 MB';
    case 'HighBitDepth':
      return '10-bit video, which H.264 would lose';
    case 'AlreadyEfficient':
      return codec === 'h264' ? 'Already H.264 or better' : 'Already HEVC or better';
    case 'AlreadyCompact':
      return 'Already small for their picture';
    case 'TriedBefore':
      return 'Tried before: no smaller, or failed its checks';
    case 'AlreadyOptimized':
      return 'Already optimized';
    case 'Undone':
      return 'Put back by you';
    case 'WithinLimit':
      return 'Not over the data rate chosen under Files to optimize';
    case 'OtherLibrary':
      return 'In a library that isn’t turned on below';
    default:
      return reason;
  }
}

type Tone = 'ok' | 'waiting' | 'problem' | 'plain';

const RESULTS: Record<OptimizeResult['State'], { label: string; tone: Tone; detail?: string }> = {
  Done: { label: 'Optimized', tone: 'ok' },
  NoSaving: { label: 'Kept original', tone: 'plain' },
  Failed: { label: 'Failed', tone: 'problem', detail: 'Original untouched' },
  Undone: { label: 'Original put back', tone: 'plain' },
  Swapping: { label: 'Interrupted', tone: 'waiting', detail: 'Put right at the next run' },
};

/** A result in a word or two. One that's in line again (cut short, or marked by the admin) is waiting, whatever became of it. */
function outcome(result: OptimizeResult): { label: string; tone: Tone; detail?: string } {
  const { label, tone, detail } = RESULTS[result.State] ?? { label: result.State, tone: 'plain' };
  if (result.Gone)
    return { label, tone: 'plain', detail: 'That file has since left your library or been replaced' };
  if (!result.Retry) return { label, tone, detail };
  return {
    label: 'Will be tried again',
    tone: 'waiting',
    detail: result.State === 'Failed' ? detail : `Last time: ${label.toLowerCase()}`,
  };
}

/** The tries of one library file: how it stands now, and what came before. */
interface FileTries {
  file: string;
  now: OptimizeResult;
  before: OptimizeResult[];
}

function byFile(results: OptimizeResult[]): FileTries[] {
  const files = new Map<string, FileTries>();
  for (const r of results) {
    const known = files.get(r.File);
    if (known) known.before.push(r);
    else files.set(r.File, { file: r.File, now: r, before: [] });
  }
  return [...files.values()];
}

/** Whether a file is left for the admin to deal with: interrupted, or failed with nothing more to happen by itself. */
function needsAttention({ now, before }: FileTries): boolean {
  return (
    [now, ...before].some((r) => r.State === 'Swapping') ||
    (now.State === 'Failed' && !now.Retry && !now.Gone)
  );
}

/**
 * Asks the server on mount and whenever `key` changes, and again every `pollMs` while `again` says so and the page is
 * showing. A request that fails while it was asking again doesn't end that: `failed` says the value is stale, and the
 * next answer clears it. jellyfin-web keeps pages it has left without unmounting them, so a copy that's gone stops
 * asking.
 */
export function usePolled<T>(
  root: { current: HTMLElement | null },
  ask: () => Promise<T>,
  again: (value: T) => boolean,
  key: string,
  pollMs: number,
): { value: T | null; failed: boolean; set: (value: T) => void; reload: () => void } {
  const [value, setValue] = useState<T | null>(null);
  const [failed, setFailed] = useState(false);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const live = useRef(true);
  const due = useRef(false);
  // The latest request wins: an answer for a codec the admin has since changed away from is dropped.
  const turn = useRef(0);
  const latest = useRef({ ask, again });
  latest.current = { ask, again };
  const last = useRef<T | null>(null);

  const accept = (next: T): void => {
    last.current = next;
    setValue(next);
    setFailed(false);
    clearTimeout(timer.current);
    if (latest.current.again(next)) timer.current = setTimeout(poll, pollMs);
  };
  const load = async (): Promise<void> => {
    clearTimeout(timer.current);
    const mine = ++turn.current;
    try {
      const next = await latest.current.ask();
      if (live.current && mine === turn.current) accept(next);
    } catch {
      if (!live.current || mine !== turn.current) return;
      setFailed(true);
      if (last.current !== null && latest.current.again(last.current))
        timer.current = setTimeout(poll, pollMs);
    }
  };
  const poll = (): void => {
    if (!root.current?.isConnected) return;
    if (document.hidden) {
      due.current = true;
      return;
    }
    void load();
  };

  useEffect(() => {
    live.current = true;
    void load();
    const onVisibility = (): void => {
      if (document.hidden || !due.current) return;
      due.current = false;
      poll();
    };
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      live.current = false;
      clearTimeout(timer.current);
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [key]);

  return {
    value,
    failed,
    set: (next) => {
      turn.current++;
      accept(next);
    },
    reload: () => void load(),
  };
}

/**
 * Optimize: what re-encoding the library would save, the few choices it takes, and what it has done. The preview only
 * reads Jellyfin's library. Nothing is re-encoded until the switch is on and saved; then a run starts each night, or
 * from Start. Every new file is checked and compared with its original on the server, and takes its place only when
 * it's smaller; the original is kept for Undo until it's deleted here (or after the days chosen). Undo and deleting
 * originals stay available with the switch off: they're how an admin gets back from, or finishes, what it did.
 */
export function OptimizeSettings({
  api,
  config,
  saved,
  libraries = [],
  librariesFailed = false,
  update,
  busy,
  confirm,
  revision,
  pollMs = POLL_MS,
  startWatchMs = START_WATCH_MS,
}: {
  api: AdminApi;
  config: LumenConfig;
  /** The configuration as last saved: what the server's optimizer goes by. */
  saved: LumenConfig | null;
  /** The server's libraries, to choose from. */
  libraries?: Option[];
  /** The libraries couldn't be loaded: an empty list then says nothing about what Jellyfin has. */
  librariesFailed?: boolean;
  update: (patch: Partial<LumenConfig>) => void;
  /** A save or reset is in flight. */
  busy: boolean;
  confirm: (message: string) => boolean;
  /** Changes when Discard puts the settings back: what's open starts again from them. */
  revision?: number;
  pollMs?: number;
  startWatchMs?: number;
}) {
  const settings = optimizeSettings(config);
  const unsaved = optimizeDirty(config, saved);
  const rootRef = useRef<HTMLDivElement>(null);
  // Asked for the libraries turned on now, saved or not, as it is for the format and quality: what's shown is what saving would do.
  const chosen = settings.libraries.join(',');
  const picked = `${settings.quality}|${settings.limits.hd}|${settings.limits.uhd}`;
  const preview = usePolled<AskedPreview>(
    rootRef,
    async () => ({
      ...(await api.getOptimizePreview(
        settings.codec,
        settings.libraries,
        settings.quality,
        settings.limits,
      )),
      asked: chosen,
      picked,
    }),
    (p) => p.State === 'Computing',
    `${settings.codec}|${picked}|${chosen}`,
    pollMs,
  );
  // Written as the server stores them, so a choice put back as it was is the saved one again.
  const toggleLibrary = (id: string, on: boolean): void => {
    const key = libraryKey(id);
    const rest = settings.libraries.filter((l) => l !== key);
    update({ OptimizeLibraries: on && key ? [...rest, key].sort() : rest });
  };
  // By name: Jellyfin's own order is its folders'. A library Jellyfin gave no id can't be chosen, so it isn't offered,
  // nor is one of music or books, unless it was chosen when all were: it stays until a save without it.
  const savedLibraries = libraryKeys(saved?.OptimizeLibraries);
  const offered = libraries
    .filter((l) => {
      const key = libraryKey(l.id);
      return key !== '' && (!WITHOUT_VIDEO.has(l.type ?? '') || savedLibraries.includes(key));
    })
    .sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true }));
  // Chosen, and no longer in Jellyfin: shown so they can be turned off, which nothing else would do.
  const gone = librariesFailed
    ? []
    : settings.libraries.filter((key) => !libraries.some((l) => libraryKey(l.id) === key));
  // What each library would save, for its row. Only once the answer is for the format, quality and data rates picked now.
  const answered =
    preview.value?.Preview?.Codec === settings.codec && preview.value.picked === picked
      ? preview.value
      : null;
  const savings = new Map((answered?.Preview?.Libraries ?? []).map((l) => [libraryKey(l.Id), l.Candidates]));
  const previewed = answered?.State === 'Ready';
  // Every result that can still be undone or tried again, however old, once asked for: the latest results alone would
  // hide them.
  const [showAll, setShowAll] = useState(false);
  const showingAll = useRef(showAll);
  showingAll.current = showAll;
  // Start is answered before the run has begun, with a status that says nothing is running: the card goes on asking
  // for a while, so the run shows up (with its Stop) without a reload.
  const watchUntil = useRef(0);
  const activity = usePolled<OptimizeStatus>(
    rootRef,
    () => api.getOptimizeStatus(showAll),
    (s) => {
      if (s.Running) watchUntil.current = 0;
      return s.Running || Date.now() < watchUntil.current;
    },
    // Which files can be made again goes by the saved settings, so a save asks anew.
    `${showAll ? 'status-all' : 'status'}|${saved ? JSON.stringify(optimizeSettings(saved)) : ''}`,
    pollMs,
  );
  // The end of a scan can settle results: a failed file that has left the library is only known to be gone from it.
  // So results compared with another scan than the preview's are asked for again, once for each scan.
  const scanned = preview.value?.State === 'Ready' ? preview.value.Preview?.ComputedAt : undefined;
  const compared = activity.value && (activity.value.ScannedAt ?? null);
  const askedFor = useRef<string | undefined>(undefined);
  useEffect(() => {
    if (!scanned || !activity.value || compared === scanned || askedFor.current === scanned) return;
    askedFor.current = scanned;
    activity.reload();
  }, [scanned, compared]);
  const [acting, setActing] = useState(false);
  const [problems, setProblems] = useState<string[]>([]);
  const [notice, setNotice] = useState('');

  const act = async (action: () => Promise<OptimizeAction>, starts = false): Promise<void> => {
    setActing(true);
    setProblems([]);
    setNotice('');
    try {
      const result = await action();
      if (!result.ok) {
        setProblems(result.errors);
        // A refusal usually means the page is behind (a result changed, a job was interrupted): show what's there now.
        activity.reload();
      } else {
        if (starts) watchUntil.current = Date.now() + startWatchMs;
        // An action answers with the latest results only: the full list is asked for again, also when it was only
        // asked for while the action was under way.
        if (showingAll.current) activity.reload();
        else activity.set(result.status);
        // A file put back, or to be tried again, counts in what's left to save.
        preview.reload();
      }
    } catch {
      setProblems(['Jellyfin didn’t answer. Try again in a moment.']);
    } finally {
      setActing(false);
    }
  };

  const status = activity.value;
  const running = !!status?.Running;
  // Originals agreed to be deleted though their file was since replaced: kept one more day first.
  const heldCount = status?.Totals.OriginalsHeld ?? 0;
  const heldSize = status?.Totals.OriginalsHeldSize ?? 0;
  const heldUntil = status?.Totals.OriginalsHeldUntil;
  // Older files the list leaves out, that something can still be done with.
  const more = status?.More ?? 0;
  const files = byFile(status?.Recent ?? []);
  const attention = files.filter(needsAttention);
  const others = files.filter((f) => !needsAttention(f));
  // A run that just ended has changed what's left to do.
  const wasRunning = useRef(false);
  useEffect(() => {
    if (wasRunning.current && !running) preview.reload();
    wasRunning.current = running;
  }, [running]);

  const undo = (result: OptimizeResult): void => {
    const message = result.OriginalKept
      ? `Put the original of “${result.Name}” back? The optimized file is deleted.`
      : `Delete the optimized copy of “${result.Name}”? The file in your library isn’t touched.`;
    if (confirm(message)) void act(() => api.undoOptimize(result.Id));
  };

  // What Redo makes files at: the server goes by what's saved.
  const redoAt = QUALITY_NAMES[qualityOf(saved?.OptimizeQuality)];
  const redo = (result: OptimizeResult): void => {
    if (
      confirm(
        `Make “${result.Name}” again at ${redoAt} quality? Its original is put back and the optimized file is deleted. ` +
          'The optimizer then starts with this file and goes on with any others waiting. If the new file comes out no smaller, the original stays.',
      )
    )
      void act(() => api.redoOptimize(result.Id), true);
  };

  // A swap that was interrupted is put right by a run even with the optimizer off.
  const cannotStart =
    !saved?.OptimizeEnabled && !activity.value?.Totals.Interrupted
      ? 'Turn the optimizer on and save to start it.'
      : unsaved
        ? 'Save your changes first.'
        : '';

  // By file, so that one opened stays open when what was pressed in it moves the file to the other list.
  const openHistories = useRef(new Map<string, boolean>());
  const results = {
    disabled: acting || running,
    redoAt,
    // It starts a run, so it waits for what Start waits for.
    cannotRedo: busy || !!cannotStart,
    openHistories: openHistories.current,
    // Only said where a run would otherwise delete it for its age.
    sayKeptUntil: deletesAfter(saved ?? config) < Infinity,
    onUndo: undo,
    onRedo: redo,
    onCompare: (result: OptimizeResult, button: Element) => api.compareOptimized(result.Id, button),
    onRetry: (result: OptimizeResult) => void act(() => api.retryOptimize(result.Id)),
  };

  // How many originals of replaced files the admin was asked about and kept, so the next ask names the ones after
  // them: otherwise the same first few would stand in the way of the rest for good.
  const keptReplaced = useRef(0);

  const deleteOriginals = async (): Promise<void> => {
    if (!status) return;
    const set = status.Totals.OriginalsSet;
    // The ones already held to be deleted were agreed to: they're not asked about again.
    const kept = status.Totals.OriginalsKept - heldCount;
    const size = status.Totals.OriginalsSize - heldSize;
    if (
      !confirm(
        `Delete ${formatNumber(kept)} kept ${kept === 1 ? 'original' : 'originals'} (${formatBytes(size)})? ` +
          'This frees the space and can’t be undone: Undo stops working for those files.',
      )
    )
      return;
    setActing(true);
    setProblems([]);
    setNotice('');
    try {
      // What was agreed to goes with the request: if the kept originals are no longer the ones this page showed (a
      // run added one, another was put back), the server deletes none and the new total is shown to be confirmed.
      const done = await api.deleteOptimizeOriginals(set, keptReplaced.current);
      if (!done)
        setProblems([
          'The kept originals have changed since this page loaded. Check the new total and confirm again.',
        ]);
      else {
        let { Deleted: deleted, Freed: freed } = done;
        let held = 0;
        let heldBytes = 0;
        const problems = [...done.Problems];
        // An original whose file was since replaced in the library (an upgrade does this) isn't deleted with the
        // rest: Lumen never checked the file that's there now. Every one that would go is named, and only those go.
        const replaced = done.Replaced ?? [];
        // None left after the ones already asked about: the next ask starts from the top.
        if (replaced.length === 0) keptReplaced.current = 0;
        else {
          const one = replaced.length === 1;
          const more = done.ReplacedMore ?? 0;
          const size = replaced.reduce((sum, r) => sum + r.Size, 0);
          const again = `${formatNumber(more)} more like ${one ? 'it' : 'these'} ${more === 1 ? 'is' : 'are'} asked about when you choose “Delete kept originals” again.`;
          // The file is named with the title: two versions of a film, or two parts, share a title.
          const names = replaced.map((r) => [r.Name, r.File].filter(Boolean).join('\n    ') || r.Id);
          const agreed = confirm(
            `${one ? 'One kept original belongs to a file that was' : `${formatNumber(replaced.length)} kept originals belong to files that were`} ` +
              `since replaced or changed in your library (an upgrade by Radarr or Sonarr does this):\n\n${names.join('\n')}\n\n` +
              `Undo can’t put ${one ? 'it' : 'them'} back. Lumen hasn’t checked the ${one ? 'file' : 'files'} there now, so make sure ${one ? 'it plays' : 'they play'}. ` +
              `Delete ${one ? 'this original' : 'these originals'} too (${formatBytes(size)})? ` +
              `${one ? 'It’s' : 'They’re'} kept one more day first, and “Keep ${one ? 'it' : 'them'} after all” on this page stops it until then. After that it can’t be undone.` +
              (more > 0 ? ` ${again}` : ''),
          );
          // Past the last of them, the next ask starts from the top.
          keptReplaced.current = more > 0 ? keptReplaced.current + (agreed ? 0 : replaced.length) : 0;
          if (!agreed)
            problems.push(
              `${formatNumber(replaced.length)} ${one ? 'original was' : 'originals were'} kept: ${one ? 'its file was' : 'their files were'} replaced or changed in your library.` +
                (more > 0 ? ` ${again}` : ''),
            );
          else
            try {
              const also = await api.holdReplacedOriginals(replaced);
              deleted += also.Deleted;
              freed += also.Freed;
              held = also.Held ?? 0;
              heldBytes = also.HeldSize ?? 0;
              problems.push(...also.Problems);
            } catch {
              // What the first request deleted is still said below.
              problems.push(
                'Jellyfin didn’t answer about the replaced files, so some of their originals may already be held to be deleted. Check below before trying again.',
              );
            }
        }
        setProblems(problems);
        setNotice(
          [
            deleted > 0 &&
              `Deleted ${formatNumber(deleted)} ${deleted === 1 ? 'original' : 'originals'}, freeing ${formatBytes(freed)}.`,
            held > 0 &&
              `${formatNumber(held)} ${held === 1 ? 'original' : 'originals'} (${formatBytes(heldBytes)}) will be deleted in a day, unless you keep ${held === 1 ? 'it' : 'them'} after all.`,
          ]
            .filter(Boolean)
            .join(' '),
        );
      }
      activity.reload();
    } catch {
      setProblems(['Jellyfin didn’t answer. Try again in a moment.']);
    } finally {
      setActing(false);
    }
  };

  const keepOptions = (KEEP_DAYS.includes(settings.days) ? KEEP_DAYS : [...KEEP_DAYS, settings.days])
    .sort((a, b) => a - b)
    .map((days) => ({
      value: String(days),
      label: days === 0 ? 'Keep until I delete them' : `Delete after ${days} ${days === 1 ? 'day' : 'days'}`,
    }));

  return (
    <Card
      title="Optimize"
      intro="Re-encodes the videos that would be much smaller, and uses a new file only if it passes its checks and really is smaller. Re-encoding loses some picture quality. Originals are kept until you delete them, or for the days you choose."
    >
      <div ref={rootRef} class="lmna-optimize">
        <Preview
          status={preview.value}
          failed={preview.failed}
          current={answered?.asked === chosen}
          chosen={chosen}
        />

        {/* Said plainly and always in view: nothing here measures the picture, so nothing here may promise it. */}
        <section class="lmna-storage__section" aria-label="What re-encoding changes">
          <h2>What re-encoding changes</h2>
          <ul class="lmna-optimize__facts">
            <li>
              <strong>It is lossy, not lossless.</strong> The video is compressed a second time, so some
              picture detail is lost in every file. How much shows depends on the video (film grain and dark
              scenes lose the most) and can’t be known before it’s encoded.
            </li>
            <li>
              <strong>Left as they are:</strong> every audio track, the subtitles and the chapters are copied,
              not re-encoded (text subtitles in an MP4 are converted to MP4’s own kind). The picture keeps its
              size, frame rate and bit depth.
            </li>
            <li>
              <strong>Checked on every new file:</strong> that it’s smaller, runs as long, has its frames and
              every audio and subtitle track, and plays from start to end without errors.
            </li>
            <li>
              <strong>Not checked: how the picture looks.</strong> Watch an optimized file before its original
              is deleted. Until then Undo puts the original back; after that the loss can’t be undone.
            </li>
          </ul>
        </section>

        <section class="lmna-storage__section" aria-label="Optimizer settings">
          <h2>Settings</h2>
          <Switch
            label="Optimize my library"
            hint="Runs every night at 2:00 and waits while anyone is watching. Jellyfin’s Scheduled Tasks page can change the time."
            checked={settings.enabled}
            onChange={(v) => update({ OptimizeEnabled: v })}
          />
          <fieldset class="lmna-optimize__libraries">
            <legend>Libraries to optimize</legend>
            <p class="lmna-storage__when">
              Only files in the libraries turned on here are optimized. A library you add to Jellyfin later
              stays off until you turn it on. Undo and deleting originals work for every file already
              optimized, whatever is turned on.
            </p>
            {librariesFailed ? (
              <p class="lmna-optimize__message">
                Couldn’t load the libraries to choose from. The saved choice is kept; reload the page to try
                again.
              </p>
            ) : (
              offered.length === 0 && (
                <p class="lmna-empty">Jellyfin has no video libraries to choose from.</p>
              )
            )}
            {offered.map((l) => {
              const saves = savings.get(libraryKey(l.id));
              return (
                <Switch
                  key={l.id}
                  label={l.name}
                  hint={
                    saves
                      ? `About ${formatBytes(Math.max(0, saves.Size - saves.EstimatedSize))} to save · ${formatFiles(saves.Files)}`
                      : previewed
                        ? 'Nothing to optimize right now'
                        : undefined
                  }
                  checked={settings.libraries.includes(libraryKey(l.id))}
                  onChange={(v) => toggleLibrary(l.id, v)}
                />
              );
            })}
            {gone.map((key) => (
              <Switch
                key={key}
                label={`A library no longer in Jellyfin (${key.slice(0, 8)})`}
                hint="Still chosen, though there’s nothing in it to optimize. Turn it off to drop it."
                checked
                onChange={() => toggleLibrary(key, false)}
              />
            ))}
            {settings.enabled && settings.libraries.length === 0 && (
              <p class="lmna-optimize__message">
                Turn on at least one library: with none, nothing is optimized.
              </p>
            )}
            {settings.enabled && gone.length > 0 && gone.length === settings.libraries.length && (
              <p class="lmna-optimize__message">
                No library that’s turned on is in Jellyfin any more, so nothing is optimized.
              </p>
            )}
          </fieldset>
          <div class="lmna-grid lmna-optimize__choices">
            <Field label="Format" hint={CODEC_HINTS[settings.codec]}>
              <Dropdown
                label="Format"
                hideLabel
                value={settings.codec}
                options={CODEC_OPTIONS}
                onChange={(v) => update({ OptimizeCodec: v })}
              />
            </Field>
            <Field label="Encoding method" hint={ENCODER_HINTS[settings.encoder]}>
              <Dropdown
                label="Encoding method"
                hideLabel
                value={settings.encoder}
                options={ENCODER_OPTIONS}
                onChange={(v) => update({ OptimizeEncoder: v })}
              />
            </Field>
            <Field label="Quality" hint={qualityHint(settings)}>
              <Dropdown
                label="Quality"
                hideLabel
                value={settings.quality}
                options={QUALITY_OPTIONS}
                onChange={(v) => update({ OptimizeQuality: v })}
              />
            </Field>
            <FilesToOptimize key={revision} limits={settings.limits} update={update} />
            <Field
              label="Originals"
              hint={
                settings.location !== 'folder'
                  ? `The original is what Undo puts back. Until it’s deleted, each optimized file takes up extra space. A new file is only started if its disk would still have 5% free (512 MB to 50 GB).${settings.days > 0 ? ' The days count from when each file was optimized, so this covers originals you already keep.' : ''}`
                  : (status?.Totals.OriginalsKept ?? 0) - heldCount > 0
                    ? `In another folder the originals stay in your library, so there’s nothing to delete. The ones kept from before stay until you delete them yourself${heldCount > 0 ? ', apart from those already set to be deleted' : ''}.`
                    : 'In another folder the originals stay in your library, so there’s nothing to delete.'
              }
            >
              <Dropdown
                label="Originals"
                hideLabel
                value={String(settings.days)}
                options={keepOptions}
                disabled={settings.location === 'folder'}
                onChange={(v) => update({ OptimizeOriginalsDays: Number.parseInt(v, 10) || 0 })}
              />
            </Field>
            <Field
              label="Optimized files go"
              hint={
                settings.location === ''
                  ? 'The saved choice isn’t one this version of Lumen knows, so nothing is optimized until you choose again and save.'
                  : settings.location === 'folder'
                    ? 'Your library isn’t touched. The new files take up extra space, and nothing is saved until you switch to them yourself. A new file is only started if its disk would still have 5% free (512 MB to 50 GB).'
                    : 'Each original moves to a hidden .lumen folder in the same library folder. A file that isn’t MKV or MP4 gets a new name (.mkv, or .mp4 for M4V and MOV), which Jellyfin lists as a new item.'
              }
            >
              <Dropdown
                label="Optimized files go"
                hideLabel
                value={settings.location}
                options={settings.location === '' ? [NO_LOCATION, ...LOCATION_OPTIONS] : LOCATION_OPTIONS}
                onChange={(v) => update({ OptimizeLocation: v })}
              />
            </Field>
            {settings.location === 'folder' && (
              <Field label="Folder" hint="A full path on the server, as Jellyfin sees it.">
                <input
                  type="text"
                  value={settings.folder}
                  placeholder="/media/optimized"
                  autocomplete="off"
                  spellcheck={false}
                  onInput={(e) => update({ OptimizeFolder: inputValue(e) })}
                />
              </Field>
            )}
          </div>
        </section>

        <section class="lmna-storage__section lmna-optimize__activity" aria-label="Optimizer activity">
          <h2>Activity</h2>
          {activity.failed && !status && (
            <p role="alert" class="lmn-admin__updates-error">
              Couldn’t load the optimizer’s status. Reload the page to try again.
            </p>
          )}
          {status && (
            <>
              <div aria-live="polite">
                {running ? (
                  <Running status={status} />
                ) : (
                  status.Message && <p class="lmna-optimize__message">{status.Message}</p>
                )}
                {notice && <p class="lmna-optimize__message">{notice}</p>}
                {activity.failed && (
                  <p class="lmna-optimize__message">
                    Couldn’t refresh the optimizer’s status, so this may be out of date.
                    {running ? ' Trying again…' : ' Reload the page to try again.'}
                  </p>
                )}
              </div>
              {problems.length > 0 && (
                <div role="alert" class="lmn-admin__updates-error">
                  {problems.map((p) => (
                    <p key={p}>{p}</p>
                  ))}
                </div>
              )}
              <div class="lmna-row lmna-optimize__actions">
                {running ? (
                  <button
                    type="button"
                    class="lmna-btn"
                    disabled={acting}
                    onClick={() => void act(api.stopOptimize)}
                  >
                    Stop
                  </button>
                ) : (
                  <button
                    type="button"
                    class="lmna-btn lmna-btn--primary"
                    disabled={acting || busy || !!cannotStart}
                    onClick={() => void act(api.startOptimize, true)}
                  >
                    Start now
                  </button>
                )}
                {!running && cannotStart && <span class="lmna-optimize__why">{cannotStart}</span>}
              </div>

              {status.Totals.Files > 0 && (
                <Savings totals={status.Totals} running={running} days={deletesAfter(saved ?? config)} />
              )}
              {status.Totals.Copies > 0 && (
                <p class="lmna-optimize__totals">
                  <strong>{formatFiles(status.Totals.Copies)}</strong>{' '}
                  <span class="lmna-storage__files">
                    copied to the other folder, optimized ({formatBytes(status.Totals.CopiesSize)}). Nothing
                    is saved until you switch to them and remove the files in your library.
                  </span>
                </p>
              )}
              {heldCount > 0 && (
                <>
                  <p class="lmna-optimize__totals">
                    <strong>{formatBytes(heldSize)}</strong>{' '}
                    <span class="lmna-storage__files">
                      in {formatNumber(heldCount)} {heldCount === 1 ? 'original' : 'originals'} you agreed to
                      delete though {heldCount === 1 ? 'its file was' : 'their files were'} replaced in your
                      library.{' '}
                      {heldCount === 1
                        ? 'It is deleted'
                        : 'Each is deleted a day after you agreed to it, the first'}{' '}
                      at the first run
                      {heldUntil
                        ? ` after ${formatDateTime(new Date(heldUntil))}`
                        : ' a day after you agreed'}
                      , and only if the {heldCount === 1 ? 'file' : 'files'} there now{' '}
                      {heldCount === 1 ? 'is' : 'are'} still the same.
                    </span>
                  </p>
                  <div class="lmna-row">
                    <button
                      type="button"
                      class="lmna-btn"
                      disabled={acting}
                      onClick={() => void act(() => api.keepHeldOriginals())}
                    >
                      Keep {heldCount === 1 ? 'it' : 'them'} after all
                    </button>
                  </div>
                </>
              )}
              {status.Totals.OriginalsKept - heldCount > 0 && (
                <div class="lmna-row">
                  <button
                    type="button"
                    class="lmna-btn"
                    disabled={acting || running}
                    onClick={() => void deleteOriginals()}
                  >
                    Delete kept originals…
                  </button>
                </div>
              )}

              {attention.length > 0 && <Results title="Needs attention" files={attention} {...results} />}
              {others.length > 0 && <Results title="Latest results" files={others} {...results} />}
              {!showAll && more > 0 && (
                <div class="lmna-row">
                  <button type="button" class="lmna-btn" onClick={() => setShowAll(true)}>
                    {`Show ${formatNumber(more)} older ${more === 1 ? 'file' : 'files'}`}
                  </button>
                </div>
              )}
            </>
          )}
        </section>
      </div>
    </Card>
  );
}

/**
 * What optimizing came to, in two steps: what the files take before and after, then what that means for the disk now.
 * Both count the same way, against what the files took before: while an original is kept the disk holds both versions,
 * so it's fuller than it was, and only gains once the original is deleted.
 */
function Savings({
  totals,
  running,
  days,
}: {
  totals: OptimizeStatus['Totals'];
  running: boolean;
  days: number;
}) {
  // The ones held to be deleted are spoken of apart, with their own day.
  const held = totals.OriginalsHeld ?? 0;
  const kept = totals.OriginalsKept - held;
  const size = totals.OriginalsSize - (totals.OriginalsHeldSize ?? 0);
  // Less in use than before, or more when it's below zero.
  const less = totals.Before - totals.After - totals.OriginalsSize;
  return (
    <>
      <p class="lmna-optimize__totals">
        <strong>{formatFiles(totals.Files)} optimized</strong>{' '}
        <span class="lmna-storage__files">
          {formatBytes(totals.Before)} before, {formatBytes(totals.After)} after. This counts only the files
          Lumen has optimized, not your whole library.
        </span>
      </p>
      <p class="lmna-optimize__totals">
        <strong>
          {less > 0
            ? `${formatBytes(less)} saved so far`
            : less < 0
              ? `${formatBytes(-less)} more in use for now`
              : 'No change in space so far'}
        </strong>{' '}
        <span class="lmna-storage__files">
          {keptOriginals(totals, running, kept, size, less + size, days)}
        </span>
      </p>
    </>
  );
}

/** What's still kept, what deleting it does to the disk, and when that happens. */
function keptOriginals(
  totals: OptimizeStatus['Totals'],
  running: boolean,
  kept: number,
  size: number,
  lessAfter: number,
  days: number,
): string {
  if (kept === 0) {
    if (totals.OriginalsKept > 0) return 'The originals still kept are set to be deleted, as said below.';
    // An interrupted file's original may still be somewhere: nothing is claimed of it. During a run none is counted.
    return running || totals.Interrupted > 0 ? '' : 'The originals have been deleted.';
  }
  const one = kept === 1;
  const after =
    lessAfter > 0 ? `, and these files then take ${formatBytes(lessAfter)} less than before optimizing` : '';
  return (
    `${formatNumber(kept)} ${one ? 'original is' : 'originals are'} still kept next to the optimized ${one ? 'version' : 'versions'}. ` +
    `Deleting ${one ? 'it' : 'them'} frees ${formatBytes(size)}${after}. ` +
    (days < Infinity
      ? `Lumen deletes an original by itself ${formatNumber(days)} ${days === 1 ? 'day' : 'days'} after its file was optimized, at the next run, unless that file has been replaced since or the list below says the original is kept longer.`
      : `${one ? 'It stays' : 'They stay'} until you delete ${one ? 'it' : 'them'}.`)
  );
}

interface ResultActions {
  disabled: boolean;
  /** The quality Redo makes a file at, as its button says it. */
  redoAt: string;
  cannotRedo: boolean;
  /** The files whose earlier attempts the admin opened or closed, kept across both lists. */
  openHistories: Map<string, boolean>;
  sayKeptUntil: boolean;
  onUndo: (result: OptimizeResult) => void;
  onRedo: (result: OptimizeResult) => void;
  onCompare: (result: OptimizeResult, button: Element) => void;
  onRetry: (result: OptimizeResult) => void;
}

/** One row per library file, saying how it stands now, with its earlier tries folded away under it. */
function Results({ title, files, ...actions }: { title: string; files: FileTries[] } & ResultActions) {
  // A remote's D-pad only stops at what takes focus: without a stop on each, a long history would be scrolled past.
  const tv = getLayout() === 'tv';
  return (
    <>
      <h3 class="lmna-optimize__heading">{title}</h3>
      <ol class="lmna-optimize__results" aria-label={title}>
        {files.map(({ file, now, before }) => {
          const { label, tone } = outcome(now);
          const tries = Math.max(now.Tries - 1, before.length);
          const earlier = `${formatNumber(tries)} earlier ${tries === 1 ? 'attempt' : 'attempts'}`;
          return (
            <li key={file} class="lmna-optimize__file">
              <div class="lmna-optimize__result">
                <div class="lmna-optimize__told">
                  <div class="lmna-optimize__name">
                    <a class="lmna-top__title" href={detailsHash(now.ItemId)}>
                      {now.Name}
                    </a>
                    <span class={`lmna-optimize__status lmna-optimize__status--${tone}`}>{label}</span>
                  </div>
                  <div class="lmna-optimize__detail">{detailsOf(now, actions.sayKeptUntil)}</div>
                </div>
                <ResultButtons result={now} {...actions} />
              </div>
              {before.length > 0 && (
                // Open from the start where an earlier try still has something to press, or was interrupted: folded
                // away, nobody would know.
                <details
                  class="lmna-optimize__more"
                  open={
                    actions.openHistories.get(file) ??
                    before.some((r) => r.CanUndo || r.CanRetry || r.State === 'Swapping')
                  }
                  onToggle={(e) => actions.openHistories.set(file, e.currentTarget.open)}
                >
                  <summary class="focusable" aria-label={`${earlier} at ${now.Name}`}>
                    {earlier}
                  </summary>
                  <ol class="lmna-optimize__history">
                    {before.map((r) => (
                      <li key={r.Id} class="lmna-optimize__result">
                        {/* The stop is beside the buttons, not around them: from around them a remote can't get in. */}
                        <div
                          class={`lmna-optimize__told lmna-optimize__detail${tv ? ' lmna-storage__stop focusable' : ''}`}
                          tabIndex={tv ? 0 : undefined}
                        >
                          {`${outcome(r).label} · ${detailsOf(r, actions.sayKeptUntil)}`}
                        </div>
                        <ResultButtons result={r} {...actions} />
                      </li>
                    ))}
                    {tries > before.length && (
                      <li class="lmna-optimize__detail">
                        Only the latest attempts are shown, and any that can still be undone.
                      </li>
                    )}
                  </ol>
                </details>
              )}
            </li>
          );
        })}
      </ol>
    </>
  );
}

function detailsOf(r: OptimizeResult, sayKeptUntil: boolean): string {
  return [
    r.State === 'Done'
      ? `${formatBytes(r.SourceSize)} → ${formatBytes(r.OptimizedSize)}`
      : formatBytes(r.SourceSize),
    outcome(r).detail,
    r.Quality && (r.State === 'Done' || r.State === 'NoSaving') ? `${qualityOf(r.Quality)} quality` : null,
    r.State === 'Done' && !r.OriginalKept && !r.CanUndo ? 'original deleted' : null,
    r.Reason,
    r.KeptUntil && sayKeptUntil
      ? `original kept until at least ${formatDateTime(new Date(r.KeptUntil))}`
      : null,
    formatDateTime(new Date(r.At)),
  ]
    .filter(Boolean)
    .join(' · ');
}

function ResultButtons({
  result,
  disabled,
  redoAt,
  cannotRedo,
  onUndo,
  onRedo,
  onCompare,
  onRetry,
}: { result: OptimizeResult } & ResultActions) {
  // A copy in another folder can be undone, and its original is the library's own file. Not on a TV, as in a title's
  // menu (views/itemMenu/itemMenu.ts).
  const comparable =
    result.State === 'Done' && (result.OriginalKept || result.CanUndo) && getLayout() !== 'tv';
  if (!comparable && !result.CanRedo && !result.CanUndo && !result.CanRetry) return null;
  return (
    <div class="lmna-optimize__acts">
      {result.CanRedo && (
        <button
          type="button"
          class="lmna-btn lmna-optimize__act"
          disabled={disabled || cannotRedo}
          aria-label={`Redo at ${redoAt}: ${result.Name}`}
          onClick={() => onRedo(result)}
        >
          Redo at {redoAt}
        </button>
      )}
      {comparable && (
        <button
          type="button"
          class="lmna-btn lmna-optimize__act"
          aria-label={`Compare ${result.Name} with its original`}
          onClick={(e) => onCompare(result, e.currentTarget)}
        >
          Compare
        </button>
      )}
      {result.CanUndo && (
        <button
          type="button"
          class="lmna-btn lmna-optimize__act"
          disabled={disabled}
          aria-label={`Undo ${result.Name}`}
          onClick={() => onUndo(result)}
        >
          Undo
        </button>
      )}
      {result.CanRetry && (
        <button
          type="button"
          class={`lmna-btn lmna-optimize__act${result.State === 'Failed' && !result.Retry ? ' lmna-btn--primary' : ''}`}
          disabled={disabled}
          aria-label={`Try again: ${result.Name}`}
          onClick={() => onRetry(result)}
        >
          Try again
        </button>
      )}
    </div>
  );
}

function Running({ status }: { status: OptimizeStatus }) {
  const percent = Math.round(status.Percent ?? 0);
  const of =
    status.Total > 0
      ? ` · file ${formatNumber(Math.min(status.Done + 1, status.Total))} of ${formatNumber(status.Total)}`
      : '';
  const encoding = !!status.Current && !status.Paused;
  // An estimate from the pace so far, so "about"; under a minute it's already vague enough.
  const left =
    encoding && status.SecondsLeft != null
      ? `${status.SecondsLeft < 60 ? '' : 'about '}${formatTimeLeft(status.SecondsLeft)} for this file`
      : null;
  return (
    <>
      <p class="lmna-storage__note lmna-optimize__now">
        <span class="lmn-admin__spinner" aria-hidden="true" />
        <span class="lmna-optimize__what">
          {status.Paused
            ? `Waiting for playback to end${of}`
            : status.Current
              ? `Optimizing ${status.Current}${of}`
              : status.Message
                ? `${status.Message}…`
                : 'Getting ready…'}
        </span>
        {/* The line sits in a region read aloud as it changes, and this changes every minute: the bar's own value
            carries it for a screen reader instead. */}
        {left && (
          <span class="lmna-optimize__left" aria-hidden="true">
            {left}
          </span>
        )}
      </p>
      {encoding && (
        <div
          class="lmna-optimize__bar"
          role="progressbar"
          aria-label={`Optimizing ${status.Current}`}
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={percent}
          aria-valuetext={left ? `${percent}%, ${left}` : undefined}
        >
          <span style={{ width: `${percent}%` }} />
        </div>
      )}
    </>
  );
}

/** A preview with the libraries it was asked for: the answer itself doesn't say. */
type AskedPreview = OptimizePreviewStatus & { asked: string; picked: string };

function Preview({
  status,
  failed,
  current: isCurrent,
  chosen,
}: {
  status: AskedPreview | null;
  failed: boolean;
  /** Whether the answer is for the format, quality and libraries picked now: the last one may still be for others. */
  current: boolean;
  /** The libraries turned on now, as the preview is asked for them. */
  chosen: string;
}) {
  const preview = status?.Preview ?? null;
  const current = isCurrent ? preview : null;
  const computing = !failed && (!status || status.State === 'Computing' || (!!preview && !current));
  return (
    <section
      class="lmna-storage__section"
      aria-label="What you’d save"
      aria-busy={computing ? 'true' : undefined}
    >
      <h2>What you’d save</h2>
      <div aria-live="polite">
        {computing && (
          <p class="lmna-storage__note">
            <span class="lmn-admin__spinner" aria-hidden="true" />
            {current ? 'Updating… these numbers are from the last scan.' : 'Working it out…'}
          </p>
        )}
      </div>
      {failed && (
        <p role="alert" class="lmn-admin__updates-error">
          Couldn’t work out the savings. Reload the page to try again.
        </p>
      )}
      {status?.State === 'Failed' && !failed && (
        <p role="alert" class="lmn-admin__updates-error">
          {status.Error ?? 'Couldn’t read the libraries.'}
        </p>
      )}
      {current && <PreviewNumbers preview={current} chosen={chosen} />}
    </section>
  );
}

/** Which files a run picks, by their data rate: a choice of a few, or the admin's own numbers. */
function FilesToOptimize({
  limits,
  update,
}: {
  limits: OptimizeLimits;
  update: (patch: Partial<LumenConfig>) => void;
}) {
  // Custom stays open while its numbers happen to be another choice's: they are when it's first picked, and can be
  // for a moment while one is typed.
  const [custom, setCustom] = useState(pickOf(limits) === 'custom');
  const pick = custom ? 'custom' : pickOf(limits);
  return (
    <>
      <Field label="Files to optimize" hint={pickHint(pick, limits)}>
        <Dropdown
          label="Files to optimize"
          hideLabel
          value={pick}
          options={PICK_OPTIONS}
          onChange={(v) => {
            setCustom(v === 'custom');
            if (v !== 'custom') update({ OptimizeHdMbps: PICKS[v].hd, OptimizeUhdMbps: PICKS[v].uhd });
          }}
        />
      </Field>
      {pick === 'custom' && (
        <>
          <NumberField
            label="1080p: over this many Mbps"
            hint="720p and smaller go by half of it. 0 is any file that would shrink."
            min={0}
            max={MAX_MBPS}
            value={limits.hd}
            onChange={(v) => update({ OptimizeHdMbps: mbps(v) })}
          />
          <NumberField
            label="4K: over this many Mbps"
            hint="Most 4K is HDR or already HEVC, and is left alone whatever this says."
            min={0}
            max={MAX_MBPS}
            value={limits.uhd}
            onChange={(v) => update({ OptimizeUhdMbps: mbps(v) })}
          />
        </>
      )}
    </>
  );
}

function PreviewNumbers({ preview, chosen }: { preview: OptimizePreview; chosen: string }) {
  const { Candidates: all } = preview;
  // The total is of the libraries turned on, so only those are listed under it: each library's own row below says
  // what it would save, on or off.
  const on = new Set(chosen.split(',').filter((key) => key !== ''));
  const byLibrary =
    on.size > 0 ? preview.Libraries.filter((l) => on.has(libraryKey(l.Id))) : preview.Libraries;
  const saving = (size: number, estimated: number): number => Math.max(0, size - estimated);
  if (all.Files === 0) {
    return (
      <>
        <p class="lmna-empty">
          {preview.Skipped.some((s) => s.Reason === 'OtherLibrary' && s.Files > 0)
            ? 'Nothing to optimize in the libraries turned on.'
            : preview.Skipped.some((s) => s.Reason === 'WithinLimit' && s.Files > 0)
              ? 'Nothing to optimize over the data rate chosen under Files to optimize.'
              : 'Nothing to optimize: every video is already small for what it is.'}
        </p>
        <Skipped preview={preview} />
      </>
    );
  }
  return (
    <>
      <p class="lmna-storage__total">
        <strong>About {formatBytes(saving(all.Size, all.EstimatedSize))}</strong>{' '}
        <span class="lmna-storage__files">
          from {formatFiles(all.Files)}: {formatBytes(all.Size)} now, about {formatBytes(all.EstimatedSize)}{' '}
          optimized
        </span>
      </p>
      <p class="lmna-storage__when">
        An estimate from Jellyfin’s library; no file is read or changed to make it. The real saving is
        measured file by file, and a file that doesn’t come out smaller is left exactly as it is.
      </p>

      {byLibrary.length > 1 && (
        <ul class="lmna-optimize__list" aria-label="Savings by library">
          {byLibrary.map((l) => (
            <li key={l.Id}>
              <span>{l.Name}</span>
              <span>
                about {formatBytes(saving(l.Candidates.Size, l.Candidates.EstimatedSize))} ·{' '}
                {formatFiles(l.Candidates.Files)}
              </span>
            </li>
          ))}
        </ul>
      )}

      {preview.Biggest.length > 0 && (
        <details class="lmna-optimize__more">
          {/* .focusable: a TV’s D-pad only stops at controls and what jellyfin-web is told is focusable. */}
          <summary class="focusable">The biggest savings</summary>
          <ol class="lmna-top">
            {preview.Biggest.map((c) => (
              <li key={`${c.Id}-${c.Size}`} class="lmna-top__item">
                <a class="lmna-top__title" href={detailsHash(c.Id)}>
                  {c.Name}
                </a>
                <span class="lmna-top__size">
                  {formatBytes(c.Size)} → about {formatBytes(c.EstimatedSize)}
                </span>
                <span class="lmna-top__meta">
                  {[
                    fileCodecLabel(c.Codec, c.CodecName),
                    resolutionLabel(c.Resolution),
                    c.Bitrate ? formatBitrate(c.Bitrate) : null,
                  ]
                    .filter(Boolean)
                    .join(' · ')}
                </span>
              </li>
            ))}
          </ol>
        </details>
      )}
      <Skipped preview={preview} />
    </>
  );
}

function Skipped({ preview }: { preview: OptimizePreview }) {
  const files = preview.Skipped.reduce((n, s) => n + s.Files, 0);
  if (files === 0) return null;
  return (
    <details class="lmna-optimize__more">
      <summary class="focusable">{formatFiles(files)} left as they are</summary>
      <ul class="lmna-optimize__list">
        {preview.Skipped.map((s) => (
          <li key={s.Reason}>
            <span>{skipLabel(s.Reason, preview.Codec)}</span>
            <span>
              {formatFiles(s.Files)}
              {s.Size > 0 ? ` · ${formatBytes(s.Size)}` : ''}
            </span>
          </li>
        ))}
      </ul>
    </details>
  );
}
