import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createEvents, createPluginManager, runDefiner } from '../../test/webPluginDefiner';
import { countActivity } from './stillWatching';
import { WEB_PLUGIN_KEY, WEB_PLUGIN_NAME } from './webPlugin';

const win = window as unknown as Record<string, unknown>;
const resetSession = vi.fn();
let stop: () => void = () => undefined;

async function start(plugin: object = { resetSession }): Promise<void> {
  runDefiner(window);
  const manager = createPluginManager(createEvents());
  await manager.loadPlugin(window, WEB_PLUGIN_NAME);
  await manager.loadPlugin(window, { id: 'access', type: 'preplayintercept' });
  await manager.loadPlugin(window, { id: 'still-watching', type: 'preplayintercept', ...plugin });
  stop = countActivity();
}

const move = (screenX: number, screenY: number): boolean =>
  window.dispatchEvent(new MouseEvent('pointermove', { screenX, screenY }));

describe('countActivity', () => {
  beforeEach(() => resetSession.mockReset());
  const clear = (): void => {
    stop();
    Reflect.deleteProperty(win, WEB_PLUGIN_KEY);
    Reflect.deleteProperty(win, WEB_PLUGIN_NAME);
  };
  afterEach(clear);

  it.each(['pointerdown', 'click', 'wheel', 'keydown', 'command'])(
    "starts jellyfin-web's count again on %s, even one kept from the page",
    async (type) => {
      await start();
      const button = document.body.appendChild(document.createElement('button'));
      button.addEventListener(type, (e) => e.stopPropagation());
      button.dispatchEvent(new Event(type, { bubbles: true }));
      button.remove();
      expect(resetSession).toHaveBeenCalledTimes(1);
    },
  );

  it('counts the mouse only when it really moves', async () => {
    await start();
    move(100, 100);
    move(100, 100);
    move(105, 104);
    expect(resetSession).not.toHaveBeenCalled();
    move(100, 112);
    expect(resetSession).toHaveBeenCalledTimes(1);
    move(104, 112);
    expect(resetSession).toHaveBeenCalledTimes(1);
  });

  it('takes a slow drift for no move', async () => {
    vi.useFakeTimers();
    try {
      await start();
      for (let x = 100; x < 130; x += 3) {
        move(x, 100);
        vi.advanceTimersByTime(60_000);
      }
      expect(resetSession).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it("counts another device's command, and not a message the server shows", async () => {
    await start();
    const command = (name: string): boolean =>
      document.body.dispatchEvent(new CustomEvent('command', { detail: { command: name }, bubbles: true }));
    command('unknown');
    expect(resetSession).not.toHaveBeenCalled();
    command('pause');
    expect(resetSession).toHaveBeenCalledTimes(1);
  });

  it('leaves the question to its own buttons while it is asked', async () => {
    await start();
    const dialog = document.body.appendChild(document.createElement('div'));
    dialog.className = 'formDialog align-items-center';
    dialog.innerHTML = '<button class="button-cancel"></button><button class="button-submit"></button>';
    dialog.dispatchEvent(new Event('click', { bubbles: true }));
    expect(resetSession).not.toHaveBeenCalled();
    // A message to dismiss is no question
    dialog.innerHTML = '<button class="button-submit"></button>';
    dialog.dispatchEvent(new Event('click', { bubbles: true }));
    expect(resetSession).toHaveBeenCalledTimes(1);
    dialog.remove();
  });

  it('is over when the player closes', async () => {
    await start();
    stop();
    window.dispatchEvent(new Event('keydown'));
    expect(resetSession).not.toHaveBeenCalled();
  });

  it('leaves alone a plugin without the reset, one that fails, and a page without plugins', async () => {
    // jsdom hands what a listener throws to window.onerror
    const failed = vi.fn((e: ErrorEvent) => e.preventDefault());
    window.addEventListener('error', failed);
    const press = (): boolean => window.dispatchEvent(new Event('keydown'));
    await start({ resetSession: undefined });
    press();
    clear();
    stop = countActivity();
    press();
    clear();
    const broken = vi.fn(() => {
      throw new Error('changed');
    });
    await start({ resetSession: broken });
    press();
    window.removeEventListener('error', failed);
    expect(broken).toHaveBeenCalledTimes(1);
    expect(failed).not.toHaveBeenCalled();
  });
});
