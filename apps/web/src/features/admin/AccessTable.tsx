import type { SyncDevice } from '@synclet/shared';
import type { ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { adminErrorKey } from './forms';
import { formatDateTime, formatRelative } from './parts';

const PLATFORMS: Record<SyncDevice['platform'], string> = {
  ios: 'iOS', android: 'Android', macos: 'macOS', windows: 'Windows', linux: 'Linux', web: 'Web',
};

/** Sync devices with a "Revoke" button each: a user's in the admin area, or the own ones ("My devices"). */
export function DevicesTable({ devices, loading, error, onRevoke }: {
  devices: SyncDevice[] | undefined; loading: boolean; error: unknown; onRevoke(device: SyncDevice): void;
}) {
  const { t, i18n } = useTranslation();
  const locale = i18n.language;
  return (
    <AccessTable
      loading={loading}
      error={error}
      empty={t('admin.detail.noDevices')}
      label={t('admin.detail.devices')}
      head={[t('admin.detail.device'), t('admin.detail.app'), t('admin.detail.lastSeen')]}
      rows={(devices ?? []).map((d) => {
        const seen = d.lastSeenAt ? formatRelative(d.lastSeenAt, locale) : t('admin.users.never');
        return {
          id: d.id,
          cells: [
            <span key="n" className="block min-w-0">
              <span className="block truncate font-medium text-foreground" title={d.name}>{d.name}</span>
              <span className="block truncate text-xs text-muted-foreground">
                {PLATFORMS[d.platform] ?? d.platform}
                {/* The "Last seen" column needs more width than a phone has. */}
                <span className="md:hidden"> · {t('admin.detail.lastSeen')}: {seen}</span>
              </span>
            </span>,
            <span key="v" className="tabular-nums">{d.appVersion}</span>,
            <span key="l" title={d.lastSeenAt ? formatDateTime(d.lastSeenAt, locale) : undefined}>{seen}</span>,
          ],
          action: (
            <Button variant="ghost" size="sm" onClick={() => onRevoke(d)} className="text-muted-foreground hover:text-destructive"
              aria-label={t('admin.detail.revokeDeviceFor', { name: d.name })}
            >
              {t('admin.detail.revoke')}
            </Button>
          ),
        };
      })}
    />
  );
}

export function AccessTable({ loading, error, empty, label, head, rows }: {
  loading: boolean;
  error: unknown;
  empty: string;
  label: string;
  head: [string, string, string];
  rows: { id: string; cells: ReactNode[]; action: ReactNode }[];
}) {
  const { t } = useTranslation();
  if (loading) {
    return <div aria-hidden className="flex flex-col gap-2"><Skeleton className="h-10 w-full" /><Skeleton className="h-10 w-full" /></div>;
  }
  if (error && !rows.length) return <p className="text-sm text-destructive">{t(adminErrorKey(error))}</p>;
  if (!rows.length) return <p className="rounded-lg border border-dashed px-4 py-6 text-sm text-muted-foreground">{empty}</p>;
  return (
    <div className="overflow-hidden rounded-lg border">
      <table aria-label={label} className="w-full table-fixed border-separate border-spacing-0 text-sm">
        <thead className="bg-canvas text-xs text-muted-foreground">
          <tr className="[&>th]:h-8 [&>th]:border-b [&>th]:px-3 [&>th]:text-left [&>th]:font-medium">
            <th scope="col">{head[0]}</th>
            <th scope="col" className="hidden w-36 sm:table-cell">{head[1]}</th>
            <th scope="col" className="hidden w-36 md:table-cell">{head[2]}</th>
            <th scope="col" className="w-28"><span className="sr-only">{t('common.more')}</span></th>
          </tr>
        </thead>
        <tbody>
          {rows.map((r) => (
            <tr key={r.id} className="h-12 text-muted-foreground tabular-nums [&:not(:last-child)>td]:border-b [&>td]:border-border/70">
              <td className="min-w-0 px-3">{r.cells[0]}</td>
              <td className="hidden truncate px-3 sm:table-cell">{r.cells[1]}</td>
              <td className="hidden truncate px-3 md:table-cell">{r.cells[2]}</td>
              <td className="px-2 text-right">{r.action}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
