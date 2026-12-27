import type { SyncDevice } from '@synclet/shared';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useTopbar } from '@/components/app-shell/Topbar';
import { ConfirmDialog } from '@/components/ConfirmDialog';
import { Button } from '@/components/ui/button';
import { DevicesTable } from '@/features/admin/AccessTable';
import { adminErrorKey } from '@/features/admin/forms';
import { notify, Section } from '@/features/admin/parts';
import { StatusMessage } from '@/features/files/EmptyState';
import { api } from '@/lib/api';

const DEVICES_KEY = ['devices'] as const;

/** The signed-in user's own sync devices, each revocable (for example after losing a phone). */
export function DevicesPage() {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const devices = useQuery({ queryKey: DEVICES_KEY, queryFn: () => api<SyncDevice[]>('/sync/v1/devices') });
  const revoke = useMutation({
    mutationFn: (id: string) => api<void>(`/sync/v1/devices/${id}`, { method: 'DELETE' }),
    // Share links created with the device end with it.
    onSettled: () => Promise.all([qc.invalidateQueries({ queryKey: DEVICES_KEY }), qc.invalidateQueries({ queryKey: ['shares'] })]),
  });
  const [confirm, setConfirm] = useState<{ device: SyncDevice; open: boolean } | null>(null);

  useEffect(() => {
    const prev = document.title;
    document.title = `${t('devices.title')} – Synclet`;
    return () => { document.title = prev; };
  }, [t]);
  useTopbar(<h1 className="min-w-0 flex-1 truncate text-sm font-semibold">{t('devices.title')}</h1>);

  if (!devices.data && devices.error) {
    return (
      <StatusMessage title={t('devices.loadError')} body={t(adminErrorKey(devices.error))}>
        <Button variant="outline" onClick={() => void devices.refetch()} disabled={devices.isFetching}>{t('common.retry')}</Button>
      </StatusMessage>
    );
  }
  return (
    <div className="px-4 py-6 md:px-6">
      <Section id="devices" title={t('admin.detail.devices')} description={t('devices.hint')}>
        <DevicesTable
          devices={devices.data}
          loading={devices.isPending}
          error={devices.error}
          onRevoke={(device) => setConfirm({ device, open: true })}
        />
      </Section>
      {confirm && (
        <ConfirmDialog
          open={confirm.open}
          onOpenChange={(o) => { if (!o) setConfirm((c) => (c ? { ...c, open: false } : c)); }}
          title={t('admin.detail.confirm.device.title', { device: confirm.device.name })}
          body={t('devices.confirmBody', { device: confirm.device.name })}
          confirmLabel={t('admin.detail.confirm.device.submit')}
          pendingLabel={t('admin.detail.revoking')}
          destructive
          errorMessage={(err) => t(adminErrorKey(err))}
          onConfirm={async () => {
            await revoke.mutateAsync(confirm.device.id);
            notify.success(t('admin.detail.confirm.device.done'));
          }}
        />
      )}
    </div>
  );
}
