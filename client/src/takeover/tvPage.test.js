import { afterEach, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { parseRoute } from './routes';

const page = readFileSync('../tv/res/raw/page.js', 'utf8');

const state = (hash) => {
  document.documentElement.className = 'lmn-active lmn-route-' + parseRoute(hash).kind;
  return new Function('document', 'location', 'return ' + page)(document, { hash });
};

afterEach(() => {
  document.documentElement.className = '';
  document.body.replaceChildren();
});

it('only exits or offers updates on actual Home', () => {
  expect(state('#/home?tab=0')).toBe('home');
  for (const query of ['tab=1', 'lumen=history', 'lumen=charts', 'lumen=requests', 'title=movie-1'])
    expect(state('#/home?' + query)).toBe('other');
});

it.each(['alertdialog', 'listbox', 'dialog', 'menu'])('leaves Back to the open %s', (role) => {
  document.body.appendChild(document.createElement('div')).setAttribute('role', role);
  expect(state('#/home')).toBe('overlay');
});

it('keeps the install offer off Home while the player is starting', () => {
  const starting = document.createElement('div');
  starting.className = 'lmn-starting';
  document.body.appendChild(starting);
  expect(state('#/home')).toBe('overlay');
  starting.remove();
  expect(state('#/home')).toBe('home');
});
