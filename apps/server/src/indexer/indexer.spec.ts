import { Logger } from '@nestjs/common';
import { mkdir, rename, rm, symlink, utimes, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { createTestApp, createTestUser, itIfCaseSensitive, personalSpace, TestContext } from '../../test/context';
import { IndexSpace, IndexUser } from '../common/types';
import { JournalService } from '../journal/journal.service';
import { ChildRef, folderMoveHasEvidence, IndexerService } from './indexer.service';

describe('IndexerService', () => {
  let ctx: TestContext; let indexer: IndexerService; let journal: JournalService; let user: IndexUser; let space: IndexSpace; let root: string;
  beforeEach(async () => {
    ctx = await createTestApp();
    indexer = ctx.app.get(IndexerService);
    journal = ctx.app.get(JournalService);
    user = await createTestUser(ctx);
    space = personalSpace(ctx, user);
    root = path.join(ctx.config.dataRoot, user.username);
  });
  afterEach(async () => { jest.restoreAllMocks(); await ctx.close(); });

  const live = () => ctx.prisma.item.findMany({ where: { deletedAt: null }, orderBy: { path: 'asc' } });
  const byPath = async (p: string) => (await live()).find((i) => i.path === p)!;
  const changesFrom = async (cursor: string) => (await journal.changesSince(user.id, cursor, 1000)).entries;

  it('indexes a fresh tree recursively and journals every item', async () => {
    await mkdir(path.join(root, 'Docs/Sub'), { recursive: true });
    await writeFile(path.join(root, 'Docs/a.txt'), 'hello');
    await writeFile(path.join(root, 'Docs/Sub/b.txt'), 'world!');
    const stats = await indexer.fullScan(space);
    expect(stats).toMatchObject({ created: 4 });
    expect((await live()).map((i) => [i.path, i.type, Number(i.size)])).toEqual([
      ['Docs', 'folder', 0], ['Docs/Sub', 'folder', 0], ['Docs/Sub/b.txt', 'file', 6], ['Docs/a.txt', 'file', 5],
    ]);
    expect((await byPath('Docs/Sub/b.txt')).parentId).toBe((await byPath('Docs/Sub')).id);
    expect(await changesFrom('0')).toHaveLength(4);
  });

  it('is idempotent: a second scan journals nothing', async () => {
    await writeFile(path.join(root, 'a.txt'), 'x');
    await indexer.fullScan(space);
    const cursor = await journal.currentCursor(user.id);
    expect(await indexer.fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect(await journal.currentCursor(user.id)).toBe(cursor);
  });

  it('keeps the ID on external rename and move (inode match)', async () => {
    await mkdir(path.join(root, 'A'));
    await mkdir(path.join(root, 'B'));
    await writeFile(path.join(root, 'A/doc.txt'), 'content');
    await indexer.fullScan(space);
    const id = (await byPath('A/doc.txt')).id;
    await rename(path.join(root, 'A/doc.txt'), path.join(root, 'B/renamed.txt'));
    const stats = await indexer.fullScan(space);
    expect(stats).toMatchObject({ moved: 1, created: 0 });
    const moved = await byPath('B/renamed.txt');
    expect(moved.id).toBe(id);
    expect(moved.parentId).toBe((await byPath('B')).id);
  });

  it('keeps folder and descendant IDs when a folder is moved externally', async () => {
    await mkdir(path.join(root, 'X/Inner'), { recursive: true });
    await writeFile(path.join(root, 'X/Inner/f.txt'), 'f');
    await mkdir(path.join(root, 'Target'));
    await indexer.fullScan(space);
    const before = await live();
    await rename(path.join(root, 'X'), path.join(root, 'Target/X2'));
    await indexer.fullScan(space);
    const after = await live();
    const idOf = (rows: typeof before, p: string) => rows.find((r) => r.path === p)!.id;
    expect(idOf(after, 'Target/X2')).toBe(idOf(before, 'X'));
    expect(idOf(after, 'Target/X2/Inner')).toBe(idOf(before, 'X/Inner'));
    expect(idOf(after, 'Target/X2/Inner/f.txt')).toBe(idOf(before, 'X/Inner/f.txt'));
  });

  it('keeps the ID and bumps version on editor-style save (temp file + rename over)', async () => {
    await writeFile(path.join(root, 'note.md'), 'v1');
    await indexer.fullScan(space);
    const before = await byPath('note.md');
    await writeFile(path.join(root, 'note.md.tmp~'), 'v2 longer');
    await rename(path.join(root, 'note.md.tmp~'), path.join(root, 'note.md'));
    await indexer.reconcileDir(space, '', { recursive: false });
    const after = await byPath('note.md');
    expect(after.id).toBe(before.id);
    expect(after.version).toBe(before.version + 1);
    expect(Number(after.size)).toBe(9);
  });

  it('detects in-place content changes via size/mtime', async () => {
    await writeFile(path.join(root, 'a.txt'), 'one');
    await indexer.fullScan(space);
    await writeFile(path.join(root, 'a.txt'), 'two');
    await utimes(path.join(root, 'a.txt'), new Date(), new Date(Date.now() + 5000));
    expect(await indexer.fullScan(space)).toMatchObject({ updated: 1 });
  });

  it('tombstones deleted items and journals deletes for the subtree', async () => {
    await mkdir(path.join(root, 'D'));
    await writeFile(path.join(root, 'D/x.txt'), 'x');
    await indexer.fullScan(space);
    const cursor = await journal.currentCursor(user.id);
    await rm(path.join(root, 'D'), { recursive: true });
    expect(await indexer.fullScan(space)).toMatchObject({ deleted: 1 });
    expect(await live()).toEqual([]);
    expect(await changesFrom(cursor)).toHaveLength(2);
  });

  it('treats a type change at the same path as delete + create', async () => {
    await writeFile(path.join(root, 'thing'), 'file');
    await indexer.fullScan(space);
    const oldId = (await byPath('thing')).id;
    await rm(path.join(root, 'thing'));
    await mkdir(path.join(root, 'thing'));
    await indexer.fullScan(space);
    const now = await byPath('thing');
    expect(now.type).toBe('folder');
    expect(now.id).not.toBe(oldId);
  });

  it('skips ignored names, temp files and symlinks (Review Focus 4)', async () => {
    await writeFile(path.join(root, '.DS_Store'), 'x');
    await writeFile(path.join(root, '.synclet-tmp-abc'), 'x');
    await writeFile(path.join(root, 'keep.txt'), 'x');
    await symlink('/etc', path.join(root, 'evil'));
    await symlink(path.join(root, 'keep.txt'), path.join(root, 'link.txt'));
    await indexer.fullScan(space);
    expect((await live()).map((i) => i.path)).toEqual(['keep.txt']);
  });

  it('refuses to scan when the data root has no user folders (Review Focus 1)', async () => {
    await writeFile(path.join(root, 'a.txt'), 'x');
    await indexer.fullScan(space);
    const cursor = await journal.currentCursor(user.id);
    await rm(root, { recursive: true }); // simulates an unmounted/empty volume
    expect(await indexer.fullScan(space)).toBeNull();
    expect(await journal.currentCursor(user.id)).toBe(cursor);
    expect(await live()).toHaveLength(1);
  });

  it('reconcileDir climbs to the nearest indexed ancestor for unknown directories', async () => {
    await indexer.fullScan(space);
    await mkdir(path.join(root, 'new/deep'), { recursive: true });
    await writeFile(path.join(root, 'new/deep/f.txt'), 'x');
    await indexer.reconcileDir(space, 'new/deep', { recursive: false });
    expect((await live()).map((i) => i.path)).toEqual(['new', 'new/deep', 'new/deep/f.txt']);
  });

  it('keeps the ID on a case-only rename (also on case-insensitive file systems)', async () => {
    await writeFile(path.join(root, 'readme.txt'), 'x');
    await indexer.fullScan(space);
    const id = (await byPath('readme.txt')).id;
    await rename(path.join(root, 'readme.txt'), path.join(root, 'README.txt'));
    expect(await indexer.fullScan(space)).toMatchObject({ moved: 1, created: 0, deleted: 0 });
    expect((await live()).map((i) => [i.path, i.id])).toEqual([['README.txt', id]]);
  });

  it('pairs a move whose source directory is scanned first (tombstone resurrection)', async () => {
    await mkdir(path.join(root, 'A'));
    await mkdir(path.join(root, 'Z'));
    await writeFile(path.join(root, 'Z/f.txt'), 'payload');
    await indexer.fullScan(space);
    const id = (await byPath('Z/f.txt')).id;
    await rename(path.join(root, 'Z/f.txt'), path.join(root, 'A/f.txt'));
    await indexer.reconcileDir(space, 'Z', { recursive: false }); // source first: tombstones the row
    expect((await live()).map((i) => i.path)).toEqual(['A', 'Z']);
    await indexer.reconcileDir(space, 'A', { recursive: false }); // destination: resurrects it
    const moved = await byPath('A/f.txt');
    expect(moved.id).toBe(id);
    expect(moved.parentId).toBe((await byPath('A')).id);
  });

  it('does not pair a hard link with the still-present original', async () => {
    const { link } = await import('node:fs/promises');
    await writeFile(path.join(root, 'orig.txt'), 'x');
    await indexer.fullScan(space);
    const id = (await byPath('orig.txt')).id;
    await link(path.join(root, 'orig.txt'), path.join(root, 'hard.txt'));
    expect(await indexer.fullScan(space)).toMatchObject({ created: 1, moved: 0 });
    expect((await byPath('orig.txt')).id).toBe(id);
    expect((await byPath('hard.txt')).id).not.toBe(id);
  });

  it('indexes a flat directory with 5,000 files quickly, in several transactions', async () => {
    await mkdir(path.join(root, 'big'));
    const names = Array.from({ length: 5000 }, (_, i) => `f${String(i).padStart(5, '0')}.txt`);
    for (let i = 0; i < names.length; i += 200) {
      await Promise.all(names.slice(i, i + 200).map((n) => writeFile(path.join(root, 'big', n), n)));
    }
    const lock = jest.spyOn(journal, 'lockSpace');
    const t0 = Date.now();
    expect(await indexer.fullScan(space)).toMatchObject({ created: 5001, deleted: 0 });
    expect(Date.now() - t0).toBeLessThan(20_000);
    expect(lock.mock.calls.length).toBeGreaterThanOrEqual(4); // root, big, + 2 deferred create chunks
    expect(await ctx.prisma.item.count({ where: { deletedAt: null } })).toBe(5001);
    expect((await journal.changesSince(user.id, '0', 10_000)).entries).toHaveLength(5001);
    const cursor = await journal.currentCursor(user.id);
    expect(await indexer.fullScan(space)).toMatchObject({ created: 0, updated: 0, moved: 0, deleted: 0 });
    expect(await journal.currentCursor(user.id)).toBe(cursor);
  }, 60_000);

  it('re-validates deferred creates under the lock (files gone meanwhile are not indexed)', async () => {
    indexer.createChunk = 2;
    await mkdir(path.join(root, 'd'));
    await indexer.fullScan(space);
    for (const n of ['a', 'b', 'c', 'd', 'e']) await writeFile(path.join(root, 'd', n), n);
    let calls = 0;
    const orig = journal.lockSpace.bind(journal);
    jest.spyOn(journal, 'lockSpace').mockImplementation(async (tx, id) => {
      if (++calls === 2) await rm(path.join(root, 'd'), { recursive: true }); // after the first chunk committed
      return orig(tx, id);
    });
    const stats = await indexer.reconcileDir(space, 'd', { recursive: false });
    expect(stats.created).toBe(2);
    expect((await live()).filter((i) => i.type === 'file')).toHaveLength(2);
  });

  it('a failing directory does not abort the scan and tombstones nothing', async () => {
    for (const d of ['A', 'B', 'C']) {
      await mkdir(path.join(root, d));
      await writeFile(path.join(root, d, 'old.txt'), d);
    }
    await indexer.fullScan(space);
    for (const d of ['A', 'B', 'C']) {
      await rm(path.join(root, d, 'old.txt'));
      await writeFile(path.join(root, d, 'new.txt'), d);
    }
    type Seam = { listDisk(abs: string): Promise<unknown> };
    const orig = (indexer as unknown as Seam).listDisk.bind(indexer);
    jest.spyOn(indexer as unknown as Seam, 'listDisk').mockImplementation((abs: string) =>
      abs === path.join(root, 'B') ? Promise.reject(Object.assign(new Error('EIO: i/o error'), { code: 'EIO' })) : orig(abs));
    expect(await indexer.fullScan(space)).toMatchObject({ created: 2, deleted: 2, partial: true });
    expect((await live()).map((i) => i.path)).toEqual(['A', 'A/new.txt', 'B', 'B/old.txt', 'C', 'C/new.txt']);
  });

  it('below a directory that fails, the folders already indexed are still scanned and the scan is partial', async () => {
    await mkdir(path.join(root, 'a', 'b'), { recursive: true });
    await writeFile(path.join(root, 'a', 'b', 'old.txt'), 'x');
    expect(await indexer.fullScan(space)).toMatchObject({ created: 3, partial: false });
    await writeFile(path.join(root, 'a', 'b', 'new.txt'), 'x');
    type Seam = { listDisk(abs: string): Promise<unknown> };
    const orig = (indexer as unknown as Seam).listDisk.bind(indexer);
    const spy = jest.spyOn(indexer as unknown as Seam, 'listDisk').mockImplementation((abs: string) =>
      abs === path.join(root, 'a') ? Promise.reject(Object.assign(new Error('EIO: i/o error'), { code: 'EIO' })) : orig(abs));
    expect(await indexer.fullScan(space)).toMatchObject({ created: 1, deleted: 0, partial: true });
    expect((await live()).map((i) => i.path)).toEqual(['a', 'a/b', 'a/b/new.txt', 'a/b/old.txt']);
    spy.mockRestore();
    expect(await indexer.fullScan(space)).toMatchObject({ created: 0, partial: false });
  });

  it('records many changed files of one directory with a few statements', async () => {
    const N = 1200;
    for (let i = 0; i < N; i++) await writeFile(path.join(root, `f${i}`), 'x');
    await indexer.fullScan(space);
    await ctx.prisma.item.updateMany({ data: { contentHash: 'a'.repeat(64), officeKey: 'k' } });
    const before = await byPath('f7');
    const when = new Date('2024-05-01T10:00:00.123Z');
    for (let i = 0; i < N; i++) {
      await writeFile(path.join(root, `f${i}`), 'changed');
      await utimes(path.join(root, `f${i}`), when, (when.getTime() + 0.5) / 1000); // half a ms up: seconds as a double can land just below
    }
    const cursor = await journal.currentCursor(user.id);
    const record = jest.spyOn(journal, 'record');
    expect(await indexer.fullScan(space)).toMatchObject({ updated: N, created: 0, deleted: 0 });
    expect(record.mock.calls.length).toBeLessThan(10);
    const rows = await live();
    expect(rows).toHaveLength(N);
    expect(new Set(rows.map((r) => [r.version, r.size, r.contentHash, r.officeKey, r.mtime.toISOString()].join()))).toEqual(new Set([`2,7,,,${when.toISOString()}`]));
    expect((await byPath('f7')).updatedAt.getTime()).toBeGreaterThan(before.updatedAt.getTime());
    expect((await byPath('f7')).id).toBe(before.id);
    expect((await journal.changesSince(user.id, cursor, 5000)).entries).toHaveLength(N);
    expect(await indexer.fullScan(space)).toMatchObject({ updated: 0 });
  });

  it('refuses to empty a user root above SYNCLET_MASS_DELETE_THRESHOLD unless disabled', async () => {
    for (let i = 0; i < 26; i++) await writeFile(path.join(root, `f${i}.txt`), 'x');
    await indexer.fullScan(space);
    const cursor = await journal.currentCursor(user.id);
    for (let i = 0; i < 26; i++) await rm(path.join(root, `f${i}.txt`));
    expect(ctx.config.massDeleteThreshold).toBe(25);
    const logError = jest.spyOn(Logger.prototype, 'error').mockImplementation(() => undefined);
    expect(await indexer.fullScan(space)).toBeNull();
    expect(logError).toHaveBeenCalledWith(expect.stringContaining('set SYNCLET_MASS_DELETE_THRESHOLD=0 and restart the server (then set it back)'));
    expect(await indexer.reconcileDir(space, '', { recursive: false })).toMatchObject({ deleted: 0 });
    expect(await live()).toHaveLength(26);
    expect(await journal.currentCursor(user.id)).toBe(cursor);
    ctx.config.massDeleteThreshold = 0; // the admin confirms the deletion
    expect(await indexer.fullScan(space)).toMatchObject({ deleted: 26 });
    expect(await live()).toEqual([]);
  });

  it('allows emptying a small user root when the data root looks mounted', async () => {
    await writeFile(path.join(root, 'only.txt'), 'x');
    await indexer.fullScan(space);
    await rm(path.join(root, 'only.txt'));
    expect(await indexer.reconcileDir(space, '', { recursive: false })).toMatchObject({ deleted: 1 });
  });

  it('refuses to empty a small user root that lies on another file system than its items (volume not mounted)', async () => {
    await writeFile(path.join(root, 'a.txt'), 'x');
    await mkdir(path.join(root, 'b'));
    await indexer.fullScan(space);
    const cursor = await journal.currentCursor(user.id);
    await rm(path.join(root, 'a.txt'));
    await rm(path.join(root, 'b'), { recursive: true });
    // The volume the items were indexed on is gone; someone re-created the empty user folder below it.
    await ctx.prisma.item.updateMany({ where: { spaceId: space.id }, data: { dev: 987654321n } });
    const logError = jest.spyOn(Logger.prototype, 'error').mockImplementation(() => undefined);
    expect(await indexer.reconcileDir(space, '', { recursive: false })).toMatchObject({ deleted: 0 });
    expect(await indexer.fullScan(space)).toBeNull();
    expect(logError).toHaveBeenCalledWith(expect.stringContaining('Check the SYNCLET_DATA mount'));
    expect(await live()).toHaveLength(2);
    expect(await journal.currentCursor(user.id)).toBe(cursor);
    ctx.config.massDeleteThreshold = 0; // the admin confirms the deletion (e.g. the volume was replaced)
    expect(await indexer.fullScan(space)).toMatchObject({ deleted: 2 });
  });

  it('a user root emptied on the file system of its items is emptied, items of unknown device included', async () => {
    await writeFile(path.join(root, 'a.txt'), 'x');
    await writeFile(path.join(root, 'b.txt'), 'x');
    await indexer.fullScan(space);
    await ctx.prisma.item.updateMany({ where: { spaceId: space.id, name: 'b.txt' }, data: { dev: null } });
    await rm(path.join(root, 'a.txt'));
    await rm(path.join(root, 'b.txt'));
    expect(await indexer.fullScan(space)).toMatchObject({ deleted: 2 });
  });

  it('folder inode-reuse guard requires shared children or two empty folders', () => {
    const T = new Date('2026-01-01T00:00:00Z');
    const r = (dev: number, ino: number, o: Partial<ChildRef> = {}): ChildRef => ({ dev: BigInt(dev), ino: BigInt(ino), type: 'file', size: 1n, mtime: T, ...o });
    expect(folderMoveHasEvidence([], [])).toBe(true);
    expect(folderMoveHasEvidence([], [r(1, 5)])).toBe(false);
    expect(folderMoveHasEvidence([r(1, 5)], [])).toBe(false);
    expect(folderMoveHasEvidence([r(1, 5), r(1, 6)], [r(1, 7), r(1, 6)])).toBe(true);
    expect(folderMoveHasEvidence([r(1, 5)], [r(2, 5)])).toBe(false); // same ino, other device
    expect(folderMoveHasEvidence([{ ...r(1, 5), dev: null, ino: null }], [r(1, 5)])).toBe(false);
    // A reused child inode is no evidence either: the child must pass the file guard (size + mtime) itself.
    expect(folderMoveHasEvidence([r(1, 5)], [r(1, 5, { size: 2n })])).toBe(false);
    expect(folderMoveHasEvidence([r(1, 5)], [r(1, 5, { mtime: new Date(T.getTime() + 1) })])).toBe(false);
    expect(folderMoveHasEvidence([r(1, 5)], [r(1, 5, { type: 'folder', size: 0n })])).toBe(false);
    expect(folderMoveHasEvidence([r(1, 5, { type: 'folder', size: 0n })], [r(1, 5, { type: 'folder', size: 0n, mtime: new Date() })])).toBe(true);
  });

  it('does not pair a folder whose inode matches but whose content is entirely different', async () => {
    await mkdir(path.join(root, 'X'));
    await writeFile(path.join(root, 'X/child.txt'), 'c');
    await indexer.fullScan(space);
    const oldId = (await byPath('X')).id;
    // Same directory inode, no shared child: indistinguishable from `rm -rf X; mkdir Y` with inode reuse.
    // Linux reuses the freed inode of child.txt for other.txt, so the child inode matches as well.
    await rm(path.join(root, 'X/child.txt'));
    await writeFile(path.join(root, 'X/other.txt'), 'other content');
    await rename(path.join(root, 'X'), path.join(root, 'Y'));
    await indexer.fullScan(space);
    expect((await byPath('Y')).id).not.toBe(oldId);
    expect((await live()).map((i) => i.path)).toEqual(['Y', 'Y/other.txt']);
  });

  itIfCaseSensitive('indexes case variants as separate items', async () => {
    await writeFile(path.join(root, 'a.txt'), '1');
    await writeFile(path.join(root, 'A.txt'), '2');
    await indexer.fullScan(space);
    expect((await live()).map((i) => i.name).sort()).toEqual(['A.txt', 'a.txt']);
  });
});
