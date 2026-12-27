import { Inject, Injectable, Logger, OnApplicationBootstrap, OnModuleDestroy } from '@nestjs/common';
import { type Item, type Operation, Prisma } from '@prisma/client';
import type { ConflictAction, OperationConflict, OperationResult } from '@synclet/shared';
import { APP_CONFIG, AppConfig } from '../config';
import { freeName, nameKey } from '../common/names';
import { SyncError } from '../common/sync-error';
import type { IndexSpace } from '../common/types';
import { FilesService } from '../files/files.service';
import { SchedulerService } from '../indexer/scheduler.service';
import { ItemStore } from '../journal/item-store';
import type { Tx } from '../journal/journal.service';
import { pathBelow } from '../journal/subtree-sql';
import { PrismaService } from '../prisma/prisma.service';
import { ItemResolver, type Resolved } from '../sync/item-resolver';
import { toSyncId } from '../sync/sync-ids';
import { type StoredConflict, subtreeSize } from './operation-types';

export const MAX_PARALLEL_OPERATIONS = 2;
const PROGRESS_EVERY_MS = 500;
const POLL_MS = 5_000;

type Step =
  | { kind: 'result'; result: OperationResult }
  | { kind: 'waiting'; conflict: OperationConflict }
  | { kind: 'abort'; error: string }
  | { kind: 'cancelled' };
interface ItemRun { step: Step; items: number; bytes: bigint }
/** Writes a finished item into the operation, within the transaction that copied or deleted it. */
type RecordDone = (tx: Tx, run: ItemRun) => Promise<void>;

const isAbort = (e: unknown) => (e as Error | null)?.name === 'AbortError';
const json = (v: unknown) => v as Prisma.InputJsonValue;

/**
 * Executes operations in the server process (the worker mounts the data read-only). Claims queued
 * operations with SKIP LOCKED – at most one running per user, MAX_PARALLEL_OPERATIONS in total –
 * and works through `sourceIds` from `nextIndex`, one top-level item at a time (each item all or
 * nothing). Rights are checked again per item. A name conflict without a decision parks the
 * operation as `waiting`. The progress is committed together with a delete or copy, so an operation
 * resumed after a crash never handles such an item twice (a move finds the item at its target).
 * `cancelled` (set by the API) stops it between two items or files.
 */
@Injectable()
export class OperationsRunner implements OnApplicationBootstrap, OnModuleDestroy {
  private readonly log = new Logger(OperationsRunner.name);
  private readonly active = new Map<string, AbortController>();
  private readonly jobs = new Set<Promise<void>>();
  private ticking: Promise<void> | null = null;
  private rekick = false;
  private timer?: NodeJS.Timeout;
  private stopped = false;
  /** False until the scheduler's startup cleanup is over (it removes temp entries a running copy would use). */
  private ready: boolean;
  /** recover() + first kick after boot (awaitable for tests). */
  booted: Promise<void> = Promise.resolve();

  constructor(
    private readonly prisma: PrismaService,
    private readonly files: FilesService,
    private readonly resolver: ItemResolver,
    private readonly store: ItemStore,
    private readonly scheduler: SchedulerService,
    @Inject(APP_CONFIG) private readonly config: AppConfig,
  ) {
    this.ready = !config.background;
  }

  onApplicationBootstrap() {
    if (!this.config.background) return;
    // Not awaited: the scheduler's own bootstrap hook may run after this one.
    this.booted = this.scheduler.startupDone.then(async () => {
      if (this.stopped) return;
      const n = await this.recover();
      if (n) this.log.log(`resuming ${n} interrupted operation(s)`);
      if (this.stopped) return;
      this.ready = true;
      this.timer = setInterval(() => this.kick(), POLL_MS);
      this.kick();
    }).catch((e) => this.log.error(`operations recovery failed: ${(e as Error).message}`));
  }

  async onModuleDestroy() {
    this.stopped = true;
    await this.booted;
    clearInterval(this.timer);
    for (const c of this.active.values()) c.abort();
    await Promise.allSettled([...this.jobs]);
  }

  /** After a crash or restart: operations that were running continue at their nextIndex. */
  async recover(): Promise<number> {
    return (await this.prisma.operation.updateMany({ where: { status: 'running' }, data: { status: 'queued' } })).count;
  }

  kick(): void {
    if (this.stopped || !this.ready) return;
    if (this.ticking) { this.rekick = true; return; }
    this.ticking = this.tick().catch((e) => this.log.error(`operations tick failed: ${(e as Error).message}`)).finally(() => {
      this.ticking = null;
      if (this.rekick) { this.rekick = false; this.kick(); }
    });
  }

  cancelRunning(id: string): void {
    this.active.get(id)?.abort();
  }

  async idle(): Promise<void> {
    for (;;) {
      await this.ticking;
      if (this.jobs.size === 0) {
        this.kick();
        await this.ticking;
        if (this.jobs.size === 0) return;
      }
      await Promise.allSettled([...this.jobs]);
    }
  }

  private async tick(): Promise<void> {
    while (!this.stopped && this.active.size < MAX_PARALLEL_OPERATIONS) {
      const id = await this.claim();
      if (!id) return;
      const ctl = new AbortController();
      this.active.set(id, ctl);
      const job: Promise<void> = this.execute(id, ctl.signal)
        .catch(async (e) => {
          this.log.error(`operation ${id} failed: ${(e as Error).stack ?? String(e)}`);
          await this.finish(id, 'failed', { error: 'internal' }).catch(() => {});
        })
        .finally(() => {
          this.active.delete(id);
          this.jobs.delete(job);
          this.kick();
        });
      this.jobs.add(job);
    }
  }

  /** Oldest queued operation of a user with nothing running, marked running (null = none). */
  private async claim(): Promise<string | null> {
    const rows = await this.prisma.$queryRaw<{ id: string }[]>`
      UPDATE "Operation" SET status = 'running', "updatedAt" = now()
      WHERE id = (
        SELECT o.id FROM "Operation" o
        WHERE o.status = 'queued'
          AND NOT EXISTS (SELECT 1 FROM "Operation" r WHERE r."userId" = o."userId" AND r.status = 'running')
        ORDER BY o."createdAt", o.id
        LIMIT 1
        FOR UPDATE SKIP LOCKED)
      RETURNING id`;
    return rows[0]?.id ?? null;
  }

  /** Writes progress while still running; false = the operation was cancelled meanwhile. */
  private async save(id: string, data: Prisma.OperationUpdateManyMutationInput): Promise<boolean> {
    return (await this.prisma.operation.updateMany({ where: { id, status: 'running' }, data })).count > 0;
  }

  /** Progress after a finished item, also for a cancelled operation; false = stop (no longer running). */
  private async saveItemDone(id: string, data: Prisma.OperationUpdateManyMutationInput): Promise<boolean> {
    await this.writeItemDone(this.prisma, id, data);
    return (await this.prisma.operation.findUnique({ where: { id }, select: { status: true } }))?.status === 'running';
  }

  private async writeItemDone(db: Tx, id: string, data: Prisma.OperationUpdateManyMutationInput): Promise<void> {
    await db.operation.updateMany({ where: { id, status: { in: ['running', 'cancelled'] } }, data });
  }

  private async finish(id: string, status: 'done' | 'failed', data: Prisma.OperationUpdateManyMutationInput): Promise<void> {
    await this.save(id, { ...data, status, finishedAt: new Date() });
  }

  private async execute(id: string, signal: AbortSignal): Promise<void> {
    const op = await this.prisma.operation.findUnique({ where: { id } });
    if (!op || op.status !== 'running') return;
    const results = [...((op.results ?? []) as unknown as OperationResult[])];
    let doneItems = op.doneItems;
    let doneBytes = op.doneBytes;
    const answered = op.conflict as StoredConflict | null;
    let lastWrite = 0;
    let progress: Promise<unknown> = Promise.resolve();
    for (let i = op.nextIndex; i < op.sourceIds.length; i++) {
      if (signal.aborted) return;
      const sourceId = op.sourceIds[i];
      const decision = answered?.decision && answered.sourceId === sourceId ? answered.decision : (op.policy as ConflictAction | null);
      let copied = 0n;
      const base = doneBytes;
      const onBytes = (n: number) => {
        copied += BigInt(n);
        if (Date.now() - lastWrite < PROGRESS_EVERY_MS) return;
        lastWrite = Date.now();
        progress = this.save(id, { doneBytes: base + copied }).catch(() => {});
      };
      const oneShot = answered?.decision && answered.sourceId === sourceId ? answered : null;
      const doneData = (run: ItemRun, result: OperationResult): Prisma.OperationUpdateManyMutationInput =>
        ({ nextIndex: i + 1, doneItems: doneItems + run.items, doneBytes: base + run.bytes, results: json([...results, result]), conflict: Prisma.DbNull });
      const recordDone: RecordDone = async (tx, run) => {
        if (run.step.kind === 'result') await this.writeItemDone(tx, id, doneData(run, run.step.result));
      };
      const run = await this.runItem(op, sourceId, decision, oneShot, signal, onBytes, recordDone);
      await progress; // a late progress write must not lower the totals saved below
      const step = run.step;
      if (step.kind === 'cancelled') return;
      if (step.kind === 'waiting') {
        await this.save(id, { status: 'waiting', conflict: json(step.conflict), nextIndex: i, doneItems, doneBytes, results: json(results) });
        return;
      }
      if (step.kind === 'abort') {
        await this.finish(id, 'failed', { error: step.error, nextIndex: i, doneItems, doneBytes, results: json(results) });
        return;
      }
      // Recorded even when the operation was cancelled during this item: it is done on disk.
      const running = await this.saveItemDone(id, doneData(run, step.result));
      results.push(step.result);
      doneItems += run.items;
      doneBytes = base + run.bytes;
      if (!running) return;
    }
    await this.finish(id, 'done', {});
  }

  private async runItem(op: Operation, sourceId: string, decision: ConflictAction | null, oneShot: StoredConflict | null, signal: AbortSignal, onBytes: (n: number) => void, recordDone: RecordDone): Promise<ItemRun> {
    const user = { id: op.userId };
    let src: Resolved & { item: Item };
    try {
      const r = await this.resolver.resolve(user, sourceId, op.kind === 'copy' ? 'read' : 'write');
      if (!r.item) throw new SyncError('invalid_request');
      src = r as Resolved & { item: Item };
    } catch (e) {
      return { step: { kind: 'result', result: { sourceId, name: '', outcome: 'failed', error: e instanceof SyncError ? e.code : 'read_error' } }, items: 1, bytes: 0n };
    }
    const name = src.item.name;
    const { items, bytes } = await subtreeSize(this.prisma, this.store, src.space.id, src.item);
    const result = (outcome: OperationResult['outcome'], extra: Partial<OperationResult> = {}): ItemRun =>
      ({ step: { kind: 'result', result: { sourceId, name, outcome, ...extra } }, items, bytes });
    const abort = (error: string): ItemRun => ({ step: { kind: 'abort', error }, items, bytes });
    const onError = async (e: unknown): Promise<ItemRun> => {
      if (isAbort(e)) return { step: { kind: 'cancelled' }, items, bytes };
      if (e instanceof SyncError && e.code === 'insufficient_storage') return abort('storage_full');
      if (e instanceof SyncError && e.code === 'space_unavailable') return abort('space_unavailable');
      if (op.kind !== 'delete' && e instanceof SyncError && e.code === 'not_found' && !(await this.targetAlive(op))) return abort('target_missing');
      if (!(e instanceof SyncError)) this.log.warn(`operation ${op.id}: ${name}: ${(e as Error).message}`);
      return result('failed', { error: e instanceof SyncError ? e.code : 'read_error' });
    };

    if (op.kind === 'delete') {
      try {
        await this.files.remove(src.space, src.item.id, op.userId, { inTx: (tx) => recordDone(tx, result('done')) });
        return result('done');
      } catch (e) {
        return onError(e);
      }
    }

    let dst: Resolved;
    try {
      dst = await this.resolver.resolve(user, op.targetId ?? '', 'write');
      if (dst.item && dst.item.type !== 'folder') throw new SyncError('not_found');
    } catch (e) {
      const code = e instanceof SyncError ? e.code : '';
      return abort(code === 'forbidden' ? 'target_forbidden' : code === 'space_unavailable' ? 'space_unavailable' : 'target_missing');
    }
    const parentId = dst.item?.id ?? null;
    const sameFolder = src.space.id === dst.space.id && src.item.parentId === parentId;
    if (op.kind === 'move' && sameFolder) return result('done', { resultId: sourceId });
    const action: ConflictAction | null = sameFolder ? 'keepBoth' : decision;

    for (let attempt = 0; attempt < 3; attempt++) {
      const existing = await this.prisma.item.findFirst({
        where: { spaceId: dst.space.id, parentId, nameKey: nameKey(name), deletedAt: null, NOT: { id: src.item.id } },
      });
      if (existing) {
        const canReplace = await this.canReplace(op, existing);
        // A one-shot "replace" was given for another item than the one that is there now.
        const stale = action === 'replace' && oneShot?.existing.id !== undefined && oneShot.existing.id !== toSyncId(existing);
        if (!action || (action === 'replace' && !canReplace) || stale) {
          return { step: { kind: 'waiting', conflict: await this.conflictOf(src.item, existing, sourceId, bytes, canReplace) }, items, bytes };
        }
        if (action === 'skip') return result('skipped');
        // Names that differ only in case (made on the host) are replaced one by one, each with its own decision.
        if (action === 'replace' && op.kind === 'move' && (await this.sameNames(existing, src.item.id)) > 0) {
          try {
            await this.files.remove(dst.space, existing.id, op.userId);
          } catch (e) {
            return onError(e);
          }
          continue;
        }
      }
      try {
        const out = op.kind === 'copy'
          ? await this.files.copy(src.space, dst.space, src.item.id, parentId, {
            onConflict: action === 'keepBoth' ? 'rename' : 'fail', onProgress: onBytes, signal,
            inTx: (tx, copy) => recordDone(tx, result('done', { resultId: toSyncId(copy) })),
            // Replace trashes the old item only once the copy is complete (a long copy may be cancelled).
            ...(existing && action === 'replace' ? { beforePublish: () => this.trashIfUnchanged(dst.space, existing, op.userId) } : {}),
          })
          : await this.files.update(src.space, src.item.id, {
            parentId, targetSpace: dst.space,
            ...(existing && action === 'keepBoth' ? { name: await this.freeNameIn(dst.space, parentId, name, src.item.type === 'folder') } : {}),
            // Trashed together with the move: a move that fails leaves the old item in place.
          }, existing && action === 'replace' ? { replace: { itemId: existing.id, by: op.userId } } : {});
        return result('done', { resultId: toSyncId(out) });
      } catch (e) {
        // Taken meanwhile (someone created the name in parallel): look again and decide.
        if (e instanceof SyncError && e.code === 'name_conflict' && attempt < 2) continue;
        return onError(e);
      }
    }
    return result('failed', { error: 'name_conflict' });
  }

  /** Further live items with the name of `item` in its folder, apart from `sourceId`. */
  private sameNames(item: Item, sourceId: string): Promise<number> {
    return this.prisma.item.count({
      where: { spaceId: item.spaceId, parentId: item.parentId, nameKey: item.nameKey, deletedAt: null, id: { notIn: [item.id, sourceId] } },
    });
  }

  /**
   * Trashes the item a copy replaces, but only while it is still the one decided on: live, same space,
   * folder and name. Renamed, moved or deleted meanwhile → left alone; the publish then runs with
   * `fail` and a name taken again sends the retry loop back to deciding.
   */
  private async trashIfUnchanged(space: IndexSpace, decided: Item, userId: string): Promise<void> {
    const now = await this.prisma.item.findUnique({ where: { id: decided.id } });
    if (!now || now.deletedAt || now.spaceId !== decided.spaceId || now.parentId !== decided.parentId || now.nameKey !== decided.nameKey) return;
    await this.files.remove(space, decided.id, userId);
  }

  /** "Replace" never trashes one of the operation's own sources or a folder containing one. */
  private async canReplace(op: Operation, existing: Item): Promise<boolean> {
    const uuids = op.sourceIds.map((id) => id.slice(2));
    if (uuids.includes(existing.id)) return false;
    if (existing.type !== 'folder') return true;
    // Not `startsWith`: Prisma does not escape %, _ and \ in it.
    const inside = await this.prisma.$queryRaw<unknown[]>`
      SELECT 1 FROM "Item" WHERE id = ANY(${uuids}::uuid[]) AND "spaceId" = ${existing.spaceId}::uuid AND "deletedAt" IS NULL
      AND ${pathBelow(existing.path)} LIMIT 1`;
    return inside.length === 0;
  }

  private async conflictOf(source: Item, existing: Item, sourceId: string, sourceBytes: bigint, canReplace: boolean): Promise<OperationConflict> {
    const ex = await subtreeSize(this.prisma, this.store, existing.spaceId, existing);
    return {
      sourceId, name: source.name, canReplace,
      source: { type: source.type, size: Number(sourceBytes), modifiedAt: source.mtime.toISOString() },
      existing: { id: toSyncId(existing), type: existing.type, size: Number(ex.bytes), modifiedAt: existing.mtime.toISOString() },
    };
  }

  private async freeNameIn(space: IndexSpace, parentId: string | null, name: string, isFolder: boolean): Promise<string> {
    const sibs = await this.store.liveChildren(this.prisma, space.id, parentId);
    return freeName(name, new Set(sibs.map((s) => s.nameKey)), isFolder);
  }

  private async targetAlive(op: Operation): Promise<boolean> {
    try {
      const t = await this.resolver.resolve({ id: op.userId }, op.targetId ?? '', 'write');
      return !t.item || t.item.type === 'folder';
    } catch {
      return false;
    }
  }
}
