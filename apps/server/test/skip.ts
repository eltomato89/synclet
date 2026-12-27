/**
 * For a test (or a part of it) this machine cannot run: logs why, or fails when CI is set. The
 * Linux test container (scripts/server-tests-linux.sh) provides everything the tests need, so
 * nothing may be skipped there without anybody noticing. The caller returns afterwards.
 */
export function skipForEnvironment(reason: string): void {
  if (process.env.CI) throw new Error(`SKIPPED-ENV: ${reason} (not allowed in CI)`);
  console.warn(`SKIPPED-ENV: ${reason}`);
}

/** Root ignores file permissions, so the permission tests prove nothing then. */
export const isRoot = (): boolean => process.getuid?.() === 0;
