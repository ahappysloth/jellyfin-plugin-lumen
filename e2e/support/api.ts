import { readFileSync, writeFileSync } from 'node:fs';

export const BASE_URL = process.env.LUMEN_E2E_BASE_URL ?? 'http://localhost:8096';
export const MEDIA_PATH = process.env.LUMEN_E2E_MEDIA_PATH ?? '/media';
export const ADMIN = { name: 'admin', password: 'lumen-admin' };
export const KID = { name: 'kid', password: 'kid-pass' };
/**
 * The stub Seerr's port (support/stub-seerr.mjs reads the same variable; playwright.config.ts starts it). Another port
 * lets runs side by side keep their own stub.
 */
export const STUB_SEERR_PORT = Number(process.env.LUMEN_STUB_SEERR_PORT ?? 5055);
/** Where the tests reach the stub Seerr. */
export const STUB_SEERR = `http://localhost:${STUB_SEERR_PORT}`;
/** How the Jellyfin server reaches the stub Seerr (host.docker.internal when Jellyfin runs in Docker). */
export const SEERR_URL = process.env.LUMEN_E2E_SEERR_URL ?? STUB_SEERR;

const STATE_FILE = new URL('../.state.json', import.meta.url);
/** The device the tests' own API calls are signed in from. */
export const DEVICE_ID = 'lumen-e2e';
const clientHeader = (deviceId: string): string =>
  `MediaBrowser Client="Lumen E2E", Device="Playwright", DeviceId="${deviceId}", Version="1.0.0"`;
const CLIENT_HEADER = clientHeader(DEVICE_ID);

export interface Auth {
  token: string;
  userId: string;
}

export interface E2EState {
  admin: Auth;
  kid: Auth;
  /** Movie and series ids by name. */
  items: Record<string, string>;
  libraries: { movies: string; shows: string };
}

interface RequestOptions {
  method?: 'GET' | 'POST' | 'DELETE';
  token?: string;
  /** The device id the request's Authorization header names, when not the tests' own (DEVICE_ID). */
  deviceId?: string;
  body?: unknown;
  query?: Record<string, string | number | boolean | undefined>;
}

export async function api<T = unknown>(path: string, options: RequestOptions = {}): Promise<T> {
  const url = new URL(path.replace(/^\//, ''), BASE_URL.endsWith('/') ? BASE_URL : `${BASE_URL}/`);
  for (const [key, value] of Object.entries(options.query ?? {})) {
    if (value !== undefined) url.searchParams.set(key, String(value));
  }
  const header = options.deviceId ? clientHeader(options.deviceId) : CLIENT_HEADER;
  const response = await fetch(url, {
    method: options.method ?? 'GET',
    headers: {
      Authorization: options.token ? `${header}, Token="${options.token}"` : header,
      ...(options.body === undefined ? {} : { 'Content-Type': 'application/json' }),
    },
    body: options.body === undefined ? undefined : JSON.stringify(options.body),
  });
  if (!response.ok) throw new Error(`${options.method ?? 'GET'} ${path} -> ${response.status} ${await response.text()}`);
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

/**
 * Signs in. `deviceId`: as another device than the tests' own, for a second session of the same user (signing in again
 * as DEVICE_ID would end the session every spec shares).
 */
export async function authenticate(user: { name: string; password: string }, deviceId?: string): Promise<Auth> {
  const result = await api<{ AccessToken: string; User: { Id: string } }>('/Users/AuthenticateByName', {
    method: 'POST',
    body: { Username: user.name, Pw: user.password },
    deviceId,
  });
  return { token: result.AccessToken, userId: result.User.Id };
}

export async function waitFor<T>(probe: () => Promise<T | undefined>, timeoutMs: number, what: string): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const value = await probe().catch(() => undefined);
    if (value !== undefined) return value;
    if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}`);
    await new Promise((r) => setTimeout(r, 1000));
  }
}

export function saveState(state: E2EState): void {
  writeFileSync(STATE_FILE, JSON.stringify(state, null, 2));
}

export function loadState(): E2EState {
  return JSON.parse(readFileSync(STATE_FILE, 'utf8')) as E2EState;
}

/**
 * Saves a configuration a spec has been holding since before another save: what it found, put back, or the same one
 * with another change. Lumen refuses a save that wasn't made from the settings as they are now, so the values go as
 * held and the revision as it is now.
 */
export async function saveLumenConfig(config: Record<string, unknown>): Promise<void> {
  const { admin } = loadState();
  const { SettingsRevision } = await api<{ SettingsRevision: number }>('/Lumen/Admin/Config', { token: admin.token });
  await api('/Lumen/Admin/Config', { method: 'POST', token: admin.token, body: { ...config, SettingsRevision } });
}

export async function resetLumen(): Promise<void> {
  await api('/Lumen/Admin/Config/Reset', { method: 'POST', token: loadState().admin.token });
}
