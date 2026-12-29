/**
 * jellyfin-web's requests for a converted stream after one failed (playbackmanager.js onPlaybackError → changeStream).
 * It plays whatever the server answers, even when playback has been stopped or another title started since. It asks
 * through the Jellyfin SDK, whose Api holds the axios instance every request goes through, so an interceptor there sees
 * the question and can hold back the answer. Verified against jellyfin-web 12.4.
 */
import { webPluginDeps } from './webPlugin';

interface Request {
  url?: string;
  data?: unknown;
}

interface Axios {
  interceptors: {
    request: { use(fn: (config: Request) => Request): unknown };
    response: { use(fn: (response: { config: Request }) => unknown): unknown };
  };
}

const watched = new WeakSet<Axios>();

/** A request for a stream, with the title it's for. */
const PLAYBACK_INFO = /(?:\/Items\/([^/]+))?\/PlaybackInfo(\?|$)/i;

/** Only a retry rules out playing the file as it is; an ordinary start or a change of quality doesn't. */
function isRetry({ data }: Request): boolean {
  const body = (typeof data === 'string' ? JSON.parse(data) : data) as { EnableDirectPlay?: boolean } | null;
  return body?.EnableDirectPlay === false;
}

/**
 * Calls `onAsk` with the title as jellyfin-web asks for any stream, and `onRetry` as it asks for a converted one. What it returns is asked when the answer comes: false drops the
 * answer, and jellyfin-web, left waiting for it, does nothing. Without the parts this needs, nothing is watched.
 */
export function watchRetries(
  serverId: string | undefined,
  onRetry: () => () => boolean,
  onAsk: (item: string | undefined) => void,
): void {
  try {
    const connections = webPluginDeps(window)?.ServerConnections as
      { getApi?(id: string | undefined): { axiosInstance?: Axios } | undefined } | undefined;
    const axios = connections?.getApi?.(serverId)?.axiosInstance;
    if (!axios || watched.has(axios)) return;
    const wanted = new WeakMap<Request, () => boolean>();
    axios.interceptors.request.use((config) => {
      try {
        const asks = PLAYBACK_INFO.exec(config.url ?? '');
        if (!asks) return config;
        if (isRetry(config)) wanted.set(config, onRetry());
        else onAsk(asks[1]);
      } catch {
        // Not a request this can read: it goes on as it is.
      }
      return config;
    });
    axios.interceptors.response.use((response) =>
      wanted.get(response.config)?.() === false ? new Promise(() => undefined) : response,
    );
    watched.add(axios);
  } catch {
    // jellyfin-web has changed: its retries go unwatched.
  }
}
