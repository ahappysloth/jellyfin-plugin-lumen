import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { watchErrorWindow } from './errorWindow';
import { WEB_PLUGIN_KEY } from './webPlugin';

const slot = window as unknown as Record<string, unknown>;
const onError = vi.fn<(key: string) => void>();
const onQuestion = vi.fn();
let globalize: { translate(key: string, ...args: unknown[]): string };

beforeEach(() => {
  globalize = { translate: (...args) => `<${args.join()}>` };
  slot[WEB_PLUGIN_KEY] = { deps: { globalize } };
});
afterEach(() => {
  watchErrorWindow(null);
  Reflect.deleteProperty(slot, WEB_PLUGIN_KEY);
  vi.clearAllMocks();
});

describe("jellyfin-web's error window", () => {
  it('is told apart by its key, and every text comes out as it was', () => {
    watchErrorWindow({ onError, onQuestion });
    expect(globalize.translate('LabelMinutes', 5)).toBe('<LabelMinutes,5>');
    expect(onError).not.toHaveBeenCalled();
    expect(globalize.translate('PlaybackError.PLAYER_ERROR')).toBe('<PlaybackError.PLAYER_ERROR>');
    expect(globalize.translate('HeaderPlaybackError')).toBe('<HeaderPlaybackError>');
    expect(onError.mock.calls).toEqual([['PlaybackError.PLAYER_ERROR']]);
    expect(onQuestion).not.toHaveBeenCalled();
    globalize.translate('ConfirmStillWatching');
    expect(onQuestion).toHaveBeenCalledTimes(1);
  });

  it('is watched once, tells only the last who asked, and nobody once that ends', () => {
    const { translate } = globalize;
    const first = vi.fn();
    watchErrorWindow({ onError: first, onQuestion });
    const wrapped = globalize.translate;
    expect(wrapped).not.toBe(translate);
    watchErrorWindow({ onError, onQuestion });
    expect(globalize.translate).toBe(wrapped);
    globalize.translate('ErrorDefault');
    globalize.translate('HeaderPlaybackError');
    expect(first).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledTimes(1);
    watchErrorWindow(null);
    globalize.translate('HeaderPlaybackError');
    expect(onError).toHaveBeenCalledTimes(1);
  });

  it("never gets in jellyfin-web's way", () => {
    const boom = vi.fn(() => {
      throw new Error('boom');
    });
    watchErrorWindow({ onError: boom, onQuestion: boom });
    globalize.translate('ErrorDefault');
    expect(globalize.translate('HeaderPlaybackError')).toBe('<HeaderPlaybackError>');
    expect(globalize.translate('ConfirmStillWatching')).toBe('<ConfirmStillWatching>');
    expect(boom).toHaveBeenCalledTimes(2);
    for (const deps of [
      undefined,
      {},
      { globalize: {} },
      { globalize: Object.freeze({ translate: () => '' }) },
    ]) {
      slot[WEB_PLUGIN_KEY] = { deps };
      expect(() => watchErrorWindow({ onError, onQuestion })).not.toThrow();
    }
  });
});
