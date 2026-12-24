import { expect, test } from '@playwright/test';
import { api, KID, loadState } from '../support/api';
import { login } from '../support/login';
import { openSettingsMenu } from '../support/nav';

test('TV layout: OK on the remote toggles Remember audio choices', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, KID);
  await page.goto('/web/#/mypreferencesmenu');
  const remember = page.getByRole('switch', { name: 'Remember audio choices' });
  await expect(remember).toBeChecked();
  await remember.focus();
  await page.keyboard.press('Enter');
  await expect(remember).not.toBeChecked();
  await expect(remember).toBeFocused();
});

test('a profile can pick audio and turn subtitles off across reloads', async ({ page }) => {
  const { kid, admin } = loadState();
  const { Configuration } = await api<{ Configuration: unknown }>('Users/Me', { token: kid.token });
  const read = (token: string) => api('Lumen/Tracks', { token });
  const before = await read(admin.token);
  try {
    await api('Lumen/Tracks', { method: 'POST', token: kid.token, body: { Audio: 'default', Subtitles: 'eng' } });
    await login(page, KID);
    await openSettingsMenu(page);
    const tracks = page.getByRole('region', { name: 'Audio and subtitles' });
    await tracks.getByRole('button', { name: 'Audio File default' }).click();
    await tracks.getByRole('option', { name: 'English', exact: true }).click();
    await tracks.getByRole('button', { name: 'Subtitles English' }).click();
    await tracks.getByRole('option', { name: 'Off', exact: true }).click();
    await tracks.getByRole('button', { name: 'Save defaults' }).click();
    await expect(tracks.getByRole('status')).toContainText('Defaults saved');
    expect(await read(kid.token)).toMatchObject({ Audio: 'eng', Subtitles: 'off' });
    expect(await read(admin.token)).toEqual(before);
    await page.reload();
    await expect(tracks.getByRole('button', { name: 'Audio English' })).toBeVisible();
    await expect(tracks.getByRole('button', { name: 'Subtitles Off' })).toBeVisible();
  } finally {
    await api('Users/Configuration', { method: 'POST', token: kid.token, body: Configuration });
  }
});
