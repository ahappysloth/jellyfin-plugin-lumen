import type { JellyfinApiClient } from '../../compat/jellyfin';
import { browserName, type Report, type StreamFacts } from './report';

/** One at a time: the server keeps what it hears last. */
let sending: Promise<unknown> = Promise.resolve();

const now = (s: StreamFacts): string => [s.method, s.sent].filter(Boolean).join(', ');

/**
 * Sends a report to the server (PlaybackProblemsController), which adds the time, the user and the title, and shows it
 * on the settings page's Playback tab and in Jellyfin's log. Again with the same `id` as more is known. Best effort:
 * playback is already in trouble, and nothing waits for this.
 */
export function sendReport(client: JellyfinApiClient, id: string, itemId: string, report: Report): void {
  const body = {
    Id: id,
    ItemId: itemId,
    Device: browserName(),
    Outcome: report.outcome,
    Now: report.now && now(report.now),
    Failures: report.problems.map(({ stream: s, ...p }) => ({
      Kind: p.kind,
      Code: p.code,
      Position: p.position,
      AtStart: p.atStart,
      Count: p.count,
      Method: s.method,
      Container: s.container,
      Video: s.video,
      Audio: s.audio,
      Subtitles: s.subtitles,
      Sent: s.sent,
      CanConvert: s.canConvert,
      Claimed: s.claimed,
    })),
  };
  const data = JSON.stringify(body);
  const user = client.getCurrentUserId();
  const post = async (): Promise<void> => {
    // Someone else may have signed in while it waited its turn.
    if (client.getCurrentUserId() !== user) return;
    await client.ajax({
      type: 'POST',
      url: client.getUrl('Lumen/PlaybackProblems'),
      data,
      contentType: 'application/json',
    });
  };
  sending = sending.then(post).catch(() => undefined);
}
