import { mkdir, readdir, readFile, rename, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { createTestApp, createTestSpace, createTestUser, personalSpace, TestContext } from '../../test/context';
import type { IndexSpace, IndexUser } from '../common/types';
import { AuthService } from '../auth/auth.service';
import { IndexerService } from '../indexer/indexer.service';
import { ItemStore } from '../journal/item-store';
import { FilesService } from './files.service';
import * as fsOps from './fs-ops';

const exists = (p: string) => stat(p).then(() => true, () => false);

describe('moving items between spaces (PATCH parentId in another space)', () => {
  let ctx: TestContext; let alice: IndexUser; let token: string; let team: IndexSpace;
  const api = (method: string, url: string, opts: { payload?: unknown; body?: string; as?: string; headers?: Record<string, string> } = {}) =>
    ctx.app.inject({
      method: method as 'GET', url: `/api/sync/v1${url}`,
      headers: { authorization: `Bearer ${opts.as ?? token}`, ...(opts.body !== undefined ? { 'content-type': 'application/octet-stream' } : {}), ...opts.headers },
      ...(opts.body !== undefined ? { body: opts.body } : opts.payload !== undefined ? { payload: opts.payload as object } : {}),
    });
  const tokenOf = async (u: IndexUser) => ctx.app.get(AuthService).signAccess(await ctx.prisma.user.findUniqueOrThrow({ where: { id: u.id } }));
  const home = () => path.join(ctx.config.dataRoot, 'alice');

  beforeEach(async () => {
    ctx = await createTestApp({ versions: true });
    alice = await createTestUser(ctx, 'alice');
    token = await tokenOf(alice);
    team = await createTestSpace(ctx, 'Familie');
    await ctx.prisma.spaceMember.create({ data: { spaceId: team.id, userId: alice.id, role: 'write' } });
  });
  afterEach(async () => { await ctx.close(); });

  it('personal → team and back keeps the id; disk, rows and both journals follow', async () => {
    const folder = (await api('POST', '/items', { payload: { parentId: 'root', type: 'folder', name: 'Docs' } })).json();
    const child = (await api('POST', `/items/upload?parentId=${folder.id}&name=a.txt`, { body: 'aaa' })).json();
    const p0 = (await api('GET', '/cursor')).json().cursor;
    const t0 = (await api('GET', `/cursor?space=${team.id}`)).json().cursor;

    const moved = await api('PATCH', `/items/${folder.id}`, { payload: { parentId: `r_${team.id}` } });
    expect(moved.statusCode).toBe(200);
    expect(moved.json()).toMatchObject({ id: folder.id, parentId: `r_${team.id}`, spaceId: team.id, name: 'Docs' });
    expect(await exists(path.join(home(), 'Docs'))).toBe(false);
    expect(await readFile(path.join(team.rootPath, 'Docs', 'a.txt'), 'utf8')).toBe('aaa');
    const rows = await ctx.prisma.item.findMany({ where: { id: { in: [folder.id.slice(2), child.id.slice(2)] } } });
    expect(rows.map((r) => [r.spaceId, r.path]).sort()).toEqual([[team.id, 'Docs'], [team.id, 'Docs/a.txt']]);
    expect((await api('GET', `/items/${child.id}`)).json()).toMatchObject({ id: child.id, parentId: folder.id, spaceId: team.id });
    expect((await api('GET', `/items/${child.id}/content`)).body).toBe('aaa');

    const p = (await api('GET', `/changes?cursor=${p0}`)).json();
    expect(p.changes).toEqual(expect.arrayContaining([{ op: 'delete', id: folder.id }, { op: 'delete', id: child.id }]));
    expect(p.changes).toHaveLength(2);
    const t = (await api('GET', `/changes?space=${team.id}&cursor=${t0}`)).json();
    expect(t.changes.map((c: { op: string; item: { id: string } }) => [c.op, c.item.id]).sort()).toEqual([['upsert', child.id], ['upsert', folder.id]].sort());

    // … and back to the personal root, with a new name.
    const back = await api('PATCH', `/items/${folder.id}`, { payload: { parentId: 'root', name: 'Docs2' } });
    expect(back.statusCode).toBe(200);
    expect(back.json()).toMatchObject({ id: folder.id, parentId: 'root', spaceId: 'personal', name: 'Docs2' });
    expect(await readFile(path.join(home(), 'Docs2', 'a.txt'), 'utf8')).toBe('aaa');
    expect(await exists(path.join(team.rootPath, 'Docs'))).toBe(false);
    expect((await api('GET', `/items/r_${team.id}/children`)).json().items).toEqual([]);
  });

  it.each(['same file system', 'other file system'])('moves a folder with many files without a query per file (%s)', async (how) => {
    const files = ctx.app.get(FilesService);
    const store = ctx.app.get(ItemStore);
    await mkdir(path.join(home(), 'Big', 'Sub'), { recursive: true });
    for (let i = 0; i < 1200; i++) await writeFile(path.join(home(), 'Big', i % 2 ? 'Sub' : '', `f${i}.txt`), String(i));
    await ctx.app.get(IndexerService).fullScan(personalSpace(ctx, alice));
    const big = await ctx.prisma.item.findFirstOrThrow({ where: { path: 'Big' } });
    if (how === 'other file system') files.moveOps.moveNoReplace = async () => { throw Object.assign(new Error('EXDEV'), { code: 'EXDEV' }); };
    const siblings = jest.spyOn(store, 'sameKeySiblings');

    const moved = await api('PATCH', `/items/d_${big.id}`, { payload: { parentId: `r_${team.id}` } });
    expect(moved.statusCode).toBe(200);
    expect(siblings.mock.calls.length).toBeLessThan(5);
    const rows = await ctx.prisma.item.findMany({ where: { spaceId: team.id, deletedAt: null } });
    expect(rows).toHaveLength(1202);
    for (const r of rows) {
      const st = await fsOps.statEntry(path.join(team.rootPath, r.path));
      expect([r.ino, r.dev, r.mtime.getTime()]).toEqual([st.ino, st.dev, st.mtime.getTime()]);
    }
    expect(await ctx.prisma.fileChange.count({ where: { scopeId: team.id, op: 'upsert' } })).toBe(1202);
    expect((await api('GET', `/items/d_${big.id}`)).json()).toEqual(moved.json()); // the answer is what was stored
  });

  it('a file moved across spaces keeps its versions', async () => {
    const f = (await api('POST', '/items/upload?parentId=root&name=v.txt', { body: 'one' })).json();
    expect((await api('PUT', `/items/${f.id}/content`, { body: 'two', headers: { 'if-match': '*' } })).statusCode).toBe(200);
    expect(await ctx.prisma.fileVersion.count({ where: { itemId: f.id.slice(2), spaceId: alice.id } })).toBe(1);
    expect((await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } })).statusCode).toBe(200);
    const versions = await ctx.prisma.fileVersion.findMany({ where: { itemId: f.id.slice(2) } });
    expect(versions).toHaveLength(1);
    expect(versions[0].spaceId).toBe(team.id);
    expect(versions[0].storePath).toBe(path.join(path.resolve(ctx.config.metaRoot, 'versions'), team.id, f.id.slice(2), path.basename(versions[0].storePath)));
    expect(await readFile(versions[0].storePath, 'utf8')).toBe('one');
  });

  it('falls back to copy + remove when the spaces are on different file systems (EXDEV)', async () => {
    const files = ctx.app.get(FilesService);
    const real = files.moveOps.moveNoReplace;
    const spy = jest.fn().mockRejectedValueOnce(Object.assign(new Error('EXDEV: cross-device link'), { code: 'EXDEV' })).mockImplementation(real);
    files.moveOps.moveNoReplace = spy;
    try {
      const folder = (await api('POST', '/items', { payload: { parentId: 'root', type: 'folder', name: 'Big' } })).json();
      await api('POST', `/items/upload?parentId=${folder.id}&name=b.txt`, { body: 'bbb' });
      const res = await api('PATCH', `/items/${folder.id}`, { payload: { parentId: `r_${team.id}` } });
      expect(res.statusCode).toBe(200);
      expect(spy).toHaveBeenCalled();
      expect(await readFile(path.join(team.rootPath, 'Big', 'b.txt'), 'utf8')).toBe('bbb');
      expect(await exists(path.join(home(), 'Big'))).toBe(false);
      expect((await ctx.prisma.item.findFirstOrThrow({ where: { id: folder.id.slice(2) } })).spaceId).toBe(team.id);
    } finally {
      files.moveOps.moveNoReplace = real;
    }
  });

  it('a target space without write → 403 and nothing moves; without access → 404', async () => {
    const carol = await createTestUser(ctx, 'carol');
    const carolToken = await tokenOf(carol);
    await ctx.prisma.spaceMember.create({ data: { spaceId: team.id, userId: carol.id, role: 'read' } });
    const f = (await api('POST', '/items/upload?parentId=root&name=c.txt', { body: 'c', as: carolToken })).json();
    const res = await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` }, as: carolToken });
    expect(res.statusCode).toBe(403);
    expect(res.json().code).toBe('forbidden');
    expect(await exists(path.join(ctx.config.dataRoot, 'carol', 'c.txt'))).toBe(true);
    expect(await exists(path.join(team.rootPath, 'c.txt'))).toBe(false);
    expect((await ctx.prisma.item.findFirstOrThrow({ where: { id: f.id.slice(2) } })).spaceId).toBe(carol.id);
    const other = await createTestSpace(ctx, 'Other');
    expect((await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${other.id}` }, as: carolToken })).statusCode).toBe(404);
  });

  it('a name taken in the target → 409, nothing moves', async () => {
    await api('POST', `/items/upload?parentId=r_${team.id}&name=x.txt`, { body: 'team' });
    const f = (await api('POST', '/items/upload?parentId=root&name=x.txt', { body: 'mine' })).json();
    const res = await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } });
    expect(res.statusCode).toBe(409);
    expect(await readFile(path.join(home(), 'x.txt'), 'utf8')).toBe('mine');
    expect(await readFile(path.join(team.rootPath, 'x.txt'), 'utf8')).toBe('team');
  });

  describe('across file systems (EXDEV)', () => {
    let files: FilesService; let real: FilesService['moveOps']['moveNoReplace'];
    const exdev = () => Object.assign(new Error('EXDEV: cross-device link'), { code: 'EXDEV' });
    beforeEach(() => {
      files = ctx.app.get(FilesService);
      real = files.moveOps.moveNoReplace;
      files.moveOps.moveNoReplace = jest.fn().mockRejectedValueOnce(exdev()).mockImplementation(real);
    });
    afterEach(() => {
      files.moveOps.moveNoReplace = real;
      files.moveOps.afterCopy = undefined;
    });
    const temps = async () => [...(await readdir(team.rootPath)), ...(await readdir(home()))].filter((n) => n.startsWith('.synclet-'));

    it('a host edit that was not indexed before the move is still found by the next scan', async () => {
      const f = (await api('POST', '/items/upload?parentId=root&name=h.txt', { body: 'old' })).json();
      const abs = path.join(home(), 'h.txt');
      await writeFile(abs, 'new'); // same size
      await utimes(abs, new Date(), new Date(Date.now() + 5000));
      expect((await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } })).statusCode).toBe(200);
      await ctx.app.get(IndexerService).fullScan(team);
      const row = await ctx.prisma.item.findFirstOrThrow({ where: { id: f.id.slice(2) } });
      expect(row).toMatchObject({ spaceId: team.id, version: 2, contentHash: null });
    });

    it('the copied rows get the new inodes: the next PUT with If-Match v1 succeeds', async () => {
      const f = (await api('POST', '/items/upload?parentId=root&name=i.txt', { body: 'one' })).json();
      expect((await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } })).statusCode).toBe(200);
      const row = await ctx.prisma.item.findFirstOrThrow({ where: { id: f.id.slice(2) } });
      const st = await stat(path.join(team.rootPath, 'i.txt'), { bigint: true });
      expect([row.ino, row.dev]).toEqual([st.ino, st.dev]);
      const put = await api('PUT', `/items/${f.id}/content`, { body: 'two', headers: { 'if-match': '"v1"' } });
      expect(put.statusCode).toBe(200);
      expect(put.json().version).toBe(2);
      expect(await temps()).toEqual([]);
    });

    it('a write to the source during the copy → 409 conflict, nothing moved or lost, temp copy removed', async () => {
      const folder = (await api('POST', '/items', { payload: { parentId: 'root', type: 'folder', name: 'W' } })).json();
      const f = (await api('POST', `/items/upload?parentId=${folder.id}&name=w.txt`, { body: 'old' })).json();
      files.moveOps.afterCopy = async () => {
        expect((await api('PUT', `/items/${f.id}/content`, { body: 'newer', headers: { 'if-match': '*' } })).statusCode).toBe(200);
      };
      const res = await api('PATCH', `/items/${folder.id}`, { payload: { parentId: `r_${team.id}` } });
      expect(res.statusCode).toBe(409);
      expect(res.json()).toMatchObject({ code: 'conflict', item: { id: folder.id } });
      expect(await readFile(path.join(home(), 'W', 'w.txt'), 'utf8')).toBe('newer');
      expect(await exists(path.join(team.rootPath, 'W'))).toBe(false);
      expect((await ctx.prisma.item.findFirstOrThrow({ where: { id: folder.id.slice(2) } })).spaceId).toBe(alice.id);
      expect(await temps()).toEqual([]);
      // The client retries: now it goes through.
      files.moveOps.afterCopy = undefined;
      files.moveOps.moveNoReplace = jest.fn().mockRejectedValueOnce(exdev()).mockImplementation(real);
      expect((await api('PATCH', `/items/${folder.id}`, { payload: { parentId: `r_${team.id}` } })).statusCode).toBe(200);
      expect(await readFile(path.join(team.rootPath, 'W', 'w.txt'), 'utf8')).toBe('newer');
    });

    it('a full disk at the target → 507 insufficient_storage, source intact', async () => {
      const f = (await api('POST', '/items/upload?parentId=root&name=full.txt', { body: 'mine' })).json();
      const copy = jest.spyOn(fsOps, 'copyTree').mockImplementation(async (_src, dst) => {
        await writeFile(dst, 'mi'); // partial copy
        throw Object.assign(new Error('ENOSPC: no space left on device'), { code: 'ENOSPC' });
      });
      try {
        const res = await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } });
        expect(res.statusCode).toBe(507);
        expect(res.json().code).toBe('insufficient_storage');
      } finally {
        copy.mockRestore();
      }
      expect(await readFile(path.join(home(), 'full.txt'), 'utf8')).toBe('mine');
      expect((await ctx.prisma.item.findFirstOrThrow({ where: { id: f.id.slice(2) } })).spaceId).toBe(alice.id);
      expect(await temps()).toEqual([]);
    });

    it('a failure at publish (name taken meanwhile) → 409, source intact, temp copy removed', async () => {
      const f = (await api('POST', '/items/upload?parentId=root&name=n.txt', { body: 'mine' })).json();
      files.moveOps.afterCopy = async () => {
        expect((await api('POST', `/items/upload?parentId=r_${team.id}&name=n.txt`, { body: 'theirs' })).statusCode).toBe(201);
      };
      const res = await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } });
      expect(res.statusCode).toBe(409);
      expect(res.json().code).toBe('name_conflict');
      expect(await readFile(path.join(home(), 'n.txt'), 'utf8')).toBe('mine');
      expect(await readFile(path.join(team.rootPath, 'n.txt'), 'utf8')).toBe('theirs');
      expect(await temps()).toEqual([]);
    });
  });

  it.each([['renamed', false], ['copied across file systems', true]])('never moves out of or into a folder swapped for a symlink (%s)', async (_name, exdev) => {
    const files = ctx.app.get(FilesService);
    const real = files.moveOps.moveNoReplace;
    const outside = path.join(ctx.config.dataRoot, 'bob');
    await mkdir(outside);
    await writeFile(path.join(outside, 'a.txt'), 'secret');
    const docs = (await api('POST', '/items', { payload: { parentId: 'root', type: 'folder', name: 'Docs' } })).json();
    const a = (await api('POST', `/items/upload?parentId=${docs.id}&name=a.txt`, { body: 'mine' })).json();
    const b = (await api('POST', '/items/upload?parentId=root&name=b.txt', { body: 'mine' })).json();
    const target = (await api('POST', '/items', { payload: { parentId: `r_${team.id}`, type: 'folder', name: 'Target' } })).json();
    await rename(path.join(home(), 'Docs'), path.join(home(), '.synclet-tmp-aside'));
    await symlink(outside, path.join(home(), 'Docs'));
    await rename(path.join(team.rootPath, 'Target'), path.join(team.rootPath, '.synclet-tmp-aside'));
    await symlink(outside, path.join(team.rootPath, 'Target'));
    try {
      for (const [id, parentId] of [[a.id, `r_${team.id}`], [docs.id, `r_${team.id}`], [b.id, target.id]]) {
        if (exdev) files.moveOps.moveNoReplace = jest.fn().mockRejectedValueOnce(Object.assign(new Error('EXDEV'), { code: 'EXDEV' })).mockImplementation(real);
        const res = await api('PATCH', `/items/${id}`, { payload: { parentId } });
        expect([id, res.statusCode, res.json().code]).toEqual([id, 404, 'not_found']);
      }
    } finally {
      files.moveOps.moveNoReplace = real;
    }
    expect(await readdir(outside)).toEqual(['a.txt']);
    expect(await readFile(path.join(outside, 'a.txt'), 'utf8')).toBe('secret');
    expect(await readFile(path.join(home(), 'b.txt'), 'utf8')).toBe('mine');
    expect((await readdir(team.rootPath)).sort()).toEqual(['.synclet-tmp-aside', 'Target']);
    expect(await ctx.prisma.item.count({ where: { spaceId: team.id, deletedAt: null } })).toBe(1);
  });

  it('an existing version folder at the target is merged, nothing overwritten', async () => {
    const f = (await api('POST', '/items/upload?parentId=root&name=m.txt', { body: 'one' })).json();
    expect((await api('PUT', `/items/${f.id}/content`, { body: 'two', headers: { 'if-match': '*' } })).statusCode).toBe(200);
    const [v] = await ctx.prisma.fileVersion.findMany({ where: { itemId: f.id.slice(2) } });
    const strayDir = path.join(path.resolve(ctx.config.metaRoot, 'versions'), team.id, f.id.slice(2));
    await mkdir(strayDir, { recursive: true });
    await writeFile(path.join(strayDir, path.basename(v.storePath)), 'stray');
    expect((await api('PATCH', `/items/${f.id}`, { payload: { parentId: `r_${team.id}` } })).statusCode).toBe(200);
    const moved = await ctx.prisma.fileVersion.findUniqueOrThrow({ where: { id: v.id } });
    expect(moved.spaceId).toBe(team.id);
    expect(path.dirname(moved.storePath)).toBe(strayDir);
    expect(await readFile(moved.storePath, 'utf8')).toBe('one');
    expect(await readFile(path.join(strayDir, path.basename(v.storePath)), 'utf8')).toBe('stray');
  });
  it('a failed commit after merging versions puts them back into the source folder', async () => {
    const f = (await api('POST', '/items/upload?parentId=root&name=m.txt', { body: 'one' })).json();
    expect((await api('PUT', `/items/${f.id}/content`, { body: 'two', headers: { 'if-match': '*' } })).statusCode).toBe(200);
    const [v] = await ctx.prisma.fileVersion.findMany({ where: { itemId: f.id.slice(2) } });
    const store = path.resolve(ctx.config.metaRoot, 'versions');
    const strayDir = path.join(store, team.id, f.id.slice(2));
    await mkdir(strayDir, { recursive: true });
    await writeFile(path.join(strayDir, 'other'), 'stray');
    const prisma = ctx.prisma;
    const orig = prisma.$transaction.bind(prisma);
    const spy = jest.spyOn(prisma, '$transaction').mockImplementationOnce(((fn: (tx: unknown) => Promise<unknown>, opts: unknown) =>
      (orig as (f: unknown, o: unknown) => Promise<unknown>)(async (tx: unknown) => { await fn(tx); throw new Error('commit failed'); }, opts)) as never);
    const mine = { id: alice.id, kind: 'personal' as const, rootPath: home() };
    await expect(ctx.app.get(FilesService).update(mine, f.id.slice(2), { parentId: null, targetSpace: team })).rejects.toThrow('commit failed');
    spy.mockRestore();
    expect(await ctx.prisma.fileVersion.findUniqueOrThrow({ where: { id: v.id } })).toMatchObject({ spaceId: alice.id, storePath: v.storePath });
    expect(await readFile(v.storePath, 'utf8')).toBe('one');
    expect(await readdir(strayDir)).toEqual(['other']);
    expect(await readFile(path.join(home(), 'm.txt'), 'utf8')).toBe('two');
  });
});
