import { Logger } from '@nestjs/common';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, readdir, readFile, rename, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import { Readable } from 'node:stream';
import path from 'node:path';
import { createTestApp, createTestSpace, createTestUser, personalSpace, TestContext } from '../../test/context';
import { DiscoveryService } from '../spaces/discovery.service';
import { trashStagingName } from '../common/names';
import { FilesService } from '../files/files.service';
import { TrashService } from '../trash/trash.service';
import { DerivativesGc } from '../derivatives/derivatives-gc';
import { ItemStore } from '../journal/item-store';
import { JournalService } from '../journal/journal.service';
import { TusService } from '../uploads/tus';
import { VersionsService } from '../versions/versions.service';
import { IndexerService } from './indexer.service';
import { SchedulerService } from './scheduler.service';
import { WatcherService } from './watcher.service';

describe('SchedulerService', () => {
  let ctx: TestContext;
  beforeEach(async () => { ctx = await createTestApp(); });
  afterEach(async () => { jest.restoreAllMocks(); await ctx.close(); });

  it('removes leftover temp files at startup and scans all users', async () => {
    const user = await createTestUser(ctx);
    const root = path.join(ctx.config.dataRoot, user.username);
    await writeFile(path.join(root, '.synclet-tmp-00000000000dead0'), 'partial');
    await writeFile(path.join(root, 'real.txt'), 'x');
    const s = ctx.app.get(SchedulerService);
    expect(await s.startupCleanup()).toBe(1);
    expect(await readdir(root)).toEqual(['real.txt']);
    await s.scanAll();
    expect(await ctx.prisma.item.count()).toBe(1);
    expect(s.lastFullScanAt).toBeInstanceOf(Date);
  });

  it('maintenance purges old tombstones', async () => {
    const user = await createTestUser(ctx);
    await ctx.prisma.item.create({ data: { spaceId: user.id, type: 'file', name: 'x', nameKey: 'x', path: 'x', mtime: new Date(), deletedAt: new Date(Date.now() - 48 * 3600 * 1000) } });
    await ctx.app.get(SchedulerService).maintenance();
    expect(await ctx.prisma.item.count()).toBe(0);
  });

  it('status endpoint is admin-only', async () => {
    const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery' } });
    const token = res.json().accessToken;
    const status = await ctx.app.inject({ method: 'GET', url: '/api/admin/status', headers: { authorization: `Bearer ${token}` } });
    expect(status.json()).toMatchObject({ watch: 'off', users: { total: 1, disabled: 0 } });
    expect((await ctx.app.inject({ method: 'GET', url: '/api/admin/status' })).statusCode).toBe(401);
  });

  it('startup cleanup sweeps old temp files and dirs at any depth, sparing trash and symlinked ones', async () => {
    const user = await createTestUser(ctx);
    const root = path.join(ctx.config.dataRoot, user.username);
    const outside = await mkdtemp(path.join(os.tmpdir(), 'synclet-outside-'));
    await writeFile(path.join(outside, '.synclet-tmp-0000000000000ee9'), 'x');
    await mkdir(path.join(root, 'a', 'b'), { recursive: true });
    await mkdir(path.join(root, '.synclet-tmp-000000000000d140', 'inner'), { recursive: true });
    await writeFile(path.join(root, '.synclet-tmp-000000000000d140', 'inner', 'f'), 'x');
    await writeFile(path.join(root, 'a', 'b', '.synclet-tmp-0000000000deeb00'), 'x');
    await writeFile(path.join(root, 'a', '.synclet-tmp-000000000f4e5400'), 'x');
    await mkdir(path.join(root, '.synclet-trash-x'));
    await writeFile(path.join(root, '.synclet-trash-x', '.synclet-tmp-00000000014a5400'), 'x');
    await symlink(outside, path.join(root, 'a', 'link'));
    await symlink(outside, path.join(root, '.synclet-tmp-0000000000114c00'));
    expect(await ctx.app.get(SchedulerService).startupCleanup()).toBe(3);
    expect((await readdir(root)).sort()).toEqual(['.synclet-tmp-0000000000114c00', '.synclet-trash-x', 'a']);
    expect((await readdir(path.join(root, 'a'))).sort()).toEqual(['b', 'link']);
    expect(await readdir(path.join(root, '.synclet-trash-x'))).toEqual(['.synclet-tmp-00000000014a5400']);
    expect(await readdir(outside)).toEqual(['.synclet-tmp-0000000000000ee9']);
    await rm(outside, { recursive: true, force: true });
  });

  it('cleanup spares names that only look like temp entries of the server', async () => {
    const user = await createTestUser(ctx);
    const nas = await createTestSpace(ctx, 'NAS', 'external');
    const names = ['.synclet-tmp-backup', '.synclet-tmp-2024', '.synclet-tmp-0A1B2C3D4E5F6A7B', '.synclet-tmp-0a1b2c3d4e5f6a7', '.synclet-tmp-0a1b2c3d4e5f6a7b8'].sort();
    for (const dir of [path.join(ctx.config.dataRoot, user.username), path.join(ctx.config.dataRoot, user.username, 'a'), path.join(nas.rootPath, 'a')]) {
      for (const n of names) {
        await mkdir(path.join(dir, n), { recursive: true });
        await writeFile(path.join(dir, n, 'mine.txt'), 'x');
      }
    }
    const s = ctx.app.get(SchedulerService);
    expect(await s.startupCleanup()).toBe(0);
    expect(await s.deepCleanup(new Date(Date.now() + 1000))).toBe(0);
    expect(await readdir(path.join(ctx.config.dataRoot, user.username, 'a'))).toEqual(names);
    expect(await readdir(path.join(nas.rootPath, 'a', names[0]))).toEqual(['mine.txt']);
    await s.scanAll(); // still ignored, as before
    expect((await ctx.prisma.item.findMany()).map((i) => i.path)).toEqual(['a', 'a']);
  });

  it('scanAll refreshes the watcher user map (disabled users are dropped)', async () => {
    const user = await createTestUser(ctx);
    const watcher = ctx.app.get(WatcherService);
    await watcher.refresh();
    const root = path.join(ctx.config.dataRoot, user.username);
    await writeFile(path.join(root, 'a.txt'), 'x');
    await ctx.prisma.user.update({ where: { id: user.id }, data: { disabledAt: new Date() } });
    await ctx.app.get(SchedulerService).scanAll();
    watcher.handleEvents([{ type: 'create', path: path.join(root, 'a.txt') }]);
    await watcher.flush();
    expect(await ctx.prisma.item.count()).toBe(0);
    await ctx.prisma.user.update({ where: { id: user.id }, data: { disabledAt: null } });
    await ctx.app.get(SchedulerService).scanAll();
    watcher.handleEvents([{ type: 'create', path: path.join(root, 'a.txt') }]);
    await watcher.flush();
    expect(await ctx.prisma.item.count()).toBe(1);
  });
  it('scans a new user right away so an existing folder is adopted without waiting for the periodic scan', async () => {
    await mkdir(path.join(ctx.config.dataRoot, 'jens', 'Bestand'), { recursive: true });
    await writeFile(path.join(ctx.config.dataRoot, 'jens', 'Bestand', 'alt.txt'), 'alt');
    const s = ctx.app.get(SchedulerService);
    const scanUser = jest.spyOn(s, 'scanUser');
    ctx.config.background = true;
    try {
      const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery' } });
      expect(res.statusCode).toBe(201);
      expect(scanUser).toHaveBeenCalledTimes(1);
      await scanUser.mock.results[0].value;
    } finally {
      ctx.config.background = false;
    }
    expect((await ctx.prisma.item.findMany({ orderBy: { path: 'asc' } })).map((i) => i.path)).toEqual(['Bestand', 'Bestand/alt.txt']);
  });

  it('does not scan new users when background jobs are off', async () => {
    const scanUser = jest.spyOn(ctx.app.get(SchedulerService), 'scanUser');
    const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery' } });
    expect(res.statusCode).toBe(201);
    expect(scanUser).not.toHaveBeenCalled();
  });

  it('bootstrap finishes trash recovery before the first scan (no delete journaled for an uncommitted delete)', async () => {
    const user = await createTestUser(ctx);
    const root = path.join(ctx.config.dataRoot, user.username);
    const files = ctx.app.get(FilesService);
    const a = await files.createFolder(personalSpace(ctx, user), null, 'A');
    const x = await files.upload(personalSpace(ctx, user), a.id, 'x.txt', Readable.from([Buffer.from('x')]), {});
    // Crash between staging rename and commit: rows live, path vacated, intent on /meta.
    const trashId = '11111111-2222-4333-8444-777777777777';
    await mkdir(path.join(ctx.config.metaRoot, 'staging'), { recursive: true });
    await writeFile(path.join(ctx.config.metaRoot, 'staging', `${trashId}.json`),
      JSON.stringify({ userId: user.id, username: user.username, itemId: x.id, originalRel: 'A/x.txt', name: 'x.txt', type: 'file' }));
    await rename(path.join(root, 'A', 'x.txt'), path.join(root, trashStagingName(trashId)));
    const before = await ctx.prisma.fileChange.count();

    const s = ctx.app.get(SchedulerService);
    const indexer = ctx.app.get(IndexerService);
    let scan: Promise<unknown> = Promise.resolve();
    let restoredWhenScanStarted: boolean | null = null;
    jest.spyOn(s, 'scanAll').mockImplementation(() => {
      restoredWhenScanStarted = existsSync(path.join(root, 'A', 'x.txt'));
      scan = indexer.fullScan(personalSpace(ctx, user));
      return scan.then(() => undefined);
    });
    ctx.config.background = true;
    try {
      await s.onApplicationBootstrap();
      expect(restoredWhenScanStarted).toBe(true);
      expect(await scan).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    } finally {
      await s.initialRun;
      s.onModuleDestroy();
      ctx.config.background = false;
    }
    expect(await readFile(path.join(root, 'A', 'x.txt'), 'utf8')).toBe('x');
    expect(await ctx.prisma.fileChange.count()).toBe(before);
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: x.id } })).deletedAt).toBeNull();
  });
  it('bootstrap starts the watcher only after cleanup and staged-trash recovery, before the first scan', async () => {
    const s = ctx.app.get(SchedulerService);
    const watcher = ctx.app.get(WatcherService);
    const files = ctx.app.get(FilesService);
    const order: string[] = [];
    let releaseRecovery!: () => void;
    const recoveryGate = new Promise<void>((r) => { releaseRecovery = r; });
    jest.spyOn(ctx.app.get(DiscoveryService), 'discover').mockImplementation(async () => { order.push('discover'); return { created: [], changed: [] }; });
    jest.spyOn(s, 'startupCleanup').mockImplementation(async () => { order.push('cleanup'); return 0; });
    jest.spyOn(files, 'recoverStagedTrash').mockImplementation(async () => { order.push('recover:start'); await recoveryGate; order.push('recover:end'); return 0; });
    const start = jest.spyOn(watcher, 'start').mockImplementation(async () => { order.push('watcher'); });
    jest.spyOn(s, 'scanAll').mockImplementation(async () => { order.push('scan'); });
    // The deep sweep of team/external storages starts after boot and is not awaited.
    jest.spyOn(s, 'deepCleanup').mockImplementation(() => { order.push('deep'); return new Promise<number>(() => {}); });
    ctx.config.background = true;
    try {
      // The watcher's own bootstrap hook must not subscribe (Nest runs hooks concurrently).
      await watcher.onApplicationBootstrap();
      expect(watcher.mode).toBe('off');
      const boot = s.onApplicationBootstrap();
      await new Promise((r) => setImmediate(r));
      expect(order).toEqual(['discover', 'cleanup', 'recover:start']);
      expect(start).not.toHaveBeenCalled();
      releaseRecovery();
      await boot;
      expect(order).toEqual(['discover', 'cleanup', 'recover:start', 'recover:end', 'watcher', 'deep', 'scan']);
    } finally {
      await s.initialRun;
      s.onModuleDestroy();
      ctx.config.background = false;
    }
  });
  it('runs maintenance once right after the first scan at boot', async () => {
    const s = ctx.app.get(SchedulerService);
    const order: string[] = [];
    jest.spyOn(s, 'startup').mockResolvedValue();
    jest.spyOn(ctx.app.get(WatcherService), 'start').mockResolvedValue();
    jest.spyOn(s, 'scanAll').mockImplementation(async () => { order.push('scan'); });
    jest.spyOn(s, 'maintenance').mockImplementation(async () => { order.push('maintenance'); });
    ctx.config.background = true;
    try {
      await s.onApplicationBootstrap();
      await s.initialRun;
      expect(order).toEqual(['scan', 'maintenance']);
    } finally {
      await s.initialRun;
      s.onModuleDestroy();
      ctx.config.background = false;
    }
  });

  it('one failing maintenance step does not skip the others', async () => {
    const user = await createTestUser(ctx);
    const bob = await createTestUser(ctx, 'bob');
    const fail = (name: string) => () => Promise.reject(new Error(`${name} broken`));
    const trim = jest.spyOn(ctx.app.get(JournalService), 'trim').mockImplementation(fail('trim'));
    const steps = [
      jest.spyOn(ctx.app.get(ItemStore), 'purgeTombstones').mockImplementation(fail('tombstones')),
      jest.spyOn(ctx.app.get(TrashService), 'expire').mockImplementation(fail('trash')),
      jest.spyOn(ctx.app.get(VersionsService), 'prune').mockImplementation(fail('versions')),
      jest.spyOn(ctx.app.get(TusService), 'expire').mockImplementation(fail('uploads')),
      jest.spyOn(ctx.app.get(DerivativesGc), 'run').mockImplementation(fail('derivatives')),
    ];
    const old = new Date(Date.now() - 40 * 24 * 3600 * 1000);
    await ctx.prisma.session.create({ data: { userId: user.id, tokenHash: 'old', expiresAt: old } });
    await ctx.prisma.operation.create({ data: { userId: user.id, kind: 'delete', status: 'done', finishedAt: old } });
    const error = jest.spyOn(Logger.prototype, 'error').mockImplementation(() => undefined);
    await ctx.app.get(SchedulerService).maintenance();
    expect(trim.mock.calls.map(([id]) => id).sort()).toEqual([user.id, bob.id].sort());
    for (const s of steps) expect(s).toHaveBeenCalledTimes(1);
    expect(await ctx.prisma.session.count()).toBe(0);
    expect(await ctx.prisma.operation.count()).toBe(0);
    const logged = error.mock.calls.map(([m]) => String(m)).join('\n');
    for (const name of ['trim', 'tombstones', 'trash', 'versions', 'uploads', 'derivatives']) expect(logged).toContain(`${name} broken`);
  });

  it('maintenance expires old trash entries', async () => {
    const user = await createTestUser(ctx);
    const files = ctx.app.get(FilesService);
    for (const name of ['old.txt', 'young.txt']) await files.remove(personalSpace(ctx, user), (await files.upload(personalSpace(ctx, user), null, name, Readable.from([Buffer.from('x')]), {})).id);
    await files.pendingTrash();
    const old = await ctx.prisma.trashEntry.findFirstOrThrow({ where: { name: 'old.txt' } });
    await ctx.prisma.trashEntry.update({ where: { id: old.id }, data: { expiresAt: new Date(Date.now() - 1000) } });
    await ctx.app.get(SchedulerService).maintenance();
    expect((await ctx.prisma.trashEntry.findMany()).map((e) => e.name)).toEqual(['young.txt']);
    expect(existsSync(old.storePath)).toBe(false);
  });

  it('maintenance purges sessions expired or revoked more than 30 days ago', async () => {
    const user = await createTestUser(ctx);
    const day = 24 * 3600 * 1000;
    const mk = (tokenHash: string, expiresAt: Date, revokedAt: Date | null = null) =>
      ctx.prisma.session.create({ data: { userId: user.id, tokenHash, expiresAt, revokedAt } });
    await mk('live', new Date(Date.now() + 10 * day));
    await mk('recently-expired', new Date(Date.now() - 5 * day));
    await mk('recently-revoked', new Date(Date.now() + 10 * day), new Date(Date.now() - 5 * day));
    await mk('old-expired', new Date(Date.now() - 31 * day));
    await mk('old-revoked', new Date(Date.now() - 1 * day), new Date(Date.now() - 31 * day));
    await ctx.app.get(SchedulerService).maintenance();
    const left = (await ctx.prisma.session.findMany()).map((x) => x.tokenHash).sort();
    expect(left).toEqual(['live', 'recently-expired', 'recently-revoked']);
  });

  it('scanAll discovers new team/storage folders first and scans every available space', async () => {
    const user = await createTestUser(ctx);
    await writeFile(path.join(ctx.config.dataRoot, user.username, 'p.txt'), 'x');
    await mkdir(path.join(ctx.config.teamsRoot, 'Familie'));
    await writeFile(path.join(ctx.config.teamsRoot, 'Familie', 't.txt'), 'x');
    await mkdir(path.join(ctx.config.storageRoot, 'NAS'));
    await writeFile(path.join(ctx.config.storageRoot, 'NAS', 'n.txt'), 'x');
    const gone = await createTestSpace(ctx, 'Weg', 'external', { status: 'missing' });
    await rm(gone.rootPath, { recursive: true });
    const discover = jest.spyOn(ctx.app.get(DiscoveryService), 'discover');
    const fullScan = jest.spyOn(ctx.app.get(IndexerService), 'fullScan');
    const s = ctx.app.get(SchedulerService);
    await s.scanAll();
    expect(fullScan.mock.calls.map(([sp]) => sp.id)).not.toContain(gone.id);
    expect(fullScan).toHaveBeenCalledTimes(3);
    expect(discover).toHaveBeenCalledTimes(1);
    const rows = await ctx.prisma.item.findMany({ include: { space: true }, orderBy: { name: 'asc' } });
    expect(rows.map((r) => [r.space.kind, r.space.name, r.path])).toEqual([
      ['external', 'NAS', 'n.txt'], ['personal', user.username, 'p.txt'], ['team', 'Familie', 't.txt'],
    ]);
    expect(s.lastFullScanAt).toBeInstanceOf(Date);
  });

  it('a partial scan does not count as a completed one', async () => {
    const user = await createTestUser(ctx);
    await mkdir(path.join(ctx.config.dataRoot, user.username, 'a'));
    const s = ctx.app.get(SchedulerService);
    const indexer = ctx.app.get(IndexerService) as unknown as { listDisk(abs: string): Promise<unknown> };
    const orig = indexer.listDisk.bind(indexer);
    const spy = jest.spyOn(indexer, 'listDisk').mockImplementation((abs) =>
      path.basename(abs) === 'a' ? Promise.reject(Object.assign(new Error('EIO'), { code: 'EIO' })) : orig(abs));
    await s.scanAll();
    expect(s.lastFullScanAt).toBeNull();
    spy.mockRestore();
    await s.scanAll();
    expect(s.lastFullScanAt).toBeInstanceOf(Date);
  });

  it('startup discovers spaces and cleans temp leftovers in team and storage roots', async () => {
    await mkdir(path.join(ctx.config.teamsRoot, 'Familie'));
    await writeFile(path.join(ctx.config.teamsRoot, 'Familie', '.synclet-tmp-00000000000dead0'), 'x');
    await writeFile(path.join(ctx.config.teamsRoot, 'Familie', 'keep.txt'), 'x');
    const s = ctx.app.get(SchedulerService);
    await s.startup();
    expect(await ctx.prisma.space.count({ where: { kind: 'team' } })).toBe(1);
    expect(await readdir(path.join(ctx.config.teamsRoot, 'Familie'))).toEqual(['keep.txt']);
  });

  it('boot cleans only the top level of team/external roots; the deep sweep runs later, sparing newer temps', async () => {
    const nas = await createTestSpace(ctx, 'NAS', 'external');
    const team = await createTestSpace(ctx, 'Familie');
    await mkdir(path.join(nas.rootPath, 'a', 'b'), { recursive: true });
    await writeFile(path.join(nas.rootPath, '.synclet-tmp-0000000000007090'), 'x');
    await writeFile(path.join(nas.rootPath, 'a', 'b', '.synclet-tmp-0000000000deeb00'), 'x');
    await mkdir(path.join(team.rootPath, 'd'));
    await writeFile(path.join(team.rootPath, 'd', '.synclet-tmp-0000000000deeb00'), 'x');
    const s = ctx.app.get(SchedulerService);
    expect(await s.startupCleanup()).toBe(1);
    expect(await readdir(nas.rootPath)).toEqual(['a']);
    expect(await readdir(path.join(nas.rootPath, 'a', 'b'))).toEqual(['.synclet-tmp-0000000000deeb00']);
    expect(await readdir(path.join(team.rootPath, 'd'))).toEqual(['.synclet-tmp-0000000000deeb00']);

    // Background sweep after listen: only leftovers from before the boot, never an in-flight temp.
    await new Promise((r) => setTimeout(r, 30));
    const bootAt = new Date();
    await new Promise((r) => setTimeout(r, 30));
    await writeFile(path.join(nas.rootPath, 'a', '.synclet-tmp-0000000000f11687'), 'x');
    expect(await s.deepCleanup(bootAt)).toBe(2);
    expect(await readdir(path.join(nas.rootPath, 'a', 'b'))).toEqual([]);
    expect(await readdir(path.join(team.rootPath, 'd'))).toEqual([]);
    expect((await readdir(path.join(nas.rootPath, 'a'))).sort()).toEqual(['.synclet-tmp-0000000000f11687', 'b']);
  });

  it('honours a per-space scan interval for periodic cycles', async () => {
    const fast = await createTestSpace(ctx, 'Schnell', 'external');
    const slow = await createTestSpace(ctx, 'Langsam', 'external');
    await ctx.prisma.space.update({ where: { id: slow.id }, data: { scanIntervalSec: 3600 } });
    const fullScan = jest.spyOn(ctx.app.get(IndexerService), 'fullScan');
    const s = ctx.app.get(SchedulerService);
    await s.scanAll({ dueOnly: true });
    expect(fullScan.mock.calls.map(([sp]) => sp.id).sort()).toEqual([fast.id, slow.id].sort());
    fullScan.mockClear();
    // One global interval later: the space with its own 1 h interval is not due yet.
    jest.spyOn(Date, 'now').mockReturnValue(Date.now() + ctx.config.scanIntervalSec * 1000 + 1000);
    await s.scanAll({ dueOnly: true });
    expect(fullScan.mock.calls.map(([sp]) => sp.id)).toEqual([fast.id]);
    // A forced full scan (no dueOnly) scans everything.
    fullScan.mockClear();
    await s.scanAll();
    expect(fullScan.mock.calls.map(([sp]) => sp.id).sort()).toEqual([fast.id, slow.id].sort());
  });

  it('every periodic cycle retries failed moves to the trash', async () => {
    const s = ctx.app.get(SchedulerService);
    jest.spyOn(s, 'scanAll').mockResolvedValue();
    const called = new Promise<void>((resolve) => {
      jest.spyOn(ctx.app.get(TrashService), 'retryMoves').mockImplementation(async () => { resolve(); return 0; });
    });
    const inner = s as unknown as { cycleMs: number; scheduleNextScan(): void };
    inner.cycleMs = 5;
    inner.scheduleNextScan();
    try {
      await called;
    } finally {
      s.onModuleDestroy();
    }
  });
});
