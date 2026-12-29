import { expect, test, type Page } from '@playwright/test';
import { ADMIN, api, loadState } from '../support/api';
import { login } from '../support/login';
import { accountButton, accountMenu } from '../support/nav';
import { forgetPlayback } from '../support/playback';

declare global {
  interface Window {
    /** Everything play() was called on. */
    played: HTMLMediaElement[];
  }
}

// Each browser gets past different damage and words its errors its own way: Chromium's are the ones played out here.
test.skip(({ browserName }) => browserName !== 'chromium', "Chromium's decoder errors");
test.afterEach(async ({ page }) => {
  await page.unrouteAll({ behavior: 'ignoreErrors' });
  await forgetPlayback(page, [loadState().items['Lumen Beta']!, loadState().items['Lumen Alpha']!]);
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

async function play(page: Page, title = 'Lumen Beta'): Promise<void> {
  await login(page, ADMIN);
  await page.goto(`/web/#/details?id=${loadState().items[title]}`);
  await page
    .locator('#lmn-root')
    .getByRole('button', { name: /^(Play|Resume)/ })
    .first()
    .click();
}

/** The same failure on a stream with only its sound converted: the video is still the file's own. */
async function breakCopied(page: Page): Promise<void> {
  let first = true;
  await page.route(/\/PlaybackInfo/, async (route) => {
    if (!first) return route.continue();
    first = false;
    const body = { ...route.request().postDataJSON(), EnableDirectPlay: false, EnableDirectStream: false };
    await route.continue({ postData: JSON.stringify(body) });
  });
  let copied = true;
  await page.route(/\/hls1?\/[^?]+\.(mp4|m4s|ts)/, async (route) => {
    if (/AllowVideoStreamCopy=false/i.test(route.request().url())) copied = false;
    const response = await route.fetch();
    const body = await response.body();
    // The samples: everything in the file's `mdat` box.
    const at = copied ? body.indexOf('mdat') : -1;
    if (at > 0) body.fill(0xff, at + 4);
    await route.fulfill({ response, body });
  });
}

/** An account the server won't convert video for: there's nothing to retry with. */
async function refuseConversion(page: Page): Promise<void> {
  await page.route(/\/PlaybackInfo/, async (route) => {
    const response = await route.fetch();
    const body = await response.json();
    for (const source of body.MediaSources ?? []) source.SupportsTranscoding = false;
    await route.fulfill({ response, json: body });
  });
}

/** What jellyfin-web asks the server for: one per stream. */
function streamRequests(page: Page): Record<string, unknown>[] {
  const asked: Record<string, unknown>[] = [];
  page.on('request', (r) => {
    if (r.method() === 'POST' && r.url().includes('/PlaybackInfo')) asked.push(r.postDataJSON());
  });
  return asked;
}

const videoTime = (page: Page): Promise<number> =>
  page.locator('video.htmlvideoplayer').evaluate((v: HTMLVideoElement) => v.currentTime);

test('a decoder that fails before the first frame gets a converted video, from the same place with the same tracks', async ({
  page,
}) => {
  const { admin, items } = loadState();
  const id = items['Lumen Alpha']!;
  await api(`/UserItems/${id}/UserData?userId=${admin.userId}`, {
    method: 'POST',
    token: admin.token,
    body: { PlaybackPositionTicks: 80_000_000 },
  });
  const asked = streamRequests(page);
  await breakDecoder(page, 0);
  // Subtitles on, as if the user had them so.
  let audio: number | undefined;
  let subtitles: number | undefined;
  await page.route(/\/PlaybackInfo/, async (route) => {
    if (subtitles !== undefined) return route.continue();
    const response = await route.fetch();
    const body = await response.json();
    const source = body.MediaSources[0];
    const last = (type: string): number =>
      source.MediaStreams.filter((s: { Type: string }) => s.Type === type).pop().Index;
    audio = last('Audio');
    // The last, which nothing would pick by itself.
    source.DefaultSubtitleStreamIndex = subtitles = last('Subtitle');
    await route.fulfill({ response, json: body });
  });
  await play(page, 'Lumen Alpha');

  await expect.poll(() => asked.length, { timeout: 15_000 }).toBe(2);
  expect(asked[1]).toMatchObject({
    EnableDirectPlay: false,
    AllowVideoStreamCopy: false,
    StartTimeTicks: 80_000_000,
    AudioStreamIndex: audio,
    SubtitleStreamIndex: subtitles,
  });
  await expect.poll(() => videoTime(page), { timeout: 40_000 }).toBeGreaterThan(2);
  // Resumed 8 seconds in: it has to move on from there too.
  const reached = await videoTime(page);
  await expect.poll(() => videoTime(page), { timeout: 15_000 }).toBeGreaterThan(reached + 1);
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  // Once: neither Lumen nor jellyfin-web asks again.
  await page.waitForTimeout(4000);
  expect(asked.length).toBe(2);
});

/** Holds the server's answer to the second request for a stream, the retry, until told. */
async function holdRetry(page: Page): Promise<() => void> {
  let release = (): void => undefined;
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route(/\/PlaybackInfo/, async (route) => {
    if (route.request().postDataJSON()?.EnableDirectPlay !== false) return route.fallback();
    const response = await route.fetch();
    await held;
    await route.fulfill({ response });
  });
  return release;
}

test('going back while the retry is being prepared cancels it', async ({ page }) => {
  const asked = streamRequests(page);
  await breakDecoder(page, 0);
  const release = await holdRetry(page);
  await play(page);
  await expect.poll(() => asked.length, { timeout: 15_000 }).toBe(2);
  await page.evaluate(() => (location.hash = '#/home'));
  // At once, before the watch next looks at the player.
  release();
  await expect(page.locator('.lmn-starting')).toHaveCount(0, { timeout: 5000 });
  await page.waitForTimeout(4000);
  await expect(page.locator('video.htmlvideoplayer')).toHaveCount(0);
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  expect(new URL(page.url()).hash).toContain('home');
});

/** What's left of playback here: jellyfin-web's player, its <video>, and the last thing it told the server. */
async function expectStopped(page: Page, told: string[]): Promise<void> {
  await expect(page.locator('video.htmlvideoplayer')).toHaveCount(0, { timeout: 15_000 });
  const named = () =>
    page.evaluate(() => {
      const slot = (window as unknown as Record<string, { deps: { playbackManager: { getCurrentPlayer(): unknown } } }>)
        .__lmnWebPlugin!;
      return !!slot.deps.playbackManager.getCurrentPlayer();
    });
  await expect.poll(named).toBe(false);
  await expect.poll(() => told[told.length - 1]).toBe('Stopped');
  // jellyfin-web reports progress every 10 seconds.
  await page.waitForTimeout(12_000);
  expect(told[told.length - 1]).toBe('Stopped');
  await expect(page.locator('video.htmlvideoplayer')).toHaveCount(0);
  // Nor one that's off the page, which would still be heard.
  expect(await page.evaluate(() => window.played.filter((v) => !v.paused).length)).toBe(0);
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  expect(new URL(page.url()).hash).toContain('home');
}

for (const [when, fail, held] of [
  ['the converted stream is starting', (page: Page) => breakDecoder(page, 0), /\/hls1?\/[^?]+\.(mp4|m4s|ts)|\.m3u8/],
  // The first converted stream in a page: jellyfin-web still has to fetch its HLS player.
  ['the HLS player is being fetched', (page: Page) => breakDecoder(page, 0), /hls\.js[^/]*\.js/],
  // jellyfin-web first has the server stop the conversion that failed.
  ['the converted stream is about to load', breakCopied, /\/ActiveEncodings/],
] as const)
  test(`going back while ${when} stops it for good`, async ({ page }) => {
    await page.addInitScript(() => {
      const play = HTMLMediaElement.prototype.play;
      window.played = [];
      HTMLMediaElement.prototype.play = function () {
        window.played.push(this);
        return play.call(this);
      };
    });
    const told: string[] = [];
    page.on('request', (r) => {
      const what = /\/Sessions\/Playing(?:\/(Progress|Stopped))?(?:\?|$)/.exec(r.url());
      if (what) told.push(what[1] ?? 'Playing');
    });
    await fail(page);
    let release = (): void => undefined;
    const go = new Promise<void>((resolve) => (release = resolve));
    let waiting = false;
    await page.route(held, async (route) => {
      waiting = true;
      await go;
      await route.continue();
    });
    await play(page);
    await expect.poll(() => waiting, { timeout: 25_000 }).toBe(true);
    await page.evaluate(() => (location.hash = '#/home'));
    await expect(page.locator('.lmn-starting')).toHaveCount(0, { timeout: 5000 });
    // The page is there to use in the meantime, not under the dead video.
    const covered = () =>
      page.evaluate(() => !document.elementFromPoint(innerWidth / 2, innerHeight / 2)?.closest('#lmn-root'));
    await expect.poll(covered).toBe(false);
    // Slow, but within the minute Lumen waits: nothing plays after it.
    await page.waitForTimeout(6000);
    release();
    await expectStopped(page, told);
  });

test('a title played while the last one is being retried is the one that plays', async ({ page }) => {
  const { items } = loadState();
  const asked = streamRequests(page);
  await breakDecoder(page, 0);
  const release = await holdRetry(page);
  await play(page);
  await expect.poll(() => asked.length, { timeout: 15_000 }).toBe(2);
  // This one's decoder works.
  await page.unroute(/\/Videos\/[^/]+\/stream/i);
  await page.evaluate((id) => (location.hash = `#/details?id=${id}`), items['Lumen Alpha']!);
  await expect(page.locator('#lmn-root').getByRole('heading', { name: 'Lumen Alpha' }).first()).toBeAttached();
  await page
    .locator('#lmn-root')
    .getByRole('button', { name: /^(Play|Resume)/ })
    .first()
    .click();
  await expect.poll(() => asked.length, { timeout: 15_000 }).toBe(3);
  release();
  const source = () =>
    page.locator('video.htmlvideoplayer').evaluate((v: HTMLVideoElement) => v.src.replace(/-/g, ''));
  await expect.poll(() => videoTime(page), { timeout: 20_000 }).toBeGreaterThan(3);
  expect(await source()).toContain(items['Lumen Alpha']!.replace(/-/g, ''));
});

test("a retry jellyfin-web makes by itself isn't doubled while the server is slow to answer", async ({
  page,
}) => {
  // A browser that refuses play() in other words than Chromium's: jellyfin-web then retries, with no error event.
  await page.addInitScript(() => {
    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () {
      return play.call(this).catch((e: DOMException) => {
        throw e.name === 'AbortError' && this.error ? new DOMException('', 'NotSupportedError') : e;
      });
    };
  });
  const asked = streamRequests(page);
  await breakDecoder(page, 0);
  const release = await holdRetry(page);
  await play(page);
  await expect.poll(() => asked.length, { timeout: 15_000 }).toBe(2);
  await page.waitForTimeout(3500);
  release();
  await expect.poll(() => videoTime(page), { timeout: 40_000 }).toBeGreaterThan(2);
  expect(asked.length).toBe(2);
});

test('a decoder that fails on a video sent as it is, with only its sound converted, gets a converted one too', async ({
  page,
}) => {
  const { admin } = loadState();
  await api('/Lumen/Admin/PlaybackProblems', { method: 'DELETE', token: admin.token });
  const asked = streamRequests(page);
  await breakCopied(page);
  await play(page);
  await expect.poll(() => asked.length, { timeout: 25_000 }).toBe(2);
  expect(asked[1]).toMatchObject({ EnableDirectPlay: false, AllowVideoStreamCopy: false });
  await expect.poll(() => videoTime(page), { timeout: 40_000 }).toBeGreaterThan(2);
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  // It was the file's own video that failed.
  const problems = await api<{ Failures: { Sent?: string }[] }[]>('/Lumen/Admin/PlaybackProblems', {
    token: admin.token,
  });
  expect(JSON.stringify(problems)).toContain('vp9 (copied)');
});

test("a retry the server can't deliver ends in an explanation, not in more retries", async ({ page }) => {
  const asked = streamRequests(page);
  await breakDecoder(page, 0);
  await page.route(/\/hls1?\/[^?]+\.(mp4|m4s|ts)/, (route) => route.fulfill({ status: 500 }));
  await play(page);
  await expect(page.getByText('Playback ran into a problem.')).toBeVisible({ timeout: 40_000 });
  // Lumen's one, then the last one jellyfin-web allows itself.
  await page.waitForTimeout(4000);
  expect(asked.length).toBe(3);
});

test('a decoder that fails before the first frame is explained, with nothing private in the details', async ({
  page,
}) => {
  await breakDecoder(page, 0);
  await refuseConversion(page);
  await play(page);

  const dialog = page.getByRole('alertdialog', { name: 'Playback problem' });
  await expect(dialog).toBeVisible({ timeout: 20_000 });
  await expect(dialog).toContainText('PIPELINE_ERROR_DECODE');
  await expect(dialog).toContainText('before the first frame');
  await expect(dialog).toContainText('Method: DirectPlay');
  await expect(dialog).toContainText('vp9');
  await expect(dialog).toContainText('Server can convert it: no');
  await expect(dialog).toContainText('no further stream started');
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
    const asked = streamRequests(page);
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
    // A new stream would hold up the others.
    expect(asked.filter((a) => a.EnableDirectPlay === false)).toHaveLength(0);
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
  const asked = streamRequests(page);
  await breakDecoder(page, 72);
  const retry = page.waitForRequest(
    (r) => r.url().includes('/PlaybackInfo') && r.postDataJSON()?.EnableDirectPlay === false,
  );
  await play(page);
  const second = (await retry).postDataJSON() as Record<string, unknown>;
  expect(second).toMatchObject({
    AllowVideoStreamCopy: false,
    AudioStreamIndex: 1,
  });
  expect(second.StartTimeTicks).toBeGreaterThan(10_000_000);

  await expect
    .poll(() => videoTime(page), { timeout: 30_000 })
    .toBeGreaterThan(5);
  await page.mouse.move(400, 300);
  await page.getByRole('button', { name: 'Settings' }).click();
  await page.getByRole('button', { name: 'Playback info' }).click();
  const info = page.locator('.lmn-player-info');
  await expect(info).toContainText('decoder failed (PIPELINE_ERROR_DECODE)');
  await expect(info).toContainText('another stream is playing');
  // Its own retry, and not one of Lumen's on top.
  expect(asked.length).toBe(2);
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
});

test("a playback problem is on the settings page's Playback tab, with who, what and why", async ({
  page,
}) => {
  const { admin } = loadState();
  await api('/Lumen/Admin/PlaybackProblems', { method: 'DELETE', token: admin.token });
  await breakDecoder(page, 0);
  await refuseConversion(page);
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
  await expect(row).toContainText('Did not play: no further stream started');

  page.once('dialog', (d) => void d.accept());
  await page.getByRole('button', { name: 'Clear' }).click();
  await expect(page.getByText('No playback problems reported.')).toBeVisible();
});

interface Listed {
  Title: string;
  Outcome: string;
  Shown?: string;
  Failures: { Kind: string; Code?: string; Session?: string }[];
  Timeline: { At: string; What: string; Session?: string; Method?: string; OtherTitle: boolean }[];
}
const listed = (): Promise<Listed[]> =>
  api<Listed[]>('/Lumen/Admin/PlaybackProblems', { token: loadState().admin.token });
const clearList = (): Promise<unknown> =>
  api('/Lumen/Admin/PlaybackProblems', { method: 'DELETE', token: loadState().admin.token });
/** jellyfin-web's own window. */
const errorWindow = (page: Page) => page.locator('.dialog.opened').filter({ hasText: 'Playback Error' });

test("a start the server refuses is listed with jellyfin-web's own error, though no player ever started", async ({
  page,
}) => {
  await clearList();
  await page.route(/\/PlaybackInfo/, async (route) => {
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...(await response.json()), ErrorCode: 'NoCompatibleStream' } });
  });
  await play(page);
  await expect(errorWindow(page).filter({ hasText: "isn't compatible" })).toBeVisible({ timeout: 20_000 });
  await expect.poll(async () => (await listed()).length).toBe(1);
  const [problem] = await listed();
  expect(problem).toMatchObject({
    Title: 'Lumen Beta (2002)',
    Outcome: 'gaveUp',
    Shown: 'PlaybackErrorNoCompatibleStream',
    Failures: [{ Kind: 'server' }],
  });
  // jellyfin-web shows two: that one, and a general one about the same.
  expect(problem!.Timeline.map((m) => m.What)).toEqual(['play', 'asked', 'problem', 'error', 'canceled', 'error']);
});

test('going back while a title starts, and the server then failing it, lists the error with what was pressed', async ({
  page,
}) => {
  await clearList();
  let fail = (): void => undefined;
  const failed = new Promise<void>((resolve) => (fail = resolve));
  await page.route(/\/PlaybackInfo/, async (route) => {
    await failed;
    await route.fulfill({ status: 500 });
  });
  const asked = page.waitForRequest(/\/PlaybackInfo/);
  await play(page);
  await asked;
  await page.evaluate(() => (location.hash = '#/home'));
  await expect(page.locator('#lmn-root').getByRole('heading').first()).toBeAttached();
  fail();
  await expect(errorWindow(page)).toBeVisible({ timeout: 20_000 });
  await expect.poll(async () => (await listed()).length).toBe(1);
  const [problem] = await listed();
  expect(problem).toMatchObject({ Title: 'Lumen Beta (2002)', Outcome: 'gaveUp' });
  expect(['ErrorDefault', 'PlaybackError.SERVER_ERROR']).toContain(problem!.Shown);
  expect(problem!.Timeline.map((m) => m.What)).toEqual(['play', 'asked', 'moved', 'canceled', 'problem', 'error']);
});

test("an error window is listed beside what the server was told, at the server's time", async ({ page }) => {
  await clearList();
  // This device's clock is an hour behind.
  await page.addInitScript(() => {
    const RealDate = Date;
    const now = (): number => RealDate.now() - 3_600_000;
    window.Date = class extends RealDate {
      constructor(...args: []) {
        super(...((args.length ? args : [now()]) as []));
      }
      static override now = now;
    } as DateConstructor;
  });
  const began = Date.now();
  await breakDecoder(page, 72);
  await refuseConversion(page);
  await play(page);
  await expect(errorWindow(page)).toContainText('error decoding the media', { timeout: 30_000 });
  await expect
    .poll(async () => (await listed())[0]?.Timeline.map((m) => m.What).join(' '), { timeout: 15_000 })
    .toMatch(/^play asked .*serverStarted .*serverStopped/);
  const [problem] = await listed();
  expect(problem).toMatchObject({ Outcome: 'gaveUp', Shown: 'PlaybackError.MEDIA_DECODE_ERROR' });
  const what = problem!.Timeline.map((m) => m.What);
  expect(what).toEqual(expect.arrayContaining(['started', 'opened', 'problem', 'error', 'stopped']));
  for (const m of problem!.Timeline) {
    expect(Date.parse(m.At)).toBeGreaterThan(began - 1000);
    expect(Date.parse(m.At)).toBeLessThan(Date.now() + 1000);
    expect(m.OtherTitle).toBe(false);
  }
  // Within a second of each other, though one is the device's and the other the server's.
  const at = (step: string): number => Date.parse(problem!.Timeline.find((m) => m.What === step)!.At);
  expect(Math.abs(at('started') - at('serverStarted'))).toBeLessThan(1000);
  expect(Math.abs(at('stopped') - at('serverStopped'))).toBeLessThan(1000);

  await page.goto('/web/#/configurationpage?name=Lumen&tab=playback');
  const row = page.locator('[data-problem]');
  await expect(row).toContainText('“Playback failed due to an error decoding the media”');
  await row.getByText('Technical details').click();
  await expect(row).toContainText('Jellyfin was told a stream stopped');
  if (process.env.SHOTS) await row.screenshot({ path: `${process.env.SHOTS}/row.png` });
});
