import type { JellyfinApiClient } from '../../compat/jellyfin';
import { compareStrings as t } from './compareStrings';

/** A title's two versions (OptimizeCompareDto). */
export interface Comparison {
  Id: string;
  Name: string;
  /** How long the film runs, and one clip of it. */
  Seconds: number;
  ClipSeconds: number;
  OriginalSize: number;
  OptimizedSize: number;
  /** As FFmpeg names them ("h264"). */
  OriginalCodec: string;
  OptimizedCodec: string;
  Width: number;
  Height: number;
  /** The picture is too large to be shown whole at full size: its middle can be asked for instead. */
  Detail: boolean;
}

/** Why there's nothing to show, in words for the page. */
export class CompareError extends Error {}

export interface CompareApi {
  look(id: string, signal: AbortSignal): Promise<Comparison>;
  /**
   * One video of a piece of both versions, the original above the optimized one. The server makes it while it's asked
   * for; `onPercent` hears how far that has got, and null once it's on its way here.
   */
  clip(
    id: string,
    at: number,
    detail: boolean,
    signal: AbortSignal,
    onPercent: (percent: number | null) => void,
  ): Promise<Blob>;
}

/** With fetch, not jellyfin-web's `ajax`: that can't be aborted, which is how the server knows to stop, nor fetch a file. */
export function createCompareApi(client: JellyfinApiClient): CompareApi {
  const get = async (
    id: string,
    path: string,
    params: Record<string, unknown>,
    signal: AbortSignal,
  ): Promise<Response> => {
    const url = client.getUrl(`Lumen/Admin/Optimize/Results/${encodeURIComponent(id)}/${path}`, params);
    const response = await fetch(url, {
      signal,
      headers: { Authorization: `MediaBrowser Token="${client.accessToken() ?? ''}"` },
    });
    if (response.ok) return response;
    if (response.status === 404) throw new CompareError(t.notFound);
    if (response.status === 409) {
      const { Errors } = (await response.json()) as { Errors?: string[] };
      if (Errors?.length) throw new CompareError(Errors.join(' '));
    }
    throw new Error(`HTTP ${response.status}`);
  };

  return {
    look: async (id, signal) => (await get(id, 'Compare', {}, signal)).json() as Promise<Comparison>,
    clip: async (id, at, detail, signal, onPercent) => {
      for (;;) {
        // The server holds each request for a moment, so asking again at once isn't a busy loop.
        const response = await get(id, 'Compare/Clip', { at, detail }, signal);
        if (response.status !== 202) {
          onPercent(null);
          return response.blob();
        }
        onPercent(((await response.json()) as { Percent: number }).Percent);
      }
    },
  };
}
