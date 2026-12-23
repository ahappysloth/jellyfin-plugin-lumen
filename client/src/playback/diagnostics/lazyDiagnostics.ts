import { registerSessionCache } from '../../util/sessionCaches';
import type { ViewContext } from '../../views/context';

type Module = typeof import('./PlaybackDiagnostics');

/** The playback diagnostics once their file is in: Playback info shows their rows. */
export let diagnostics: Module | undefined;

/** Counts sessions: a file that arrives after its session ended mustn't start a watch for it. */
let session = 0;
registerSessionCache(() => void session++);

/** Watches playback from the Play click on. A file of its own: nothing waits for it, and playback works without it. */
export function watchPlayback(ctx: ViewContext): void {
  const mine = session;
  import('./PlaybackDiagnostics').then(
    (module) => {
      diagnostics = module;
      if (session === mine) module.watch(ctx);
    },
    () => undefined,
  );
}
