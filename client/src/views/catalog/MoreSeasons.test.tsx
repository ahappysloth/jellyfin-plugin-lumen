import { fireEvent, render, screen, waitFor } from '@testing-library/preact';
import { afterEach, describe, expect, it } from 'vitest';
import { createFakeClient, routes } from '../../../test/fakeClient';
import { makeContext, testConfig } from '../../../test/viewContext';
import type { BaseItem, CatalogTitle } from '../../api/types';
import { clearRequestStatus } from './catalog';
import { LazyMoreSeasons } from './lazyTitle';

const series = {
  Id: 'sr',
  Name: 'Lumen Saga',
  Type: 'Series',
  ProviderIds: { Tmdb: '1399' },
} as BaseItem;
const title = (left: boolean): CatalogTitle => ({
  Key: 'tv-1399',
  MediaType: 'tv',
  TmdbId: 1399,
  Title: 'Lumen Saga',
  GenreNames: [],
  State: 'PartlyAvailable',
  JellyfinItemId: 'sr',
  Cast: [],
  Seasons: [
    { Number: 1, Name: 'Season 1', EpisodeCount: 10, State: 'Available' },
    { Number: 2, Name: 'Season 2', EpisodeCount: 10, State: left ? 'None' : 'Requested' },
  ],
  Recommendations: [],
  CanRequest: left,
});
const TITLE = 'Lumen/Requests/Title/tv/1399';

function setup({ item = series, tv = true, on = true, left = true, known = true } = {}) {
  let open = left;
  const client = createFakeClient(
    routes({
      'Lumen/Requests/Status': { Enabled: true, CanRequestMovies: true, CanRequestTv: tv },
      [TITLE]: () => ({ ...title(open), ...(!known && { JellyfinItemId: undefined }) }),
      'Lumen/Requests': () => {
        open = false;
        return { State: 'PartlyAvailable', NeedsApproval: false };
      },
    }),
  );
  const ctx = makeContext(client, { config: { ...testConfig, Requests: on } });
  render(
    <div>
      <button type="button">Season</button>
      <LazyMoreSeasons series={item} ctx={ctx} />
    </div>,
  );
  const asked = (path: string): number => client.requests.filter((r) => r.url.includes(path)).length;
  return { client, asked };
}
const button = (): HTMLElement | null => screen.queryByRole('button', { name: 'Request more seasons' });

describe('MoreSeasons', () => {
  afterEach(() => clearRequestStatus());

  it('asks for a season the library lacks, and goes once none is left', async () => {
    const { client } = setup();
    const more = await screen.findByRole('button', { name: 'Request more seasons' });
    more.focus();
    fireEvent.click(more);

    fireEvent.click(await screen.findByRole('button', { name: 'Request' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Done' }));

    await waitFor(() => expect(button()).toBeNull());
    const post = client.requests.find((r) => r.type === 'POST')!;
    expect(JSON.parse(post.data as string)).toMatchObject({ TmdbId: 1399, Seasons: [2] });
    // A remote isn't left on nothing.
    expect(screen.getByRole('button', { name: 'Season' })).toHaveFocus();
  });

  it('is not offered with nothing left to ask for', async () => {
    const { asked } = setup({ left: false });
    await waitFor(() => expect(asked(TITLE)).toBe(1));
    await Promise.resolve();
    expect(button()).toBeNull();
  });

  it('is not offered where Seerr has not seen the show in the library: it would offer the seasons already there', async () => {
    const { asked } = setup({ known: false });
    await waitFor(() => expect(asked(TITLE)).toBe(1));
    await Promise.resolve();
    expect(button()).toBeNull();
  });

  it('asks nothing for someone who may not request shows', async () => {
    const { asked } = setup({ tv: false });
    await waitFor(() => expect(asked('Requests/Status')).toBe(1));
    await Promise.resolve();
    expect(asked(TITLE)).toBe(0);
    expect(button()).toBeNull();
  });

  it.each([
    ['requests are off', { on: false }],
    ['the show has no TMDB id', { item: { ...series, ProviderIds: { Tvdb: '1' } } }],
  ])('asks nothing at all when %s', (_, setting) => {
    expect(setup(setting).client.requests).toHaveLength(0);
    expect(button()).toBeNull();
  });
});
