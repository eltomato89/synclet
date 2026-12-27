import { type FormEvent, useId, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { FormError } from '@/components/auth/FormError';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Input } from '@/components/ui/input';
import { type MemberRow, nameConflictKey, validateSpaceName } from './forms';
import { MembersEditor, SELECT_CLASS } from './MembersEditor';
import { LoadFailed, notify } from './parts';
import { useAdminGroups, useAdminUsers, useSpaceMutations } from './queries';
import type { SpacePatch, SpaceWire } from './types';
import { Field } from './UserDialog';

/** The server clamps shorter scan intervals to 10 s anyway. */
export const MIN_INTERVAL_SEC = 10;

const wireMembers = (rows: MemberRow[]): NonNullable<SpacePatch['members']> => rows.map((r) => ({ kind: r.kind, id: r.id, role: r.role }));

/** Create a team folder, or edit a space (name for team folders; watch mode and scan interval for external storages). */
export function SpaceDialog({ open, onOpenChange, space }: { open: boolean; onOpenChange(open: boolean): void; space?: SpaceWire }) {
  const { t } = useTranslation();
  const ids = useId();
  const m = useSpaceMutations();
  const users = useAdminUsers();
  const groups = useAdminGroups();
  const external = space?.kind === 'external';
  const [name, setName] = useState(space?.name ?? '');
  const [watch, setWatch] = useState<'auto' | 'off'>(space?.watch ?? 'auto');
  const [interval, setIntervalText] = useState(space?.scanIntervalSec ? String(space.scanIntervalSec) : '');
  const [members, setMembers] = useState<MemberRow[]>(() => (space?.members ?? []).map((x) => ({ ...x })));
  const [submitted, setSubmitted] = useState(false);
  const [pending, setPending] = useState(false);
  const [server, setServer] = useState<{ field: 'name' | null; message: string } | null>(null);

  const nameError = external ? null : validateSpaceName(name);
  const intervalNum = interval.trim() === '' ? null : Number(interval);
  const intervalError = intervalNum !== null && (!Number.isInteger(intervalNum) || intervalNum < MIN_INTERVAL_SEC);
  const shownName = submitted && nameError ? t(`admin.spaces.form.errors.${nameError}`) : server?.field === 'name' ? server.message : undefined;
  const shownInterval = submitted && intervalError ? t('admin.spaces.form.errors.interval') : undefined;

  async function onSubmit(e: FormEvent) {
    e.preventDefault();
    setSubmitted(true);
    if (nameError || intervalError || pending) return;
    setPending(true);
    setServer(null);
    try {
      if (!space) {
        await m.create.mutateAsync({ name: name.trim(), members: wireMembers(members) });
        notify.success(t('admin.spaces.toast.created', { name: name.trim() }));
      } else {
        const patch: SpacePatch = {};
        if (external) {
          if (watch !== (space.watch ?? 'auto')) patch.watch = watch;
          if (intervalNum !== space.scanIntervalSec) patch.scanIntervalSec = intervalNum;
        } else if (name.trim() !== space.name) patch.name = name.trim();
        await m.update.mutateAsync({ id: space.id, patch: { ...patch, members: wireMembers(members) } });
        notify.success(t('admin.spaces.toast.updated', { name: space.name }));
      }
      onOpenChange(false);
    } catch (err) {
      const { key, field } = nameConflictKey(err);
      setServer({ field: external ? null : field, message: t(key) });
    } finally {
      setPending(false);
    }
  }

  return (
    <Dialog open={open} onOpenChange={(o) => { if (!pending) onOpenChange(o); }}>
      <DialogContent className="gap-5 sm:max-w-lg">
        <DialogHeader>
          <DialogTitle className="text-lg font-semibold">
            {space ? t('admin.spaces.form.editTitle', { name: space.name }) : t('admin.spaces.form.createTitle')}
          </DialogTitle>
          <DialogDescription>{space ? space.rootPath : t('admin.spaces.form.createDescription')}</DialogDescription>
        </DialogHeader>
        <form onSubmit={onSubmit} noValidate className="flex max-h-[70vh] flex-col gap-4 overflow-y-auto px-0.5">
          {!external && (
            <Field id={`${ids}-name`} label={t('admin.spaces.form.name')} hint={t('admin.spaces.form.nameHint')} error={shownName}>
              <Input
                id={`${ids}-name`} value={name} autoFocus autoComplete="off"
                aria-invalid={shownName ? true : undefined}
                aria-describedby={shownName ? `${ids}-name-error` : `${ids}-name-hint`}
                onChange={(e) => { setName(e.target.value); setServer(null); }}
              />
            </Field>
          )}
          {external && (
            <>
              <Field id={`${ids}-watch`} label={t('admin.spaces.form.watch')} hint={t('admin.spaces.form.watchHint')}>
                <select id={`${ids}-watch`} value={watch} onChange={(e) => setWatch(e.target.value as 'auto' | 'off')} className={`${SELECT_CLASS} w-full`}>
                  <option value="auto">{t('admin.spaces.watch.auto')}</option>
                  <option value="off">{t('admin.spaces.watch.off')}</option>
                </select>
              </Field>
              <Field id={`${ids}-interval`} label={t('admin.spaces.form.interval')} hint={t('admin.spaces.form.intervalHint')} error={shownInterval}>
                <Input
                  id={`${ids}-interval`} type="number" min={MIN_INTERVAL_SEC} inputMode="numeric" value={interval}
                  aria-invalid={shownInterval ? true : undefined}
                  onChange={(e) => setIntervalText(e.target.value)}
                />
              </Field>
            </>
          )}
          <MembersEditor value={members} onChange={setMembers} users={users.data ?? []} groups={groups.data ?? []} />
          {!users.data && users.isError && (
            <LoadFailed message={t('admin.users.loadError')} retrying={users.isFetching} onRetry={() => void users.refetch()} />
          )}
          {!groups.data && groups.isError && (
            <LoadFailed message={t('admin.groups.loadError')} retrying={groups.isFetching} onRetry={() => void groups.refetch()} />
          )}
          <FormError>{server && !server.field ? server.message : null}</FormError>
          <DialogFooter className="mt-1">
            <Button type="button" variant="outline" onClick={() => onOpenChange(false)} disabled={pending}>{t('common.cancel')}</Button>
            <Button type="submit" disabled={pending}>
              {space ? (pending ? t('admin.users.form.saving') : t('common.save')) : (pending ? t('admin.spaces.form.creating') : t('admin.spaces.form.create'))}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
