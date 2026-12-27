import { createTestApp, createTestUser, TestContext } from '../../test/context';
import { IndexUser } from '../common/types';
import { ItemStore } from './item-store';
import { pathBelow } from './subtree-sql';

describe('ItemStore', () => {
  let ctx: TestContext; let store: ItemStore; let user: IndexUser;
  beforeEach(async () => { ctx = await createTestApp(); store = ctx.app.get(ItemStore); user = await createTestUser(ctx); });
  afterEach(async () => { await ctx.close(); });

  const mk = (path: string, type: 'folder' | 'file', parentId: string | null) =>
    ctx.prisma.item.create({ data: { spaceId: user.id, parentId, type, name: path.split('/').pop()!, nameKey: path.split('/').pop()!.toLowerCase(), path, mtime: new Date() } });

  it('rewrites descendant paths on folder move (unicode-safe)', async () => {
    const a = await mk('Ä 🚀', 'folder', null);
    const b = await mk('Ä 🚀/sub', 'folder', a.id);
    await mk('Ä 🚀/sub/f.txt', 'file', b.id);
    await mk('Ä 🚀 other/x', 'file', null); // same prefix without slash must not change
    await ctx.prisma.$transaction((tx) => store.rewritePrefix(tx, user.id, 'Ä 🚀', 'moved/Ä 🚀'));
    const paths = (await ctx.prisma.item.findMany({ orderBy: { path: 'asc' } })).map((i) => i.path);
    expect(paths).toEqual(['moved/Ä 🚀/sub', 'moved/Ä 🚀/sub/f.txt', 'Ä 🚀', 'Ä 🚀 other/x'].sort());
  });

  it('tombstones a subtree and hides it from live queries', async () => {
    const a = await mk('a', 'folder', null);
    await mk('a/x', 'file', a.id);
    const gone = await ctx.prisma.$transaction((tx) => store.tombstoneSubtree(tx, a));
    expect(gone).toHaveLength(2);
    expect(await ctx.prisma.$transaction((tx) => store.liveChildren(tx, user.id, null))).toEqual([]);
  });

  it('finds exactly what lies below a folder, whatever characters its name has', async () => {
    const folders = ['a', 'a_b', 'a%', '100 %', 'back\\slash', 'a\\', 'Ä 🚀', 'ÄÖ', 'äö', 'A', 'a b', 'a-b', "it's", '日本語', 'x/a%', 'e\u0301', '\u00e9'];
    const paths = folders.flatMap((f) => [f, `${f}/x`, `${f}/Ä/~z`, `${f}/ `, `${f}0`, `${f}.txt`, `${f}/🚀`, `${f} /x`, `${f}\uffff/x`]);
    paths.push('axb/x', 'aXb/x', '100 percent/x', 'a%b/x', 'backslash/x');
    await ctx.prisma.item.createMany({ data: [...new Set(paths)].map((p) => ({ spaceId: user.id, type: 'file' as const, name: p, nameKey: p, path: p, mtime: new Date() })) });
    const all = (await ctx.prisma.item.findMany()).map((i) => i.path);
    for (const f of folders) {
      const found = (await store.liveDescendants(ctx.prisma, user.id, f)).map((i) => i.path);
      expect(found.sort()).toEqual(all.filter((p) => p.startsWith(`${f}/`)).sort());
    }
  });

  it('subtree queries read only the subtree from the index, not the whole space', async () => {
    const data = Array.from({ length: 5000 }, (_, i) => ({ spaceId: user.id, type: 'file' as const, name: `f${i}`, nameKey: `f${i}`, path: `Ordner ${i % 100}/f${i}`, mtime: new Date() }));
    await ctx.prisma.item.createMany({ data });
    await ctx.prisma.$executeRaw`ANALYZE "Item"`;
    // A generic plan too: Prisma prepares its statements.
    for (const mode of ['force_custom_plan', 'force_generic_plan']) {
      const plan = await ctx.prisma.$transaction(async (tx) => {
        await tx.$executeRaw`SELECT set_config('plan_cache_mode', ${mode}, true)`;
        return tx.$queryRaw<{ 'QUERY PLAN': string }[]>`
          EXPLAIN SELECT * FROM "Item" WHERE "spaceId" = ${user.id}::uuid AND "deletedAt" IS NULL AND ${pathBelow('Ordner 7')}`;
      });
      const text = plan.map((r) => r['QUERY PLAN']).join('\n');
      expect(text).toContain('Item_subtree_idx');
      expect(text).toMatch(/Index Cond: .*path.*>=.*path.*</);
    }
  });

  it('finds siblings sharing a name key', async () => {
    const x = await mk('Doc.md', 'file', null);
    const y = await ctx.prisma.item.create({ data: { spaceId: user.id, parentId: null, type: 'file', name: 'doc.md', nameKey: 'doc.md', path: 'doc.md', mtime: new Date() } });
    const res = await ctx.prisma.$transaction((tx) => store.sameKeySiblings(tx, user.id, null, ['doc.md'], new Set([x.id])));
    expect(res.map((r) => r.id)).toEqual([y.id]);
  });
});
