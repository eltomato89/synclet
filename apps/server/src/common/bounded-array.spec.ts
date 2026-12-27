import { z } from 'zod';
import { boundedArray } from './bounded-array';

describe('boundedArray', () => {
  it('refuses a longer array without looking at its elements', () => {
    const seen = jest.fn(() => true);
    const schema = z.object({ ids: boundedArray(z.unknown().refine(seen), 100) });
    const r = schema.safeParse({ ids: new Array(100_000).fill(0) });
    expect(r.error?.issues).toMatchObject([{ path: ['ids'], message: 'Array must contain at most 100 element(s)' }]);
    expect(seen).not.toHaveBeenCalled();
  });

  it('otherwise behaves like z.array', () => {
    const item = z.string().trim();
    const [bounded, plain] = [boundedArray(item, 3, 1), z.array(item).min(1).max(3)].map((s) => z.object({ a: s, b: s.optional() }));
    for (const a of [undefined, null, 'x', {}, [], [1, 'x', 2], [' a ', 'b'], ['a', 'b', 'c']]) {
      for (const v of [{ a }, { a: ['a'], b: a }]) {
        const [x, y] = [bounded.safeParse(v), plain.safeParse(v)];
        expect([x.data, x.error?.issues]).toEqual([y.data, y.error?.issues]);
      }
    }
  });
});
