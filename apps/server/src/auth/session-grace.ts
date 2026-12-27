import type { Prisma, Session } from '@prisma/client';

/**
 * A refresh token rotated this recently may be presented again: two tabs refreshing at once (no Web
 * Locks on plain http), or a retry after a lost response. Later it counts as a copied token.
 */
export const ROTATION_GRACE_MS = 10_000;

export function inRotationGrace(s: Pick<Session, 'revokedAt' | 'revokedReason'> | null): boolean {
  return s?.revokedReason === 'rotated' && !!s.revokedAt && Date.now() - s.revokedAt.getTime() < ROTATION_GRACE_MS;
}

/** Sessions whose token still works: every way of ending sessions must cover the ones in the grace period too. */
export function usableSessions(): Prisma.SessionWhereInput {
  return { OR: [{ revokedAt: null }, { revokedReason: 'rotated', revokedAt: { gt: new Date(Date.now() - ROTATION_GRACE_MS) } }] };
}
