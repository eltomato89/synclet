import type { QueryClient } from '@tanstack/react-query';
import { clearUploadFingerprints, resetUploads } from '@/features/files/uploads';
import { clearPreviewTokens } from '@/features/preview/preview-url';
import { clearAllRecentSearches } from '@/features/search/queries';

/**
 * Forgets everything this browser holds of the user whose session ended: on a shared machine the
 * next user must find none of it. AuthProvider runs it for every end of a session (sign-out here or
 * in another tab, expiry, another user signing in). New per-user stores belong in here.
 */
export function forgetUserData(qc: QueryClient): void {
  resetUploads();
  clearUploadFingerprints();
  clearPreviewTokens();
  clearAllRecentSearches();
  // `auth` queries describe the server's sign-in methods, and the sign-in pages may be using them.
  qc.removeQueries({ predicate: (q) => q.queryKey[0] !== 'auth' });
  qc.getMutationCache().clear();
}
