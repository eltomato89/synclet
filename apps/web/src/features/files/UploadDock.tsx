import type { SyncAccount } from '@synclet/shared';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect } from 'react';
import { api } from '@/lib/api';
import { UploadPanel } from './UploadPanel';
import { getUploadQueue, onUploadDone } from './uploads';

const REFRESH_MS = 250;

/**
 * The tab's uploads in the app shell, so progress, errors and the warning before leaving are there
 * on every page. Also refreshes what a finished upload changes and tells the queue the size limit.
 */
export function UploadDock() {
  const qc = useQueryClient();
  const queue = getUploadQueue();

  useEffect(() => {
    // Batch refreshes: a burst of finished uploads triggers one refetch per folder.
    const pending = new Set<string>();
    let timer: number | undefined;
    // An open timer still fires after unmounting: the caches outlive the shell.
    return onUploadDone((parentId) => {
      pending.add(parentId);
      window.clearTimeout(timer);
      timer = window.setTimeout(() => {
        for (const id of pending) void qc.invalidateQueries({ queryKey: ['folder', id] });
        pending.clear();
        void qc.invalidateQueries({ queryKey: ['account'] });
        void qc.invalidateQueries({ queryKey: ['recent'] });
        void qc.invalidateQueries({ queryKey: ['search'] });
      }, REFRESH_MS);
    });
  }, [qc]);

  const { data: account } = useQuery({ queryKey: ['account'], queryFn: () => api<SyncAccount>('/sync/v1/account') });
  useEffect(() => { if (account) queue.setMaxUploadBytes(account.maxUploadBytes); }, [account, queue]);

  return <UploadPanel queue={queue} />;
}
