import { ApiError } from '@/lib/api';

const KNOWN = new Set([
  'name_conflict', 'invalid_name', 'invalid_move', 'not_found', 'conflict', 'too_large', 'forbidden', 'unauthorized', 'network', 'server_error', 'upload_expired', 'space_unavailable', 'invalid_target', 'insufficient_storage', 'rate_limited',
]);

/** i18n key (`files.errors.<code>`) for a Sync API error code or a thrown error; `fallback` when it is not a known one. */
export function errorKey(err: unknown, fallback = 'files.errors.unknown'): string {
  const code = err instanceof ApiError ? err.code : typeof err === 'string' ? err : err instanceof TypeError ? 'network' : 'unknown';
  return KNOWN.has(code) ? `files.errors.${code}` : fallback;
}
