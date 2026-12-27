import '@testing-library/jest-dom/vitest';
import { afterAll } from 'vitest';

// In a browser, timers end with their page. Here they are Node's and outlive the test file's jsdom: sonner's
// 200 ms timer for a closing toast then fails with "window is not defined". So end them with the file.
const timers = new Set<ReturnType<typeof setTimeout>>();
const setNodeTimeout = globalThis.setTimeout;
globalThis.setTimeout = Object.assign((...args: Parameters<typeof setTimeout>) => {
  const timer = setNodeTimeout(...args);
  timers.add(timer);
  return timer;
}, setNodeTimeout);
afterAll(() => { for (const timer of timers) clearTimeout(timer); });
