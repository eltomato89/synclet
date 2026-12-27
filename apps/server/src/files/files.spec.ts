import { Logger } from '@nestjs/common';
import fsp from 'node:fs/promises';
import { mkdir, readdir, readFile, rename, rm, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { PassThrough, Readable } from 'node:stream';
import { createTestApp, createTestUser, itIfCaseSensitive, personalSpace, TestContext } from '../../test/context';
import { logFsOps } from '../../test/fs-log';
import { SyncError } from '../common/sync-error';
import { IndexSpace, IndexUser } from '../common/types';
import { IndexerService } from '../indexer/indexer.service';
import { JournalService } from '../journal/journal.service';
import { trashStagingName } from '../common/names';
import { FilesService } from './files.service';

describe('FilesService', () => {
  let ctx: TestContext; let files: FilesService; let user: IndexUser; let space: IndexSpace; let root: string;
  beforeEach(async () => {
    ctx = await createTestApp();
    files = ctx.app.get(FilesService);
    user = await createTestUser(ctx);
    space = personalSpace(ctx, user);
    root = path.join(ctx.config.dataRoot, user.username);
  });
  afterEach(async () => { await ctx.close(); });

  const body = (s: string) => Readable.from([Buffer.from(s)]);
  const visible = async (dir = root) => (await readdir(dir)).sort();

  it('creates folders and files exactly as named on disk', async () => {
    const folder = await files.createFolder(space, null, 'Projekte 2026');
    const file = await files.upload(space, folder.id, 'Angebot ü.txt', body('hallo'), {});
    expect(await visible()).toEqual(['Projekte 2026']);
    expect(await readFile(path.join(root, 'Projekte 2026', 'Angebot ü.txt'), 'utf8')).toBe('hallo');
    expect(file.path).toBe('Projekte 2026/Angebot ü.txt');
    expect(file.contentHash).toMatch(/^[0-9a-f]{64}$/);
    expect(Number(file.size)).toBe(5);
  });

  it('rejects invalid names and missing parents', async () => {
    await expect(files.createFolder(space, null, 'a/b')).rejects.toMatchObject({ code: 'invalid_name' });
    await expect(files.createFolder(space, '00000000-0000-4000-8000-000000000000', 'x')).rejects.toMatchObject({ code: 'not_found' });
  });

  it('handles name conflicts case-insensitively with fail or rename', async () => {
    await files.upload(space, null, 'Report.pdf', body('1'), {});
    await expect(files.upload(space, null, 'report.PDF', body('2'), {})).rejects.toMatchObject({ code: 'name_conflict' });
    const renamed = await files.upload(space, null, 'report.PDF', body('2'), { onConflict: 'rename' });
    expect(renamed.name).toBe('report (2).PDF');
  });

  it('upload never overwrites an unindexed file on disk (Review Focus 3)', async () => {
    await writeFile(path.join(root, 'fresh.txt'), 'external');
    await expect(files.upload(space, null, 'fresh.txt', body('mine'), {})).rejects.toMatchObject({ code: 'name_conflict' });
    expect(await readFile(path.join(root, 'fresh.txt'), 'utf8')).toBe('external');
    const r = await files.upload(space, null, 'fresh.txt', body('mine'), { onConflict: 'rename' });
    expect(r.name).toBe('fresh (2).txt');
    expect(await readFile(path.join(root, 'fresh.txt'), 'utf8')).toBe('external');
  });

  it('an uploaded or replaced file is flushed together with its name in the folder', async () => {
    const dir = await files.createFolder(space, null, 'Docs');
    const abs = path.join(root, 'Docs', 'a.txt');
    const log = logFsOps();
    try {
      const f = await files.upload(space, dir.id, 'a.txt', body('one'), {});
      expect(log.slice(log.indexOf(`link ${abs}`))).toContain(`sync ${path.join(root, 'Docs')}`);
      log.length = 0;
      await files.replaceContent(space, f.id, body('two'), { ifMatchVersion: 1 });
      expect(log.slice(log.indexOf(`rename ${abs}`))).toContain(`sync ${path.join(root, 'Docs')}`);
    } finally {
      jest.restoreAllMocks();
    }
  });

  it('aborted upload leaves nothing behind (Review Focus 5)', async () => {
    const stream = new PassThrough();
    const p = files.upload(space, null, 'big.bin', stream, {});
    stream.write(Buffer.alloc(1024));
    stream.destroy(new Error('client went away'));
    await expect(p).rejects.toThrow();
    expect(await visible()).toEqual([]);
    expect(await ctx.prisma.item.count()).toBe(0);
  });

  it('replaceContent enforces If-Match and bumps the version', async () => {
    const f = await files.upload(space, null, 'a.txt', body('v1'), {});
    await expect(files.replaceContent(space, f.id, body('x'), { ifMatchVersion: 99 })).rejects.toMatchObject({ code: 'conflict' });
    const v2 = await files.replaceContent(space, f.id, body('version two'), { ifMatchVersion: f.version });
    expect(v2.version).toBe(f.version + 1);
    expect(v2.id).toBe(f.id);
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('version two');
  });

  it('replaceContent detects an unindexed external edit (Review Focus 2)', async () => {
    const f = await files.upload(space, null, 'a.txt', body('v1'), {});
    await writeFile(path.join(root, 'a.txt'), 'edited on host, longer');
    await expect(files.replaceContent(space, f.id, body('client'), { ifMatchVersion: f.version })).rejects.toMatchObject({ code: 'conflict' });
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('edited on host, longer');
  });

  it('applies modifiedAt to the file on disk', async () => {
    const when = new Date('2024-05-01T10:00:00.000Z');
    const f = await files.upload(space, null, 'dated.txt', body('x'), { modifiedAt: when });
    expect((await stat(path.join(root, 'dated.txt'))).mtime.toISOString()).toBe(when.toISOString());
    expect(f.mtime.toISOString()).toBe(when.toISOString());
  });

  it('renames and moves folders, keeping IDs and rewriting descendant paths', async () => {
    const a = await files.createFolder(space, null, 'A');
    const b = await files.createFolder(space, null, 'B');
    const f = await files.upload(space, a.id, 'x.txt', body('x'), {});
    const moved = await files.update(space, a.id, { name: 'A2', parentId: b.id });
    expect(moved.path).toBe('B/A2');
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } })).path).toBe('B/A2/x.txt');
    expect(await visible(path.join(root, 'B', 'A2'))).toEqual(['x.txt']);
    await expect(files.update(space, b.id, { parentId: moved.id })).rejects.toMatchObject({ code: 'invalid_move' });
  });

  it('rename refuses to clobber and allows case-only renames of the same item', async () => {
    await files.upload(space, null, 'one.txt', body('1'), {});
    const two = await files.upload(space, null, 'two.txt', body('2'), {});
    await expect(files.update(space, two.id, { name: 'ONE.txt' })).rejects.toMatchObject({ code: 'name_conflict' });
    const r = await files.update(space, two.id, { name: 'Two.txt' });
    expect(r.name).toBe('Two.txt');
  });

  it('update with a stale etag fails with conflict', async () => {
    const f = await files.upload(space, null, 'a.txt', body('1'), {});
    await expect(files.update(space, f.id, { name: 'b.txt' }, { ifMatchEtag: 'v42' })).rejects.toMatchObject({ code: 'conflict' });
  });

  it('remove refuses a stale ifMatchEtag and keeps the item', async () => {
    const f = await files.upload(space, null, 'r.txt', body('x'), {});
    await expect(files.remove(space, f.id, undefined, { ifMatchEtag: 'v42' })).rejects.toMatchObject({ code: 'conflict' });
    expect(await visible()).toEqual(['r.txt']);
    await files.remove(space, f.id, undefined, { ifMatchEtag: 'v1' });
    await files.pendingTrash();
    expect(await visible()).toEqual([]);
  });

  it('remove moves the subtree to /meta/trash and journals deletes', async () => {
    const a = await files.createFolder(space, null, 'A');
    await files.upload(space, a.id, 'x.txt', body('x'), {});
    const cursor = await ctx.app.get(JournalService).currentCursor(user.id);
    await files.remove(space, a.id);
    await files.pendingTrash();
    expect(await visible()).toEqual([]);
    const entry = await ctx.prisma.trashEntry.findFirstOrThrow();
    expect(entry.originalPath).toBe('A');
    expect(await readFile(path.join(entry.storePath, 'x.txt'), 'utf8')).toBe('x');
    expect(entry.storePath.startsWith(ctx.config.metaRoot)).toBe(true);
    const changes = await ctx.app.get(JournalService).changesSince(user.id, cursor, 100);
    expect(changes.entries).toHaveLength(2);
  });

  it('API writes produce no indexer echo', async () => {
    const a = await files.createFolder(space, null, 'A');
    await files.upload(space, a.id, 'x.txt', body('x'), {});
    await files.update(space, a.id, { name: 'B' });
    const journal = ctx.app.get(JournalService);
    const cursor = await journal.currentCursor(user.id);
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect(await journal.currentCursor(user.id)).toBe(cursor);
  });

  it('never leaves temp files in the user folder', async () => {
    await mkdir(path.join(root, 'sub'));
    await files.upload(space, null, 'a.txt', body('x'), {});
    expect((await visible()).filter((n) => n.startsWith('.synclet-tmp-'))).toEqual([]);
  });
  it('aborted upload before streaming starts leaves nothing behind', async () => {
    const stream = new PassThrough();
    const p = files.upload(space, null, 'early.bin', stream, {});
    stream.destroy(new Error('client went away immediately'));
    await expect(p).rejects.toThrow();
    expect(await visible()).toEqual([]);
    expect(await ctx.prisma.item.count()).toBe(0);
  });

  it('rejects uploads above maxUploadBytes without leaving anything', async () => {
    await ctx.close();
    ctx = await createTestApp({ maxUploadBytes: 4 });
    files = ctx.app.get(FilesService);
    user = await createTestUser(ctx);
    space = personalSpace(ctx, user);
    root = path.join(ctx.config.dataRoot, user.username);
    await expect(files.upload(space, null, 'big.txt', body('12345'), {})).rejects.toMatchObject({ code: 'too_large' });
    expect(await visible()).toEqual([]);
  });

  it('case-only rename changes the exact on-disk name and causes no indexer echo', async () => {
    const f = await files.upload(space, null, 'two.txt', body('2'), {});
    const d = await files.createFolder(space, null, 'docs');
    await files.update(space, f.id, { name: 'Two.txt' });
    await files.update(space, d.id, { name: 'Docs' });
    expect(await visible()).toEqual(['Docs', 'Two.txt']);
    const journal = ctx.app.get(JournalService);
    const cursor = await journal.currentCursor(user.id);
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect(await journal.currentCursor(user.id)).toBe(cursor);
  });

  itIfCaseSensitive('case-only rename never clobbers a differently-cased unindexed sibling', async () => {
    const f = await files.upload(space, null, 'two.txt', body('mine'), {});
    await writeFile(path.join(root, 'Two.txt'), 'external');
    await expect(files.update(space, f.id, { name: 'Two.txt' })).rejects.toMatchObject({ code: 'name_conflict' });
    expect(await readFile(path.join(root, 'Two.txt'), 'utf8')).toBe('external');
    expect(await readFile(path.join(root, 'two.txt'), 'utf8')).toBe('mine');
  });

  it('rename never clobbers an unindexed file on disk', async () => {
    const f = await files.upload(space, null, 'a.txt', body('mine'), {});
    await writeFile(path.join(root, 'b.txt'), 'external');
    await expect(files.update(space, f.id, { name: 'b.txt' })).rejects.toMatchObject({ code: 'name_conflict' });
    expect(await readFile(path.join(root, 'b.txt'), 'utf8')).toBe('external');
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } })).name).toBe('a.txt');
  });

  it('replaceContent does not resurrect a file deleted on the host', async () => {
    const f = await files.upload(space, null, 'a.txt', body('v1'), {});
    await rm(path.join(root, 'a.txt'));
    await expect(files.replaceContent(space, f.id, body('client'), { ifMatchVersion: f.version })).rejects.toMatchObject({ code: 'not_found' });
    expect(await visible()).toEqual([]);
  });

  it('remove of a file produces no indexer echo and the indexer is not blocked afterwards', async () => {
    const f = await files.upload(space, null, 'a.txt', body('x'), {});
    await files.remove(space, f.id);
    const journal = ctx.app.get(JournalService);
    const cursor = await journal.currentCursor(user.id);
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect(await journal.currentCursor(user.id)).toBe(cursor);
    await writeFile(path.join(root, 'a.txt'), 'new on host');
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 1 });
  });

  it('upload and createFolder fail with not_found when the parent vanished on the host', async () => {
    const d = await files.createFolder(space, null, 'gone');
    await rm(path.join(root, 'gone'), { recursive: true });
    await expect(files.upload(space, d.id, 'x.txt', body('x'), {})).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.createFolder(space, d.id, 'sub')).rejects.toMatchObject({ code: 'not_found' });
    expect(await visible()).toEqual([]);
  });

  it('openRead returns the absolute path of a live file only', async () => {
    const d = await files.createFolder(space, null, 'D');
    const f = await files.upload(space, d.id, 'x.txt', body('x'), {});
    const { abs } = await files.openRead(space, f.id);
    expect(await readFile(abs, 'utf8')).toBe('x');
    await expect(files.openRead(space, d.id)).rejects.toMatchObject({ code: 'invalid_request' });
    await files.remove(space, f.id);
    await expect(files.openRead(space, f.id)).rejects.toMatchObject({ code: 'not_found' });
  });
  it('never writes through a symlinked ancestor swapped in after indexing (Docs -> ../bob)', async () => {
    const docs = await files.createFolder(space, null, 'Docs');
    const x = await files.upload(space, docs.id, 'x.txt', body('alice'), {});
    const other = await files.upload(space, null, 'other.txt', body('o'), {});
    const bob = path.join(ctx.config.dataRoot, 'bob');
    await mkdir(bob);
    await writeFile(path.join(bob, 'x.txt'), 'bob');
    await rm(path.join(root, 'Docs'), { recursive: true });
    await symlink('../bob', path.join(root, 'Docs'));

    await expect(files.remove(space, x.id)).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.upload(space, docs.id, 'new.txt', body('n'), {})).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.createFolder(space, docs.id, 'sub')).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.update(space, x.id, { name: 'y.txt' })).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.update(space, other.id, { parentId: docs.id })).rejects.toMatchObject({ code: 'not_found' });
    await expect(files.replaceContent(space, x.id, body('evil'), { ifMatchVersion: x.version })).rejects.toMatchObject({ code: 'not_found' });

    expect(await visible(bob)).toEqual(['x.txt']);
    expect(await readFile(path.join(bob, 'x.txt'), 'utf8')).toBe('bob');
    expect(await visible()).toEqual(['Docs', 'other.txt']);
    expect(await ctx.prisma.trashEntry.count()).toBe(0);
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: x.id } })).deletedAt).toBeNull();
  });

  it('remove vacates the path inside the transaction: a concurrent ancestor rename cannot resurrect it', async () => {
    const a = await files.createFolder(space, null, 'A');
    const x = await files.upload(space, a.id, 'x.txt', body('x'), {});
    await Promise.all([files.remove(space, x.id), files.update(space, a.id, { name: 'B' })]);
    await files.pendingTrash();
    expect(await visible()).toEqual(['B']);
    expect(await visible(path.join(root, 'B'))).toEqual([]);
    const entry = await ctx.prisma.trashEntry.findFirstOrThrow();
    expect(await readFile(entry.storePath, 'utf8')).toBe('x');
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, moved: 0, deleted: 0 });
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: x.id } })).deletedAt).not.toBeNull();
  });

  it('remove of an entry already deleted on the host tombstones it without a trash entry', async () => {
    const f = await files.upload(space, null, 'a.txt', body('x'), {});
    await rm(path.join(root, 'a.txt'));
    await files.remove(space, f.id);
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } })).deletedAt).not.toBeNull();
    expect(await ctx.prisma.trashEntry.count()).toBe(0);
  });

  it('recoverStagedTrash finishes a trash move interrupted by a crash and leaves orphans alone', async () => {
    const a = await files.createFolder(space, null, 'A');
    await files.upload(space, a.id, 'x.txt', body('x'), {});
    // Simulate a crash after commit: entry staged in the user root, TrashEntry written, not moved yet.
    const trashId = '3f2c1a9e-0b1d-4c2e-9f00-123456789abc';
    const staged = path.join(root, trashStagingName(trashId));
    await rename(path.join(root, 'A'), staged);
    const storePath = path.join(ctx.config.metaRoot, 'trash', trashId, 'A');
    await ctx.prisma.trashEntry.create({
      data: { id: trashId, spaceId: user.id, itemId: a.id, type: 'folder', name: 'A', originalPath: 'A', size: 1n, storePath, manifest: [] },
    });
    const intent = path.join(ctx.config.metaRoot, 'staging', `${trashId}.json`);
    await mkdir(path.dirname(intent), { recursive: true });
    await writeFile(intent, JSON.stringify({ userId: user.id, username: user.username, itemId: a.id, originalRel: 'A', name: 'A', type: 'folder' }));
    // A staged entry with neither TrashEntry nor intent must survive untouched.
    const orphan = path.join(root, trashStagingName('00000000-0000-4000-8000-000000000001'));
    await writeFile(orphan, 'orphan');

    expect(await files.recoverStagedTrash()).toBe(1);
    expect(await readFile(path.join(storePath, 'x.txt'), 'utf8')).toBe('x');
    await expect(stat(intent)).rejects.toMatchObject({ code: 'ENOENT' });
    expect(await readdir(root)).toEqual([path.basename(orphan)]);
    expect(await visible()).toEqual([path.basename(orphan)]); // ignored by the indexer, see names.spec
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0 });
  });

  it('replaceContent detects an atomic save on the host with equal size and mtime (inode change)', async () => {
    const f = await files.upload(space, null, 'a.txt', body('v1'), {});
    await writeFile(path.join(root, 'other'), 'v2'); // same size
    await utimes(path.join(root, 'other'), f.mtime, f.mtime);
    await rename(path.join(root, 'other'), path.join(root, 'a.txt'));
    await expect(files.replaceContent(space, f.id, body('client'), { ifMatchVersion: f.version })).rejects.toMatchObject({ code: 'conflict' });
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('v2');
    // Our own replace stores the new inode, so the next write with the fresh version succeeds.
    const fresh = await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } });
    const v3 = await files.replaceContent(space, f.id, body('client'), { ifMatchVersion: fresh.version });
    await files.replaceContent(space, f.id, body('again'), { ifMatchVersion: v3.version });
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('again');
  });
  const stageWithoutCommit = async (rel: string, item: { id: string; type: string; name: string }, trashId: string) => {
    const staged = path.join(root, trashStagingName(trashId));
    const intent = path.join(ctx.config.metaRoot, 'staging', `${trashId}.json`);
    await mkdir(path.dirname(intent), { recursive: true });
    await writeFile(intent, JSON.stringify({ userId: user.id, username: user.username, itemId: item.id, originalRel: rel, name: item.name, type: item.type }));
    await rename(path.join(root, ...rel.split('/')), staged);
    return { staged, intent };
  };

  it('remove leaves no intent file behind', async () => {
    const f = await files.upload(space, null, 'a.txt', body('x'), {});
    await files.remove(space, f.id);
    await files.pendingTrash();
    expect(await readdir(path.join(ctx.config.metaRoot, 'staging'))).toEqual([]);
  });

  it('remove returns after commit and finishes the move to /meta in the background', async () => {
    const a = await files.createFolder(space, null, 'A');
    await files.upload(space, a.id, 'x.txt', body('x'), {});
    let release!: () => void;
    const gate = new Promise<void>((r) => { release = r; });
    const proto = Object.getPrototypeOf(files) as { finishTrash: (s: string, p: string) => Promise<void> };
    const orig = proto.finishTrash;
    const spy = jest.spyOn(proto, 'finishTrash').mockImplementation(async function (this: FilesService, s: string, p: string) {
      await gate;
      return orig.call(this, s, p);
    });
    try {
      await files.remove(space, a.id); // must not wait for the gate
      expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: a.id } })).deletedAt).not.toBeNull();
      const staged = (await readdir(root)).filter((n) => n.startsWith('.synclet-trash-'));
      expect(staged).toHaveLength(1);
      expect(await visible()).toEqual(staged);
      // Meanwhile the staged entry stays invisible to the indexer: no create, no journal entry.
      const journal = ctx.app.get(JournalService);
      const cursor = await journal.currentCursor(user.id);
      expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
      expect(await journal.currentCursor(user.id)).toBe(cursor);
      release();
      await files.pendingTrash();
      expect(await readdir(root)).toEqual([]);
      const entry = await ctx.prisma.trashEntry.findFirstOrThrow();
      expect(await readFile(path.join(entry.storePath, 'x.txt'), 'utf8')).toBe('x');
      expect(await readdir(path.join(ctx.config.metaRoot, 'staging'))).toEqual([]);
    } finally {
      release();
      spy.mockRestore();
    }
  });

  it('a failed background trash move is logged and left staged for recovery at the next start', async () => {
    const f = await files.upload(space, null, 'a.txt', body('x'), {});
    const proto = Object.getPrototypeOf(files) as { finishTrash: (s: string, p: string) => Promise<void> };
    const spy = jest.spyOn(proto, 'finishTrash').mockRejectedValueOnce(new Error('meta unavailable'));
    const logError = jest.spyOn(Logger.prototype, 'error').mockImplementation(() => undefined);
    await files.remove(space, f.id);
    await files.pendingTrash(); // never rejects
    expect(logError).toHaveBeenCalledWith(expect.stringContaining('left staged for recovery'));
    logError.mockRestore();
    expect((await readdir(root)).filter((n) => n.startsWith('.synclet-trash-'))).toHaveLength(1);
    expect(await readdir(path.join(ctx.config.metaRoot, 'staging'))).toHaveLength(1);
    spy.mockRestore();
    expect(await files.recoverStagedTrash()).toBe(1);
    expect(await readdir(root)).toEqual([]);
    const entry = await ctx.prisma.trashEntry.findFirstOrThrow();
    expect(await readFile(entry.storePath, 'utf8')).toBe('x');
  });

  it('recoverStagedTrash restores an entry staged by a delete that never committed', async () => {
    const a = await files.createFolder(space, null, 'A');
    const x = await files.upload(space, a.id, 'x.txt', body('x'), {});
    const { staged, intent } = await stageWithoutCommit('A/x.txt', x, '11111111-2222-4333-8444-555555555555');
    expect(await visible(path.join(root, 'A'))).toEqual([]);
    expect(await files.recoverStagedTrash()).toBe(1);
    expect(await readFile(path.join(root, 'A', 'x.txt'), 'utf8')).toBe('x');
    await expect(stat(staged)).rejects.toMatchObject({ code: 'ENOENT' });
    await expect(stat(intent)).rejects.toMatchObject({ code: 'ENOENT' });
    expect(await ctx.prisma.trashEntry.count()).toBe(0);
    expect(await ctx.app.get(IndexerService).fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: x.id } })).deletedAt).toBeNull();
  });

  it('recoverStagedTrash moves an uncommitted staged entry to the trash when its path is taken', async () => {
    const x = await files.upload(space, null, 'x.txt', body('old'), {});
    const trashId = '11111111-2222-4333-8444-666666666666';
    const { staged, intent } = await stageWithoutCommit('x.txt', x, trashId);
    await writeFile(path.join(root, 'x.txt'), 'new on host');
    expect(await files.recoverStagedTrash()).toBe(1);
    expect(await readFile(path.join(root, 'x.txt'), 'utf8')).toBe('new on host');
    const entry = await ctx.prisma.trashEntry.findUniqueOrThrow({ where: { id: trashId } });
    expect(entry).toMatchObject({ itemId: x.id, originalPath: 'x.txt', name: 'x.txt', size: 3n });
    expect(entry.storePath).toBe(path.join(ctx.config.metaRoot, 'trash', trashId, 'x.txt'));
    expect(await readFile(entry.storePath, 'utf8')).toBe('old');
    await expect(stat(staged)).rejects.toMatchObject({ code: 'ENOENT' });
    await expect(stat(intent)).rejects.toMatchObject({ code: 'ENOENT' });
    expect(await visible()).toEqual(['x.txt']);
  });
  it('remove rolls back the staging rename when the transaction fails', async () => {
    const f = await files.upload(space, null, 'a.txt', body('x'), {});
    const journal = ctx.app.get(JournalService);
    jest.spyOn(journal, 'record').mockRejectedValueOnce(new Error('db down'));
    await expect(files.remove(space, f.id)).rejects.toThrow('db down');
    expect(await readdir(root)).toEqual(['a.txt']);
    expect(await readdir(path.join(ctx.config.metaRoot, 'staging'))).toEqual([]);
    expect((await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } })).deletedAt).toBeNull();
  });

  it('remove rollback never overwrites a path the host re-created meanwhile (m1)', async () => {
    const f = await files.upload(space, null, 'a.txt', body('mine'), {});
    const journal = ctx.app.get(JournalService);
    jest.spyOn(journal, 'record').mockImplementationOnce(async () => {
      await writeFile(path.join(root, 'a.txt'), 'host');
      throw new Error('db down');
    });
    await expect(files.remove(space, f.id)).rejects.toThrow('db down');
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('host');
    const staged = (await readdir(root)).filter((n) => n.startsWith('.synclet-trash-'));
    expect(staged).toHaveLength(1);
    // Next start: the uncommitted delete cannot go back (path taken) and lands in the trash.
    expect(await files.recoverStagedTrash()).toBe(1);
    const entry = await ctx.prisma.trashEntry.findFirstOrThrow();
    expect(await readFile(entry.storePath, 'utf8')).toBe('mine');
    expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('host');
    expect(await readdir(path.join(ctx.config.metaRoot, 'staging'))).toEqual([]);
  });

  describe('full disk (507)', () => {
    afterEach(() => { jest.restoreAllMocks(); });
    const full = () => Object.assign(new Error('no space left on device'), { code: 'ENOSPC' });

    it('upload: ENOSPC on publish gives insufficient_storage and leaves no temp file, row or journal entry', async () => {
      const before = await ctx.prisma.fileChange.count();
      jest.spyOn(fsp, 'link').mockRejectedValueOnce(full());
      await expect(files.upload(space, null, 'a.txt', body('x'), {})).rejects.toMatchObject({ status: 507, code: 'insufficient_storage' });
      expect(await readdir(root)).toEqual([]);
      expect(await ctx.prisma.item.count()).toBe(0);
      expect(await ctx.prisma.fileChange.count()).toBe(before);
    });

    it('upload: ENOSPC while receiving the body gives insufficient_storage and removes the temp file', async () => {
      const stream = new PassThrough();
      const p = files.upload(space, null, 'big.bin', stream, {});
      stream.write(Buffer.alloc(16));
      stream.destroy(full());
      await expect(p).rejects.toMatchObject({ status: 507, code: 'insufficient_storage' });
      expect(await readdir(root)).toEqual([]);
      expect(await ctx.prisma.item.count()).toBe(0);
    });

    it('replace: ENOSPC on the final rename gives insufficient_storage; the file, row and journal stay unchanged', async () => {
      const f = await files.upload(space, null, 'a.txt', body('old'), {});
      const journalBefore = await ctx.prisma.fileChange.count();
      const real = fsp.rename;
      jest.spyOn(fsp, 'rename').mockImplementation(async (from, to) => {
        if (String(to) === path.join(root, 'a.txt')) throw full();
        return real(from, to);
      });
      await expect(files.replaceContent(space, f.id, body('new'), { ifMatchVersion: f.version })).rejects.toMatchObject({ status: 507, code: 'insufficient_storage' });
      jest.restoreAllMocks();
      expect(await readFile(path.join(root, 'a.txt'), 'utf8')).toBe('old');
      expect(await readdir(root)).toEqual(['a.txt']);
      expect(await ctx.prisma.item.findUniqueOrThrow({ where: { id: f.id } })).toMatchObject({ version: f.version });
      expect(await ctx.prisma.fileChange.count()).toBe(journalBefore);
    });

    it('EIO stays a plain error (500)', async () => {
      const eio = Object.assign(new Error('io error'), { code: 'EIO' });
      jest.spyOn(fsp, 'link').mockRejectedValueOnce(eio);
      const err = await files.upload(space, null, 'a.txt', body('x'), {}).catch((e) => e);
      expect(err).toBe(eio);
      expect(err).not.toBeInstanceOf(SyncError);
      expect(await readdir(root)).toEqual([]);
    });
  });
});
