import { describe, expect, it, vi } from 'vitest';
import type { JellyfinApiClient } from '../compat/jellyfin';
import { type AdminApi, createAdminApi, type LumenConfig } from './adminApi';

function client(ajax: (request: { type: string; url: string; data?: string }) => Promise<unknown>) {
  return {
    ajax: vi.fn(ajax),
    getUrl: (path: string) => `/${path}`,
    getCurrentUserId: () => 'u1',
  } as unknown as JellyfinApiClient;
}

const settings = { SchemaVersion: 1, ConfigVersion: 4, SettingsRevision: 7 } as LumenConfig;

describe('saveConfig', () => {
  it('posts the settings with the revision they were loaded at', async () => {
    const jellyfin = client(async () => undefined);

    await expect(createAdminApi(jellyfin).saveConfig(settings)).resolves.toEqual({ ok: true });

    const sent = vi.mocked(jellyfin.ajax).mock.calls[0]![0] as { type: string; url: string; data: string };
    expect([sent.type, sent.url]).toEqual(['POST', '/Lumen/Admin/Config']);
    expect(JSON.parse(sent.data)).toMatchObject({ SettingsRevision: 7 });
  });

  it.each([
    [400, { Errors: ['Accent color must look like #RRGGBB.'] }, 'Accent color must look like #RRGGBB.'],
    [409, { Errors: ['Changed somewhere else.'] }, 'Changed somewhere else.'],
    [400, {}, 'The configuration is invalid.'],
    [409, {}, 'The settings were changed somewhere else after this page loaded. Reload the page.'],
  ])('answers a %i with the reason, as a save that did not happen', async (status, body, reason) => {
    const jellyfin = client(async () => {
      throw new Response(JSON.stringify(body), { status });
    });

    await expect(createAdminApi(jellyfin).saveConfig(settings)).resolves.toEqual({
      ok: false,
      errors: [reason],
    });
  });

  it('lets any other failure through', async () => {
    const jellyfin = client(async () => {
      throw new Response(null, { status: 500 });
    });

    await expect(createAdminApi(jellyfin).saveConfig(settings)).rejects.toBeInstanceOf(Response);
  });
});

describe('getLibraries', () => {
  it('says what each library holds, which leaves out those without video', async () => {
    const jellyfin = client(async () => [
      { Name: 'Movies', ItemId: 'a', CollectionType: 'movies', Locations: ['/m'] },
      { Name: 'Mixed', ItemId: 'b' },
    ]);
    await expect(createAdminApi(jellyfin).getLibraries()).resolves.toEqual([
      { id: 'a', name: 'Movies', type: 'movies' },
      { id: 'b', name: 'Mixed', type: undefined },
    ]);
  });
});

describe('getOptimizePreview', () => {
  const asked = async (...args: Parameters<AdminApi['getOptimizePreview']>): Promise<unknown> => {
    const jellyfin = client(async () => ({ State: 'Ready' }));
    const getUrl = vi.spyOn(jellyfin, 'getUrl');
    await createAdminApi(jellyfin).getOptimizePreview(...args);
    return getUrl.mock.calls[0]![1];
  };

  it('asks for the libraries turned on, and says so in a word when none is', async () => {
    expect(await asked('hevc', ['a', 'b'])).toEqual({ codec: 'hevc', libraries: 'a,b' });
    // An empty value would reach the server as an absent one, which it answers for the saved libraries.
    expect(await asked('hevc', [])).toEqual({ codec: 'hevc', libraries: 'none' });
    expect(await asked('h264')).toEqual({ codec: 'h264' });
    expect(await asked('hevc', ['a'], 'highest')).toEqual({
      codec: 'hevc',
      libraries: 'a',
      quality: 'highest',
    });
    // 0 is a choice (any rate), not an absent one.
    expect(await asked('hevc', ['a'], 'standard', { hd: 0, uhd: 25 })).toEqual({
      codec: 'hevc',
      libraries: 'a',
      quality: 'standard',
      hdMbps: 0,
      uhdMbps: 25,
    });
    expect(await asked()).toBeUndefined();
  });
});

describe('getOriginalsDue', () => {
  it('asks for the number of days given', async () => {
    const jellyfin = client(async () => ({ Count: 2, Size: 9 }));
    const getUrl = vi.spyOn(jellyfin, 'getUrl');

    await expect(createAdminApi(jellyfin).getOriginalsDue(7)).resolves.toEqual({ Count: 2, Size: 9 });
    expect(getUrl).toHaveBeenCalledWith('Lumen/Admin/Optimize/Originals/Due', { days: 7 });
  });
});
