import { expect, test } from '@playwright/test';
import { ADMIN, api, loadState } from '../support/api';
import { login } from '../support/login';
import { forgetPlayback } from '../support/playback';

/** Titles a test started: put back to never played afterwards (marking played, then unplayed, clears the date too). */
let played: string[] = [];
test.afterEach(async ({ page }) => {
  await forgetPlayback(page, played);
  played = [];
});

test('TV layout: focus starts on the hero and arrow keys move through rows', async ({ page }) => {
  // The row below the hero is otherwise whatever earlier specs left (or a library's Recently Added, which may hold a
  // single show): Continue Watching with two movies gives Right somewhere to go.
  const { admin, items } = loadState();
  played = [items['Lumen Alpha']!, items['Lumen Beta']!];
  for (const [i, id] of played.entries())
    await api(`/UserItems/${id}/UserData`, {
      method: 'POST',
      token: admin.token,
      query: { userId: admin.userId },
      body: { PlaybackPositionTicks: 50_000_000, LastPlayedDate: new Date(Date.now() - i * 60_000).toISOString() },
    });
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);

  await expect(page.locator('#lmn-root .lmn-hero__slide.is-current .lmn-button--primary')).toBeFocused();
  await expect(page.locator('#lmn-root .lmn-hero__slide.is-current .lmn-button--primary')).toBeInViewport();

  await page.keyboard.press('ArrowDown');
  await expect(page.getByRole('region', { name: 'Continue Watching' }).locator('.lmn-card:focus')).toHaveCount(1);
  const first = await page.locator('#lmn-root .lmn-card:focus').getAttribute('data-item-id');

  await page.keyboard.press('ArrowLeft');
  await expect(page.locator('.lmn-nav__pill .lmn-nav__item').first()).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('#lmn-root .lmn-card:focus')).toHaveAttribute('data-item-id', first!);
  await page.keyboard.press('ArrowRight');
  const card = page.locator('#lmn-root .lmn-card:focus');
  await expect(card).not.toHaveAttribute('data-item-id', first!);
  // The remote's Menu key and long-press open a card's menu on TV: no More button as a second stop per card.
  await expect(page.locator('#lmn-root .lmn-card__more').first()).toBeHidden();

  const id = await card.getAttribute('data-item-id');
  await page.keyboard.press('ArrowDown');
  await expect(card).not.toHaveAttribute('data-item-id', id!);
  await page.keyboard.press('ArrowUp');
  await expect(card).toHaveAttribute('data-item-id', id!);

  await page.keyboard.press('Escape');
  const homeTab = page.locator('.lmn-nav__pill .lmn-nav__item').first();
  await expect(homeTab).toBeFocused();
  await expect(homeTab).toHaveCSS('outline-style', 'none');
  await page.keyboard.press('Escape');
  await expect(homeTab).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(card).toHaveAttribute('data-item-id', id!);

  // Reverse direction before the scroll finishes. Jellyfin must not recenter Play or the old row afterwards.
  await page.keyboard.press('ArrowUp');
  await expect(page.locator('.lmn-hero .lmn-autofocus')).toBeFocused();
  await page.waitForTimeout(600);
  expect(await page.evaluate(() => window.scrollY)).toBe(0);
  await page.keyboard.press('ArrowDown');
  await expect(card).toHaveAttribute('data-item-id', id!);

  // OK resumes the selected movie directly from Continue Watching.
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(new RegExp(`#/details/video[?]id=${id}`, 'i'));
  await expect.poll(
    () => page.locator('video').first().evaluate((video: HTMLVideoElement) => video.currentTime),
    { timeout: 3000 },
  ).toBeGreaterThanOrEqual(5);
  await page.keyboard.press('Escape');
  await expect(page).toHaveURL(/#\/home/);
  await expect(page.getByRole('region', { name: 'Continue Watching' }).locator('.lmn-card:focus')).toHaveAttribute('data-item-id', id!);
});

test('TV layout: D-pad Right moves from an episode row to its details link and back', async ({ page }) => {
  const { items } = loadState();
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  await page.goto(`/web/#/details?id=${items['Lumen Show']}`);

  const series = page.locator('#lmn-root .lmn-details--series');
  await expect(series.locator('.lmn-details__header .lmn-button--primary')).toBeVisible();
  await expect(series.getByRole('button', { name: 'Back', exact: true })).toBeFocused();
  const row = series.locator('.lmn-episode').first();
  await expect(row).toBeVisible();
  // Start from the first episode row once focus put there stays there for a moment (nothing else takes it back
  // mid-test; nothing on the page says the page is done with focus).
  await expect(async () => {
    await row.focus();
    await page.waitForTimeout(300);
    await expect(row).toBeFocused({ timeout: 100 });
  }).toPass({ timeout: 10_000 });

  // jellyfin-web's focus manager moves right only to an element whose right edge is past the row's.
  await page.keyboard.press('ArrowRight');
  await expect(series.locator('.lmn-episodes__details').first()).toBeFocused();
  await page.keyboard.press('ArrowLeft');
  await expect(row).toBeFocused();
});

test('TV layout: a compact WebView keeps the top menu and the first row in view', async ({ page }) => {
  await page.setViewportSize({ width: 854, height: 480 });
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  const play = page.locator('.lmn-hero__slide.is-current .lmn-autofocus');
  await expect(play).toBeFocused();
  await expect(page.locator('.lmn-tabbar')).toBeHidden();
  await expect(page.locator('.lmn-nav__brand')).not.toHaveAttribute('href');
  await expect.poll(() => page.locator('.lmn-hero').evaluate((hero) => hero.clientHeight / innerHeight)).toBeGreaterThanOrEqual(0.91);
  await expect(page.locator('.lmn-row__title').first()).toBeInViewport();
  await page.keyboard.press('ArrowUp');
  await expect(page.locator('.lmn-nav__pill .lmn-nav__item').first()).toBeFocused();
  const account = page.locator('.lmn-account button[aria-haspopup="menu"]');
  const items = await page.locator('.lmn-nav__pill .lmn-nav__item').count();
  for (let i = 1; i < items; i++) await page.keyboard.press('ArrowRight');
  await expect(account).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.locator('.lmn-account [role="menu"]')).toBeInViewport();
  await page.keyboard.press('Escape');
  await page.keyboard.press('ArrowDown');
  await expect(play).toBeFocused();
});

test('TV layout: arrows only highlight menu items and OK opens the selected library', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  const tabs = page.locator('.lmn-nav__pill .lmn-nav__item');
  await expect(page.locator('.lmn-hero__slide.is-current .lmn-autofocus')).toBeFocused();
  await expect(tabs.nth(1)).toHaveAttribute('href', /topParentId/);
  await page.keyboard.press('Escape');
  await expect(tabs.first()).toBeFocused();
  await page.keyboard.press('ArrowRight');
  await expect(tabs.nth(1)).toBeFocused();
  // Longer than the old delayed library switch.
  await page.waitForTimeout(500);
  await expect(tabs.first()).toHaveAttribute('aria-current', 'page');
  await expect(tabs.nth(1)).toHaveCSS('background-color', 'rgb(255, 255, 255)');
  await page.keyboard.press('Enter');
  const chips = page.locator('.lmn-library-tabs .lmn-chip');
  await expect(chips.first()).toBeFocused();
  await expect(chips.first()).toHaveCSS('outline-style', 'none');
  await page.keyboard.press('ArrowRight');
  await expect(chips.nth(1)).toBeFocused();
  await expect(chips.nth(1)).toHaveCSS('outline-style', 'none');
  await expect(chips.nth(1)).toHaveCSS('background-color', 'rgb(255, 255, 255)');
  await expect(chips.first()).toHaveAttribute('aria-current', 'page');
});

test('TV layout: Down from Search reaches the input before Explore and typing keeps focus', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  await expect(page.locator('.lmn-hero .lmn-autofocus')).toBeFocused();
  const search = page.locator('.lmn-nav__pill a[aria-label="Search"]');
  await search.focus();
  await page.keyboard.press('Enter');
  const field = page.locator('.lmn-search__input');
  await expect(field).toBeVisible();
  await expect(search).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(field).toBeFocused();
  await expect(field).toHaveCSS('outline-style', 'none');
  await expect(page.locator('.lmn-search .lmn-card').first()).toBeVisible();
  await expect(field).toBeFocused();
  await page.keyboard.press('ArrowUp');
  await expect(search).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await field.pressSequentially('Alpha');
  const result = page.getByRole('link', { name: 'Lumen Alpha' });
  await expect(page).toHaveURL(/query=Alpha/);
  await expect(result).toBeVisible();
  await expect(field).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(result).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.locator('.lmn-details__topbar .lmn-autofocus')).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(result).toBeFocused();
});

test('TV layout: Home Back stays in the app when the navigation chunk fails', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  let blocked = false;
  await page.route(/lumen-chunk-tvNavigation-.*[.]js/, async (route) => {
    blocked = true;
    await route.abort();
  });
  await login(page, ADMIN);
  await expect(page.locator('.lmn-hero__slide.is-current .lmn-autofocus')).toBeFocused();
  await expect.poll(() => blocked).toBe(true);
  await page.keyboard.press('Escape');
  await page.keyboard.press('Escape');
  await expect(page.locator('.lmn-nav__pill .lmn-nav__item').first()).toBeFocused();
  await expect(page).toHaveURL(/#\/home/);
});

test('TV layout: Home and More info open at the top without centering Play', async ({ page }) => {
  await page.setViewportSize({ width: 854, height: 480 });
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  const hero = page.locator('.lmn-hero__slide.is-current');
  await expect(hero.locator('.lmn-autofocus')).toBeFocused();
  // Jellyfin's TV focus manager runs after focus and animates for 270ms.
  await page.waitForTimeout(350);
  await expect(page.locator('.lmn-hero')).toBeInViewport({ ratio: 0.99 });
  await page.keyboard.press('ArrowRight');
  await expect(hero.getByRole('button', { name: 'More info' })).toBeFocused();
  expect(await page.evaluate(() => window.scrollY)).toBe(0);
  await page.keyboard.press('Enter');
  const header = page.locator('.lmn-details__header');
  await expect(header.getByRole('button', { name: 'Back', exact: true })).toBeFocused();
  await expect(header.locator('.lmn-button--primary')).toBeVisible();
  await page.waitForTimeout(350);
  expect(await page.evaluate(() => window.scrollY)).toBe(0);
  await page.keyboard.press('ArrowDown');
  await expect(header.locator('.lmn-button--primary')).toBeFocused();
});

test('TV layout: Back still returns Home after opening a title from a library selected with OK', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('layout', 'tv'));
  await login(page, ADMIN);
  await expect(page.locator('.lmn-hero .lmn-autofocus')).toBeFocused();
  await page.keyboard.press('Escape');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Enter');
  const card = page.locator('.lmn-browse-grid .lmn-card').first();
  await expect(card).toBeVisible();
  await card.focus();
  await page.keyboard.press('Enter');
  await expect(page.locator('.lmn-details__topbar .lmn-autofocus')).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(card).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.locator('.lmn-hero .lmn-autofocus')).toBeFocused();
});
