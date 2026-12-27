import { afterEach, beforeEach, vi } from 'vitest';

/**
 * Closes every BroadcastChannel opened during a test. With `vi.resetModules()` each test loads a new
 * instance of lib/api; the earlier ones would otherwise keep listening and act as further tabs.
 */
export function closeChannelsAfterEach() {
  const open: BroadcastChannel[] = [];
  const Real = globalThis.BroadcastChannel;
  beforeEach(() => {
    vi.stubGlobal('BroadcastChannel', class extends Real {
      constructor(name: string) { super(name); open.push(this); }
    });
  });
  afterEach(() => {
    for (const c of open.splice(0)) c.close();
    vi.unstubAllGlobals();
  });
}
