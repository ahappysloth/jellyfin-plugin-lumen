import { fireEvent, render, screen } from '@testing-library/preact';
import { expect, it } from 'vitest';
import { createFakeClient, routes } from '../../test/fakeClient';
import { PersonalTracks } from './TrackDefaults';

const respond = routes({
  'Localization/Cultures': [
    { DisplayName: 'English', ThreeLetterISOLanguageName: 'eng' },
    { DisplayName: 'English', ThreeLetterISOLanguageName: 'eng' },
    { DisplayName: 'Spanish', ThreeLetterISOLanguageName: 'spa' },
  ],
  'Lumen/Tracks': { Audio: 'default', RememberAudio: true },
});

it('saves changed audio only, preserving an advanced Jellyfin subtitle mode', async () => {
  const client = createFakeClient(respond);
  render(<PersonalTracks client={client} userId="user1" />);
  fireEvent.click(await screen.findByRole('button', { name: 'Audio File default' }));
  fireEvent.click(screen.getByRole('option', { name: 'English' }));
  fireEvent.click(screen.getByRole('switch', { name: 'Remember audio choices' }));
  fireEvent.click(screen.getByText('Save defaults'));
  await screen.findByText('Defaults saved for this profile.');
  expect(client.requests[2]).toMatchObject({
    type: 'POST',
    data: JSON.stringify({ Audio: 'eng', RememberAudio: false }),
  });
  expect(screen.getByText('Save defaults')).toBeDisabled();
});

it('toggles the switch with Enter, a remote’s OK', async () => {
  render(<PersonalTracks client={createFakeClient(respond)} userId="user1" />);
  const remember = await screen.findByRole('switch', { name: 'Remember audio choices' });
  expect(remember).toBeChecked();
  expect(fireEvent.keyDown(remember, { key: 'Enter' })).toBe(false);
  expect(remember).not.toBeChecked();
  // Held down, it isn't a second press.
  fireEvent.keyDown(remember, { key: 'Enter', repeat: true });
  expect(remember).not.toBeChecked();
});

it('allows Off, keeps a failed edit, and does not save to a different profile', async () => {
  const client = createFakeClient((r) => {
    if (r.type === 'POST') throw new Error('offline');
    return respond(r);
  });
  render(<PersonalTracks client={client} userId="user1" />);
  fireEvent.click(await screen.findByRole('button', { name: 'Subtitles Custom (Jellyfin)' }));
  fireEvent.click(screen.getByRole('option', { name: 'Off' }));
  fireEvent.click(screen.getByText('Save defaults'));
  await screen.findByText(/Couldn’t save/);
  expect(client.requests[2]?.data).toEqual(JSON.stringify({ Subtitles: 'off' }));
  client.userId = 'user2';
  fireEvent.click(screen.getByText('Save defaults'));
  expect(client.requests).toHaveLength(3);
});

it('can still turn off subtitles when the language list is unavailable', async () => {
  const client = createFakeClient((r) => {
    if (r.url.includes('Cultures')) throw new Error('offline');
    return respond(r);
  });
  render(<PersonalTracks client={client} userId="user1" />);
  await screen.findByText(/Language list unavailable/);
  fireEvent.click(screen.getByRole('button', { name: 'Subtitles Custom (Jellyfin)' }));
  fireEvent.click(screen.getByRole('option', { name: 'Off' }));
  fireEvent.click(screen.getByText('Save defaults'));
  await screen.findByText('Defaults saved for this profile.');
  expect(client.requests[2]?.data).toEqual(JSON.stringify({ Subtitles: 'off' }));
});
