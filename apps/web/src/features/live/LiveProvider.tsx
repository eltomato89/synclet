import { useQueryClient } from '@tanstack/react-query';
import { createContext, type ReactNode, useContext, useEffect, useState } from 'react';
import { LiveChanges } from './event-stream';

/** Never started: without a provider nothing is announced, so everything polls. */
const Ctx = createContext(new LiveChanges());
export const useLiveChanges = () => useContext(Ctx);
export const LiveContext = Ctx.Provider;

/**
 * A hidden tab gives its stream back after this time: the server allows ten per user (the apps count
 * too), and over plain HTTP/1.1 a browser has six connections per server for all tabs together.
 */
export const HIDDEN_GRACE_MS = 10_000;

/** Keeps the event stream open while the tab is visible. */
export function LiveProvider({ children }: { children: ReactNode }) {
  const qc = useQueryClient();
  const [live] = useState(() => new LiveChanges(() => {
    void qc.invalidateQueries({ queryKey: ['account'] });
    // Access to the open folder may be gone, or its storage missing or back.
    void qc.invalidateQueries({ queryKey: ['folder'] });
  }));
  useEffect(() => {
    let timer: number | undefined;
    const update = () => {
      window.clearTimeout(timer);
      if (document.visibilityState === 'visible') live.start();
      else timer = window.setTimeout(() => live.stop(), HIDDEN_GRACE_MS);
    };
    update();
    document.addEventListener('visibilitychange', update);
    return () => {
      document.removeEventListener('visibilitychange', update);
      window.clearTimeout(timer);
      live.stop();
    };
  }, [live]);
  return <LiveContext value={live}>{children}</LiveContext>;
}
