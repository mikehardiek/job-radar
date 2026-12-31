import { describe, expect, it } from 'vitest';
import { nextSelection } from './inboxSelection';

describe('nextSelection', () => {
  it('next_below', () => expect(nextSelection([1, 2, 3], new Set([1]), 1)).toBe(2));
  it('skips_gone', () => expect(nextSelection([1, 2, 3, 4], new Set([1, 2, 3]), 1)).toBe(4));
  it('falls_back_above', () => expect(nextSelection([1, 2, 3], new Set([3]), 3)).toBe(2));
  it('falls_back_to_nearest_above', () => expect(nextSelection([1, 2, 3, 4], new Set([2, 4]), 4)).toBe(3));
  it('nothing_left', () => expect(nextSelection([1], new Set([1]), 1)).toBeNull());
  it('unknown_acted_id_takes_first_left', () => expect(nextSelection([1, 2], new Set([1]), 9)).toBe(2));
});
