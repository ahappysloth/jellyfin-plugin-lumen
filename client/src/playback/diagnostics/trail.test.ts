import { afterEach, expect, it } from 'vitest';
import { clearTrail, note, trail } from './trail';

afterEach(clearTrail);

it('sends no more steps than the server takes, however often a report is sent again: the first and the newest', () => {
  for (let i = 0; i < 11; i++) note('next');
  note('problem');
  const first = trail();
  let sent = first;
  for (let i = 0; i < 40; i++) {
    note(i % 2 ? 'next' : 'back');
    sent = trail(sent);
  }
  expect(sent).toHaveLength(24);
  expect(sent.slice(0, 12)).toEqual(first);
  expect(sent.slice(-12)).toEqual(trail());
});
