import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { watchRetries } from './streamRetries';
import { WEB_PLUGIN_KEY } from './webPlugin';

type Request = { url?: string; data?: unknown };
type Handler = (value: never) => unknown;

let ask: Handler[];
let answer: Handler[];
const slot = window as unknown as Record<string, unknown>;

/** Sends a request through the interceptors, as axios does. */
const send = (config: Request): unknown => {
  for (const fn of ask) expect(fn(config as never)).toBe(config);
  return answer.reduce((response, fn) => fn(response as never), { config } as unknown);
};
const retry = (): Request => ({
  url: 'http://nas/Items/abc/PlaybackInfo?userId=u',
  data: JSON.stringify({ EnableDirectPlay: false }),
});

beforeEach(() => {
  ask = [];
  answer = [];
  const axiosInstance = {
    interceptors: {
      request: { use: (fn: Handler) => ask.push(fn) },
      response: { use: (fn: Handler) => answer.push(fn) },
    },
  };
  slot[WEB_PLUGIN_KEY] = { deps: { ServerConnections: { getApi: () => ({ axiosInstance }) } } };
});
afterEach(() => void Reflect.deleteProperty(slot, WEB_PLUGIN_KEY));

describe("jellyfin-web's requests for another stream", () => {
  it('passes on an answer that is still wanted, and holds back one that is not', async () => {
    let wanted = true;
    watchRetries(
      's',
      () => () => wanted,
      () => undefined,
    );
    const config = retry();
    expect(send(config)).toEqual({ config });
    wanted = false;
    const held = send(retry()) as Promise<unknown>;
    expect(await Promise.race([held, Promise.resolve('waiting')])).toBe('waiting');
  });

  it('leaves everything else alone', () => {
    const onRetry = vi.fn(() => () => false);
    watchRetries('s', onRetry, () => undefined);
    for (const config of [
      { url: '/Items/abc/PlaybackInfo', data: '{"IsPlayback":true}' },
      { url: '/Items/abc/PlaybackInfo', data: '{"EnableDirectPlay":true}' },
      { url: '/Items/abc/PlaybackInfo' },
      { url: '/Items/abc/PlaybackInfo', data: 'not json' },
      { url: '/Items/abc', data: '{"EnableDirectPlay":false}' },
      {},
    ])
      expect(send(config)).toEqual({ config });
    expect(onRetry).not.toHaveBeenCalled();
  });

  it('says which title a stream is asked for, but not for a converted one', () => {
    const onAsk = vi.fn();
    watchRetries('s', () => () => true, onAsk);
    send({ url: 'http://nas/Items/abc/PlaybackInfo?userId=u', data: '{"IsPlayback":true}' });
    send(retry());
    send({ url: 'http://nas/Items/abc' });
    expect(onAsk.mock.calls).toEqual([['abc']]);
  });

  it('watches once, and does nothing without the parts it needs', () => {
    watchRetries(
      's',
      () => () => true,
      () => undefined,
    );
    watchRetries(
      's',
      () => () => true,
      () => undefined,
    );
    expect(ask).toHaveLength(1);
    for (const deps of [
      undefined,
      {},
      { ServerConnections: {} },
      { ServerConnections: { getApi: () => undefined } },
    ]) {
      slot[WEB_PLUGIN_KEY] = { deps };
      expect(() =>
        watchRetries(
          's',
          () => () => true,
          () => undefined,
        ),
      ).not.toThrow();
    }
  });
});
