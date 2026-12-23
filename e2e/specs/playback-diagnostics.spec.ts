import { expect, test, type Page } from '@playwright/test';
import { ADMIN, api, loadState } from '../support/api';
import { login } from '../support/login';
import { accountButton, accountMenu } from '../support/nav';
import { forgetPlayback } from '../support/playback';

// Each browser gets past different damage and words its errors its own way: Chromium's are the ones played out here.
test.skip(({ browserName }) => browserName !== 'chromium', "Chromium's decoder errors");
test.afterEach(async ({ page }) => {
  await page.unrouteAll({ behavior: 'ignoreErrors' });
  await forgetPlayback(page, [loadState().items['Lumen Beta']!]);
});

/** Overwrites the video frames of a WebM (track 1) from frame `first` on. Its header, index and sound stay whole. */
function damageVideo(file: Buffer, first: number): Buffer {
  const CONTAINERS = [0x18538067, 0x1f43b675, 0xa0]; // Segment, Cluster, BlockGroup
  const size = (at: number): { value: number; length: number } => {
    const length = Math.clz32(file[at]!) - 23;
    let value = file[at]! & (0xff >> length);
    for (let i = 1; i < length; i++) value = value * 256 + file[at + i]!;
    return { value, length };
  };
  let frame = 0;
  const walk = (at: number, end: number): void => {
    while (at < end) {
      const idLength = Math.clz32(file[at]!) - 23;
      const id = file.readUIntBE(at, idLength);
      const { value, length } = size(at + idLength);
      const body = at + idLength + length;
      const next = Math.min(end, body + value);
      if (CONTAINERS.includes(id)) walk(body, next);
      // SimpleBlock and Block: the track, two bytes of time, one of flags, then the frame.
      else if ((id === 0xa3 || id === 0xa1) && file[body] === 0x81 && frame++ >= first)
        file.fill(0xff, body + 4, next);
      at = next;
    }
  };
  walk(0, file.length);
  expect(frame).toBeGreaterThan(first);
  return file;
}

/** A device whose decoder fails at frame `first`: only what this page plays is damaged, not what the server converts. */
async function breakDecoder(page: Page, first: number): Promise<void> {
  let file: Promise<Buffer> | undefined;
  await page.route(/\/Videos\/[^/]+\/stream/i, async (route) => {
    const { range: _range, ...headers } = route.request().headers();
    file ??= route.fetch({ headers }).then(async (r) => damageVideo(await r.body(), first));
    const body = await file;
    const range = /bytes=(\d+)-(\d*)/.exec(_range ?? '');
    const start = range ? Number(range[1]) : 0;
    const end = range?.[2] ? Number(range[2]) : body.length - 1;
    await route.fulfill({
      status: range ? 206 : 200,
      headers: {
        'content-type': 'video/webm',
        'accept-ranges': 'bytes',
        ...(range && {
          'content-range': `bytes ${start}-${end}/${body.length}`,
        }),
      },
      body: body.subarray(start, end + 1),
    });
  });
}

async function play(page: Page): Promise<void> {
  await login(page, ADMIN);
  await page.goto(`/web/#/details?id=${loadState().items['Lumen Beta']}`);
  await page.locator('#lmn-root').getByRole('button', { name: 'Play' }).click();
}

test('a decoder that fails before the first frame is explained, with nothing private in the details', async ({
  page,
}) => {
  await breakDecoder(page, 0);
  await play(page);

  const dialog = page.getByRole('alertdialog', { name: 'Playback problem' });
  await expect(dialog).toBeVisible({ timeout: 20_000 });
  await expect(dialog).toContainText('PIPELINE_ERROR_DECODE');
  await expect(dialog).toContainText('before the first frame');
  await expect(dialog).toContainText('Method: DirectPlay');
  await expect(dialog).toContainText('vp9');
  await expect(dialog).toContainText('Server can convert it: yes');
  // When this fails, jellyfin-web has begun retrying by itself: see docs/playback-diagnostics.md.
  await expect(dialog).toContainText('no further stream was tried');
  const { items, admin } = loadState();
  const text = (await dialog.textContent())!;
  for (const secret of [
    items['Lumen Beta']!,
    'Lumen Beta',
    admin.token,
    admin.userId,
    '://',
    '/media',
    'ApiKey',
  ])
    expect(text).not.toContain(secret);

  // Closing it puts the dead player away: back on the title's page, not under a loading screen.
  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.locator('.lmn-starting')).toBeHidden();
  await expect(page.locator('video.htmlvideoplayer')).toHaveCount(0);
  await expect(page.locator('#lmn-root').getByRole('button', { name: 'Play' })).toBeVisible();
});

test('in a Watch together group, closing the problem clears the dead player', async ({ page }) => {
  const { admin } = loadState();
  try {
    await breakDecoder(page, 0);
    await login(page, ADMIN);
    await accountButton(page).click();
    await accountMenu(page)
      .getByRole('menuitem', { name: /^Watch together/ })
      .click();
    await page.getByRole('menuitem', { name: 'New group' }).click();
    await expect(accountButton(page)).toHaveAccessibleName(/group/, { timeout: 15_000 });
    await page.evaluate((id) => (location.hash = `#/details?id=${id}`), loadState().items['Lumen Beta']);
    await page.locator('#lmn-root').getByRole('button', { name: 'Play' }).click();
    const dialog = page.getByRole('alertdialog', { name: 'Playback problem' });
    await expect(dialog).toBeVisible({ timeout: 30_000 });
    await dialog.getByRole('button', { name: 'Close' }).click();
    await expect(page.locator('video.htmlvideoplayer')).toHaveCount(0);
    await expect(page.locator('#lmn-root').getByRole('button', { name: 'Play' })).toBeVisible();
  } finally {
    await api('/SyncPlay/Leave', { method: 'POST', token: admin.token }).catch(() => undefined);
  }
});

test("a decoder that fails later is jellyfin-web's to retry, and Playback info says how it went", async ({
  page,
}) => {
  await breakDecoder(page, 72);
  const retry = page.waitForRequest(
    (r) => r.url().includes('/PlaybackInfo') && r.postDataJSON()?.EnableDirectPlay === false,
  );
  await play(page);
  const asked = (await retry).postDataJSON() as Record<string, unknown>;
  expect(asked).toMatchObject({
    AllowVideoStreamCopy: false,
    AudioStreamIndex: 1,
  });
  expect(asked.StartTimeTicks).toBeGreaterThan(10_000_000);

  await expect
    .poll(() => page.locator('video.htmlvideoplayer').evaluate((v: HTMLVideoElement) => v.currentTime), {
      timeout: 30_000,
    })
    .toBeGreaterThan(5);
  await page.mouse.move(400, 300);
  await page.getByRole('button', { name: 'Settings' }).click();
  await page.getByRole('button', { name: 'Playback info' }).click();
  const info = page.locator('.lmn-player-info');
  await expect(info).toContainText('decoder failed (PIPELINE_ERROR_DECODE)');
  await expect(info).toContainText('another stream is playing');
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
});

test("a playback problem is on the settings page's Playback tab, with who, what and why", async ({
  page,
}) => {
  const { admin } = loadState();
  await api('/Lumen/Admin/PlaybackProblems', { method: 'DELETE', token: admin.token });
  await breakDecoder(page, 0);
  await play(page);
  const dialog = page.getByRole('alertdialog', { name: 'Playback problem' });
  await expect(dialog).toBeVisible({ timeout: 20_000 });
  await dialog.getByRole('button', { name: 'Close' }).click();

  await page.goto('/web/#/configurationpage?name=Lumen&tab=playback');
  const row = page.locator('[data-problem]');
  await expect(row).toHaveCount(1);
  await expect(row).toContainText('Lumen Beta (2002)');
  await expect(row).toContainText(ADMIN.name);
  await expect(row).toContainText("The device's decoder failed (PIPELINE_ERROR_DECODE)");
  await expect(row).toContainText('DirectPlay: webm / vp9');
  await expect(row).toContainText('Did not play: no further stream was tried');

  page.once('dialog', (d) => void d.accept());
  await page.getByRole('button', { name: 'Clear' }).click();
  await expect(page.getByText('No playback problems reported.')).toBeVisible();
});
