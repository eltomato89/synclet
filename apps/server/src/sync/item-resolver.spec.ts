import { createTestApp, createTestSpace, createTestUser, TestContext } from '../../test/context';
import { SyncError } from '../common/sync-error';
import { ItemResolver } from './item-resolver';
import { spaceRootId, toSyncId } from './sync-ids';

describe('ItemResolver.resolveItems', () => {
  let ctx: TestContext;
  beforeEach(async () => { ctx = await createTestApp(); });
  afterEach(async () => { await ctx.close(); });

  it.each(['read', 'write'] as const)('gives the same item or error per id as resolve(), in the given order (%s)', async (need) => {
    const resolver = ctx.app.get(ItemResolver);
    const alice = await createTestUser(ctx, 'alice');
    const bob = await createTestUser(ctx, 'bob');
    const writable = await createTestSpace(ctx, 'Writable');
    const readable = await createTestSpace(ctx, 'Readable');
    const readOnlyDisk = await createTestSpace(ctx, 'NAS', 'external', { readOnly: true });
    const missing = await createTestSpace(ctx, 'Missing', 'team', { status: 'missing' });
    const foreign = await createTestSpace(ctx, 'Foreign');
    const removed = await createTestSpace(ctx, 'Removed');
    await ctx.prisma.space.update({ where: { id: removed.id }, data: { status: 'ignored' } });
    for (const [s, role] of [[writable, 'write'], [readable, 'read'], [readOnlyDisk, 'write'], [missing, 'write'], [removed, 'write']] as const) {
      await ctx.prisma.spaceMember.create({ data: { spaceId: s.id, userId: alice.id, role } });
    }
    const mk = async (spaceId: string, name: string, extra: { type?: 'file' | 'folder'; deletedAt?: Date } = {}) =>
      toSyncId(await ctx.prisma.item.create({ data: { spaceId, type: 'file', name, nameKey: name, path: name, mtime: new Date(), ...extra } }));
    const mine = await mk(alice.id, 'a');
    const folder = await mk(alice.id, 'd', { type: 'folder' });
    const ids = [
      await mk(writable.id, 'w'), mine, await mk(foreign.id, 'f'), await mk(readable.id, 'r'), folder,
      await mk(bob.id, 'b'), await mk(alice.id, 'gone', { deletedAt: new Date() }), await mk(readOnlyDisk.id, 'n'),
      await mk(missing.id, 'm'), await mk(removed.id, 'x'), mine, ` ${mine} `,
      `f_${folder.slice(2)}`, `d_${mine.slice(2)}`, `f_${mine.slice(2).toUpperCase()}`, 'f_00000000-0000-4000-8000-000000000000',
      '', 'nonsense', 'f_1', spaceRootId(foreign.id), spaceRootId(missing.id), spaceRootId(alice.id),
      'root', spaceRootId(writable.id), mine,
    ];
    const show = (r: unknown) => (r instanceof SyncError ? { code: r.code, status: r.status } : r);
    const single = [];
    for (const id of ids) {
      single.push(show(await resolver.resolve(alice, id, need).then((r) => (r.item ? r : new SyncError('invalid_request')), (e) => e)));
    }
    expect((await resolver.resolveItems(alice, ids, need)).map(show)).toEqual(single);
    const codes = single.map((r) => (r as { code?: string }).code ?? 'ok');
    const role = need === 'write' ? 'forbidden' : 'ok';
    expect(codes).toEqual([
      'ok', 'ok', 'not_found', role, 'ok',
      'not_found', 'not_found', role,
      'space_unavailable', 'not_found', 'ok', 'ok',
      'not_found', 'not_found', 'invalid_request', 'not_found',
      'invalid_request', 'invalid_request', 'invalid_request', 'not_found', 'space_unavailable', 'not_found',
      'invalid_request', 'invalid_request', 'ok',
    ]);
  });
});
