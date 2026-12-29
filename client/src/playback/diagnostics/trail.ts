/**
 * The last few things that happened around playback, for a report: what the person pressed, and what jellyfin-web's
 * player did. Only names from this list and when they happened: never a title, an address or an id.
 */
export type Step =
  /** Pressed: Play, the next-episode card's Play now, the controls' Next, the player's Back. */
  | 'play'
  | 'nextCard'
  | 'next'
  | 'back'
  /** The card's countdown ran out. */
  | 'nextAuto'
  /** jellyfin-web asked "Are you still watching?". */
  | 'prompt'
  /** jellyfin-web asked the server for a stream, or for a converted one after a failure. */
  | 'asked'
  | 'retried'
  /** Its player started, stopped, or gave up before it had started. */
  | 'started'
  | 'stopped'
  | 'canceled'
  /** The player's page came, or went (with no `back` before it: the browser's or the phone's own Back, or a link). */
  | 'opened'
  | 'left'
  /** Another page came while a title was still starting. */
  | 'moved'
  /** Playback failed, and jellyfin-web's error window came up. */
  | 'problem'
  | 'error';

export interface Stamp {
  step: Step;
  at: number;
}

/** Enough for one episode's end and the next one's start. */
const KEPT = 12;

let steps: Stamp[] = [];

/** What a report keeps of its first steps once later ones come after them: all it was first sent with, the failure too. */
const FIRST = KEPT;

export function note(step: Step): void {
  // Each seek in a converted stream asks again: one is enough, or they'd push everything else out.
  const before = step === 'asked' && steps[steps.length - 1]?.step === step ? steps.slice(0, -1) : steps;
  steps = [...before, { step, at: Date.now() }].slice(-KEPT);
}

/** The steps for a report that had `sent` before: what led to its failure stays, whatever has happened since. */
export function trail(sent: Stamp[] = []): Stamp[] {
  const all = [...sent, ...steps.filter((s) => !sent.includes(s))];
  return all.length > FIRST + KEPT ? [...all.slice(0, FIRST), ...all.slice(-KEPT)] : all;
}

export function clearTrail(): void {
  steps = [];
}
