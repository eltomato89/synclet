import { z, type ZodTypeAny } from 'zod';

/**
 * An array of at most `max` elements, for request bodies. Unlike `z.array(item).max(max)`, which
 * still validates every element (and collects an issue for each bad one), a longer array is refused
 * by its length alone.
 */
export function boundedArray<T extends ZodTypeAny>(item: T, max: number, min = 0) {
  return z
    .custom<z.input<T>[]>((v) => !Array.isArray(v) || v.length <= max, `Array must contain at most ${max} element(s)`)
    .pipe(z.array(item).min(min));
}
