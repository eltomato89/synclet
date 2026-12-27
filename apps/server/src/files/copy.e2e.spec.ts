import { writeFileSync } from 'node:fs';
import { mkdir, mkdtemp, readdir, readFile, rename, rm, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createTestApp, createTestSpace, createTestUser, personalSpace, TestContext } from '../../test/context';
import { SyncError } from '../common/sync-error';
import type { IndexSpace, IndexUser } from '../common/types';
import { IndexerService } from '../indexer/indexer.service';
import { JournalService } from '../journal/journal.service';
import { FilesService } from './files.service';
import { Readable } from 'node:stream';

describe('FilesService.copy', () => {
  let ctx: TestContext; let files: FilesService; let alice: IndexUser; let home: IndexSpace; let team: IndexSpace;
  const body = (s: string) => Readable.from([Buffer.from(s)]);
  const live = (spaceId: string) => ctx.prisma.item.findMany({ where: { spaceId, deletedAt: null }, orderBy: { path: 'asc' } });

  beforeEach(async () => {
    ctx = await createTestApp();
    files = ctx.app.get(FilesService);
    alice = await createTestUser(ctx, 'alice');
    home = personalSpace(ctx, alice);
    team = await createTestSpace(ctx, 'Familie');
  });
  afterEach(async () => { await ctx.close(); });

  async function tree() {
    const docs = await files.createFolder(home, null, 'Docs');
    const sub = await files.createFolder(home, docs.id, 'Sub');
    const a = await files.upload(home, docs.id, 'a.txt', body('aaa'), {});
    await files.upload(home, sub.id, 'b.txt', body('bb'), {});
    return { docs, sub, a };
  }

  it('copies a folder tree within a space: new ids, same content, hashes and mtimes, journal upserts', async () => {
    const { docs, a } = await tree();
    const target = await files.createFolder(home, null, 'Target');
    const cursor = await ctx.app.get(JournalService).currentCursor(home.id);
    const copy = await files.copy(home, home, docs.id, target.id, { onConflict: 'fail' });
    expect(copy).toMatchObject({ name: 'Docs', path: 'Target/Docs', parentId: target.id, type: 'folder' });
    expect(copy.id).not.toBe(docs.id);
    const rows = (await live(home.id)).filter((r) => r.path.startsWith('Target/Docs'));
    expect(rows.map((r) => r.path)).toEqual(['Target/Docs', 'Target/Docs/Sub', 'Target/Docs/Sub/b.txt', 'Target/Docs/a.txt']);
    const copiedA = rows.find((r) => r.path === 'Target/Docs/a.txt')!;
    expect(copiedA.contentHash).toBe(a.contentHash);
    expect(copiedA.mtime.getTime()).toBe(a.mtime.getTime());
    expect(await readFile(path.join(home.rootPath, 'Target/Docs/Sub/b.txt'), 'utf8')).toBe('bb');
    // Source untouched.
    expect(await readFile(path.join(home.rootPath, 'Docs/a.txt'), 'utf8')).toBe('aaa');
    const page = await ctx.app.get(JournalService).changesSince(home.id, cursor, 100);
    expect(new Set(page.entries.map((e) => e.itemId))).toEqual(new Set(rows.map((r) => r.id)));
    // No temp leftovers; the indexer sees no difference.
    expect((await readdir(home.rootPath)).filter((n) => n.startsWith('.synclet'))).toEqual([]);
    const before = await live(home.id);
    await ctx.app.get(IndexerService).fullScan(home);
    expect((await live(home.id)).map((r) => [r.id, r.path])).toEqual(before.map((r) => [r.id, r.path]));
  });

  it('a source edited on the host and not indexed yet: the copy never carries the hash of the old content', async () => {
    const { docs, sub, a } = await tree();
    await writeFile(path.join(home.rootPath, 'Docs/a.txt'), 'xyz'); // same size
    await utimes(path.join(home.rootPath, 'Docs/a.txt'), new Date(), new Date(a.mtime.getTime() + 5000));
    const target = await files.createFolder(home, null, 'Target');
    await files.copy(home, home, docs.id, target.id, { onConflict: 'fail' });
    const rows = await live(home.id);
    expect(await readFile(path.join(home.rootPath, 'Target/Docs/a.txt'), 'utf8')).toBe('xyz');
    expect(rows.find((r) => r.path === 'Target/Docs/a.txt')!.contentHash).toBeNull();
    // Unchanged files keep theirs.
    const b = (await ctx.prisma.item.findFirstOrThrow({ where: { parentId: sub.id } })).contentHash;
    expect(b).not.toBeNull();
    expect(rows.find((r) => r.path === 'Target/Docs/Sub/b.txt')!.contentHash).toBe(b);
  });

  it('refuses a source below a folder that was swapped for a symlink, and copies nothing', async () => {
    const { docs, sub, a } = await tree();
    const outside = await mkdtemp(path.join(os.tmpdir(), 'synclet-outside-'));
    try {
      await writeFile(path.join(outside, 'a.txt'), 'outside');
      await mkdir(path.join(outside, 'Sub'));
      await writeFile(path.join(outside, 'Sub', 'b.txt'), 'outside');
      await rename(path.join(home.rootPath, 'Docs'), path.join(home.rootPath, '.synclet-tmp-aside'));
      await symlink(outside, path.join(home.rootPath, 'Docs'));
      const onProgress = jest.fn();
      for (const id of [a.id, sub.id, docs.id]) {
        await expect(files.copy(home, team, id, null, { onConflict: 'fail', onProgress })).rejects.toMatchObject({ code: 'not_found' });
      }
      expect(onProgress).not.toHaveBeenCalled(); // refused before any byte was read
      expect(await readdir(team.rootPath)).toEqual([]);
      expect(await live(team.id)).toEqual([]);
    } finally {
      await rm(outside, { recursive: true, force: true });
    }
  });

  it('refuses a target folder that was swapped for a symlink, and writes nothing there', async () => {
    const { a } = await tree();
    const target = await files.createFolder(team, null, 'Target');
    await rename(path.join(team.rootPath, 'Target'), path.join(team.rootPath, '.synclet-tmp-aside'));
    const outside = path.join(ctx.config.dataRoot, 'bob');
    await mkdir(outside);
    await symlink(outside, path.join(team.rootPath, 'Target'));
    await expect(files.copy(home, team, a.id, target.id, { onConflict: 'fail' })).rejects.toMatchObject({ code: 'not_found' });
    expect(await readdir(outside)).toEqual([]);
    expect((await readdir(team.rootPath)).sort()).toEqual(['.synclet-tmp-aside', 'Target']); // no temp copy left
    expect((await live(team.id)).map((r) => r.path)).toEqual(['Target']);
  });

  it('copies into another space (rows in the target space, stats refreshed)', async () => {
    const { docs } = await tree();
    const copy = await files.copy(home, team, docs.id, null, { onConflict: 'fail' });
    expect(copy).toMatchObject({ spaceId: team.id, path: 'Docs', parentId: null });
    const rows = await live(team.id);
    expect(rows).toHaveLength(4);
    for (const r of rows) {
      const st = await stat(path.join(team.rootPath, r.path), { bigint: true });
      expect([r.ino, r.dev]).toEqual([st.ino, st.dev]);
    }
    expect(await live(home.id)).toHaveLength(4);
  });

  it('copies a tree of 300 files into another space in one publish', async () => {
    const big = await files.createFolder(home, null, 'Big');
    for (let d = 0; d < 3; d++) await mkdir(path.join(home.rootPath, 'Big', `d${d}`, 'inner'), { recursive: true });
    for (let i = 0; i < 300; i++) {
      writeFileSync(path.join(home.rootPath, 'Big', `d${i % 3}`, i % 2 ? 'inner' : '', `f${i}.txt`), `file ${i}`);
    }
    await ctx.app.get(IndexerService).fullScan(home);
    const source = (await live(home.id)).filter((r) => r.path.startsWith('Big'));
    expect(source).toHaveLength(1 + 6 + 300);
    const copy = await files.copy(home, team, big.id, null, { onConflict: 'fail' });
    expect(copy).toMatchObject({ spaceId: team.id, path: 'Big', parentId: null, type: 'folder' });
    const rows = await live(team.id);
    expect(rows.map((r) => r.path)).toEqual(source.map((r) => r.path));
    const byId = new Map(rows.map((r) => [r.id, r]));
    for (const r of rows) {
      if (r.id !== copy.id) expect(byId.get(r.parentId!)?.path).toBe(path.posix.dirname(r.path));
      const st = await stat(path.join(team.rootPath, r.path), { bigint: true });
      expect([r.ino, r.dev, r.type === 'file' ? r.size : 0n]).toEqual([st.ino, st.dev, st.isDirectory() ? 0n : st.size]);
    }
    const before = rows.map((r) => [r.id, r.path, r.size, r.ino]);
    await ctx.app.get(IndexerService).fullScan(team);
    expect((await live(team.id)).map((r) => [r.id, r.path, r.size, r.ino])).toEqual(before);
  });

  it('name conflict: fail reports the existing item, rename picks "Name (2)"', async () => {
    const { a } = await tree();
    const docs2 = await files.createFolder(home, null, 'Other');
    const existing = await files.upload(home, docs2.id, 'a.txt', body('x'), {});
    await expect(files.copy(home, home, a.id, docs2.id, { onConflict: 'fail' }))
      .rejects.toMatchObject({ code: 'name_conflict', itemRow: expect.objectContaining({ id: existing.id }) });
    const copy = await files.copy(home, home, a.id, docs2.id, { onConflict: 'rename' });
    expect(copy.name).toBe('a (2).txt');
    // Copy into the same folder.
    const same = await files.copy(home, home, a.id, a.parentId, { onConflict: 'rename' });
    expect(same.name).toBe('a (2).txt');
    expect(same.parentId).toBe(a.parentId);
  });

  it('reports progress in bytes', async () => {
    const { docs } = await tree();
    let bytes = 0;
    await files.copy(home, team, docs.id, null, { onConflict: 'fail', onProgress: (n) => { bytes += n; } });
    expect(bytes).toBe(5);
  });

  it('a source changed during the copy fails with 409 and leaves nothing behind', async () => {
    const { docs } = await tree();
    const p = files.copy(home, team, docs.id, null, {
      onConflict: 'fail',
      onProgress: () => { writeFileSync(path.join(home.rootPath, 'Docs/new.txt'), 'n'); },
    });
    await expect(p).rejects.toMatchObject({ code: 'conflict', status: 409 });
    expect(await live(team.id)).toEqual([]);
    expect(await readdir(team.rootPath)).toEqual([]);
  });

  it('an aborted copy throws AbortError and removes the temp tree', async () => {
    const { docs } = await tree();
    const ctl = new AbortController();
    await expect(files.copy(home, team, docs.id, null, { onConflict: 'fail', signal: ctl.signal, onProgress: () => ctl.abort() }))
      .rejects.toMatchObject({ name: 'AbortError' });
    expect(await readdir(team.rootPath)).toEqual([]);
  });

  it('the indexer never adopts a copy temp tree', async () => {
    await mkdir(path.join(team.rootPath, '.synclet-tmp-0123abcd', 'Docs'), { recursive: true });
    await writeFile(path.join(team.rootPath, '.synclet-tmp-0123abcd', 'Docs', 'x.txt'), 'x');
    await ctx.app.get(IndexerService).fullScan(team);
    expect(await live(team.id)).toEqual([]);
  });

  it('missing source or target folder is not_found', async () => {
    const { docs } = await tree();
    await expect(files.copy(home, home, '00000000-0000-4000-8000-000000000000', null, { onConflict: 'fail' })).rejects.toBeInstanceOf(SyncError);
    await expect(files.copy(home, home, docs.id, '00000000-0000-4000-8000-000000000000', { onConflict: 'fail' })).rejects.toMatchObject({ code: 'not_found' });
  });
  it('publishes only once the temp tree is complete; a failure before that leaves no temp tree and no rows', async () => {
    const { docs } = await tree();
    const target = await files.createFolder(home, null, 'Target');
    let seen: string[] = [];
    files.moveOps.afterCopy = async () => {
      const tmp = (await readdir(home.rootPath)).find((n) => n.startsWith('.synclet-tmp-'))!;
      seen = [...(await readdir(path.join(home.rootPath, tmp))), ...(await readdir(path.join(home.rootPath, tmp, 'Sub')))].sort();
    };
    await files.copy(home, home, docs.id, target.id, { onConflict: 'fail' });
    expect(seen).toEqual(['Sub', 'a.txt', 'b.txt']);
    const before = (await live(home.id)).length;
    files.moveOps.afterCopy = async () => { throw new Error('boom'); };
    await expect(files.copy(home, home, docs.id, null, { onConflict: 'rename' })).rejects.toThrow('boom');
    expect((await readdir(home.rootPath)).filter((n) => n.startsWith('.synclet-tmp-'))).toEqual([]);
    expect((await live(home.id)).length).toBe(before);
  });

  it('replaces an item inside the copied folder: its content is part of the copy', async () => {
    const { docs, sub } = await tree();
    const old = await files.createFolder(home, sub.id, 'Docs');
    await files.upload(home, old.id, 'old.txt', body('old'), {});
    const copy = await files.copy(home, home, docs.id, sub.id, { onConflict: 'fail', replace: { itemId: old.id, by: alice.id } });
    await files.pendingTrash();
    expect((await ctx.prisma.trashEntry.findMany()).map((t) => t.itemId)).toEqual([old.id]);
    const paths = (await live(home.id)).map((r) => r.path);
    expect(paths).toContain('Docs/Sub/Docs/Sub/Docs/old.txt');
    expect(paths).not.toContain('Docs/Sub/Docs/old.txt');
    expect((await live(home.id)).filter((r) => r.parentId === copy.id).map((r) => r.name).sort()).toEqual(['Sub', 'a.txt']);
  });

  it('never replaces a folder that contains the source', async () => {
    const { docs, sub } = await tree();
    const inner = await files.createFolder(home, sub.id, 'Docs');
    await expect(files.copy(home, home, inner.id, null, { onConflict: 'fail', replace: { itemId: docs.id, by: alice.id } })).rejects.toMatchObject({ code: 'name_conflict' });
    expect(await ctx.prisma.trashEntry.count()).toBe(0);
    expect((await readdir(home.rootPath)).sort()).toEqual(['Docs']);
  });
});
