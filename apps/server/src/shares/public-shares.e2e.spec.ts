import type { ShareLinkWire } from '@synclet/shared';
import { mkdir, rename, symlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { Readable } from 'node:stream';
import * as yauzl from 'yauzl';
import { createTestApp, createTestSpace, createTestUser, personalSpace, TestContext } from '../../test/context';
import { skipForEnvironment } from '../../test/skip';
import { AuthService } from '../auth/auth.service';
import { RateLimiter } from '../auth/rate-limit';
import { DerivedStore } from '../derivatives/derived-store';
import { FilesService } from '../files/files.service';
import { IndexerService } from '../indexer/indexer.service';
import { ShareRateLimits, unlockCookieName } from './share-auth';
import { ShareQuotas } from './share-quotas';

type Res = Awaited<ReturnType<TestContext['app']['inject']>>;

/** Entry names and file contents of a ZIP. */
function unzip(buf: Buffer): Promise<Map<string, string>> {
  return new Promise((resolve, reject) => {
    yauzl.fromBuffer(buf, { lazyEntries: true }, (err, zip) => {
      if (err || !zip) return reject(err);
      const out = new Map<string, string>();
      zip.on('error', reject);
      zip.on('end', () => resolve(out));
      zip.on('entry', (entry: yauzl.Entry) => {
        if (entry.fileName.endsWith('/')) {
          out.set(entry.fileName, '');
          zip.readEntry();
          return;
        }
        zip.openReadStream(entry, (e, stream) => {
          if (e || !stream) return reject(e);
          const chunks: Buffer[] = [];
          stream.on('data', (c: Buffer) => chunks.push(c));
          stream.on('end', () => { out.set(entry.fileName, Buffer.concat(chunks).toString()); zip.readEntry(); });
        });
      });
      zip.readEntry();
    });
  });
}

describe('Share links', () => {
  let ctx: TestContext; let token: string; let userId: string;
  const api = (method: string, url: string, opts: { payload?: unknown; body?: string } = {}) =>
    ctx.app.inject({
      method: method as 'GET', url: `/api${url}`,
      headers: { authorization: `Bearer ${token}`, ...(opts.body !== undefined ? { 'content-type': 'application/octet-stream' } : {}) },
      ...(opts.body !== undefined ? { body: opts.body } : opts.payload !== undefined ? { payload: opts.payload as object } : {}),
    });
  const pub = (method: string, url: string, opts: { payload?: unknown; body?: string; cookies?: Record<string, string>; ip?: string; headers?: Record<string, string> } = {}) =>
    ctx.app.inject({
      method: method as 'GET', url: `/api/public/shares/${url}`,
      remoteAddress: opts.ip ?? '203.0.113.1',
      headers: { ...(opts.body !== undefined ? { 'content-type': 'application/octet-stream' } : {}), ...opts.headers },
      cookies: opts.cookies,
      ...(opts.body !== undefined ? { body: opts.body } : opts.payload !== undefined ? { payload: opts.payload as object } : {}),
    });
  const upload = async (parentId: string, name: string, body: string) => (await api('POST', `/sync/v1/items/upload?parentId=${parentId}&name=${encodeURIComponent(name)}`, { body })).json();
  const folder = async (parentId: string, name: string) => (await api('POST', '/sync/v1/items', { payload: { parentId, type: 'folder', name } })).json();
  const share = async (itemId: string, extra: Record<string, unknown> = {}): Promise<ShareLinkWire & { token: string }> => {
    const res = await api('POST', '/shares', { payload: { itemId, ...extra } });
    expect(res.statusCode).toBe(201);
    const wire = res.json() as ShareLinkWire;
    return { ...wire, token: wire.url.split('/s/')[1] };
  };
  const cookieOf = (res: Res) => {
    const c = res.cookies.find((x) => x.name.startsWith('synclet_share_'));
    return c ? { [c.name]: c.value } : undefined;
  };
  const userRoot = () => path.join(ctx.config.dataRoot, 'jens');

  beforeEach(async () => {
    ctx = await createTestApp();
    const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens Owner', password: 'correct horse battery' } });
    token = res.json().accessToken; userId = res.json().user.id;
  });
  afterEach(async () => { await ctx.close(); });

  /** P/A (shared) with a.txt, sub/x.txt, empty/; outside: P/B/secret.txt, P/Ax/f.txt, top.txt. */
  async function tree() {
    const P = await folder('root', 'P');
    const A = await folder(P.id, 'A');
    const sub = await folder(A.id, 'sub');
    const empty = await folder(A.id, 'empty');
    const a = await upload(A.id, 'a.txt', 'alpha');
    const x = await upload(sub.id, 'x.txt', 'inside x');
    const B = await folder(P.id, 'B');
    const secret = await upload(B.id, 'secret.txt', 'secret');
    const bx = await upload(B.id, 'x.txt', 'outside x');
    const Ax = await folder(P.id, 'Ax');
    const ax = await upload(Ax.id, 'f.txt', 'prefix sibling');
    const top = await upload('root', 'top.txt', 'top');
    return { P, A, sub, empty, a, x, B, secret, bx, Ax, ax, top };
  }

  describe('in team spaces', () => {
    const as = (t: string, method: string, url: string, payload?: unknown) =>
      ctx.app.inject({ method: method as 'GET', url: `/api${url}`, headers: { authorization: `Bearer ${t}` }, ...(payload !== undefined ? { payload: payload as object } : {}) });
    const tokenOf = async (id: string) => ctx.app.get(AuthService).signAccess(await ctx.prisma.user.findUniqueOrThrow({ where: { id } }));

    it('create needs write; the link stops working (404) once its creator loses write in the space, and works again after', async () => {
      const team = await createTestSpace(ctx, 'Team');
      const alice = await createTestUser(ctx, 'alice');
      const carol = await createTestUser(ctx, 'carol');
      await ctx.prisma.spaceMember.createMany({ data: [
        { spaceId: team.id, userId: alice.id, role: 'write' },
        { spaceId: team.id, userId: carol.id, role: 'read' },
        { spaceId: team.id, userId: userId, role: 'write' },
      ] });
      const aliceT = await tokenOf(alice.id); const carolT = await tokenOf(carol.id);
      const file = (await ctx.app.inject({ method: 'POST', url: `/api/sync/v1/items/upload?parentId=r_${team.id}&name=f.txt`, headers: { authorization: `Bearer ${aliceT}`, 'content-type': 'application/octet-stream' }, body: 'team bytes' })).json();
      expect(file.spaceId).toBe(team.id);

      // read members cannot share (403), outsiders get 404
      const denied = await as(carolT, 'POST', '/shares', { itemId: file.id });
      expect(denied.statusCode).toBe(403);
      expect(denied.json().code).toBe('forbidden');
      const eve = await createTestUser(ctx, 'eve');
      expect((await as(await tokenOf(eve.id), 'POST', '/shares', { itemId: file.id })).statusCode).toBe(404);

      const created = await as(aliceT, 'POST', '/shares', { itemId: file.id });
      expect(created.statusCode).toBe(201);
      const link = created.json() as ShareLinkWire;
      expect(link).toMatchObject({ itemId: file.id, itemName: 'f.txt', spaceId: team.id });
      const shareToken = link.url.split('/s/')[1];
      expect((await pub('GET', shareToken)).statusCode).toBe(200);
      expect((await pub('GET', `${shareToken}/items/${file.id}/content`)).body).toBe('team bytes');

      // the owner list shows only one's own links; jens (another writer) does not see alice's
      expect((await as(aliceT, 'GET', '/shares')).json()).toEqual([expect.objectContaining({ id: link.id, spaceId: team.id })]);
      expect((await api('GET', '/shares')).json()).toEqual([]);
      // the admin list names the space
      const admin = (await api('GET', '/admin/shares')).json();
      expect(admin).toEqual([expect.objectContaining({ id: link.id, owner: { id: alice.id, username: 'alice' }, space: { id: team.id, name: 'Team', kind: 'shared' } })]);

      // alice is downgraded to read: the link is dead (404 like a revoked one)
      await ctx.prisma.spaceMember.updateMany({ where: { spaceId: team.id, userId: alice.id }, data: { role: 'read' } });
      expect((await pub('GET', shareToken)).statusCode).toBe(404);
      // and removed entirely
      await ctx.prisma.spaceMember.deleteMany({ where: { spaceId: team.id, userId: alice.id } });
      const gone = await pub('GET', shareToken);
      expect(gone.statusCode).toBe(404);
      expect(gone.json().code).toBe('not_found');
      expect((await pub('GET', `${shareToken}/items/${file.id}/content`)).statusCode).toBe(404);
      // alice can still revoke her link, but not rotate or change it
      expect((await as(aliceT, 'POST', `/shares/${link.id}/rotate`)).statusCode).toBe(404);
      // write access again: the link works again
      await ctx.prisma.spaceMember.create({ data: { spaceId: team.id, userId: alice.id, role: 'write' } });
      expect((await pub('GET', shareToken)).statusCode).toBe(200);
      expect((await as(aliceT, 'DELETE', `/shares/${link.id}`)).statusCode).toBe(204);
      expect((await pub('GET', shareToken)).statusCode).toBe(404);
    });

    it('a share in a missing space answers 404', async () => {
      const team = await createTestSpace(ctx, 'Team');
      await ctx.prisma.spaceMember.create({ data: { spaceId: team.id, userId: userId, role: 'write' } });
      const f = await upload(`r_${team.id}`, 'f.txt', 'x');
      const s = await share(f.id);
      expect((await pub('GET', s.token)).statusCode).toBe(200);
      await ctx.prisma.space.update({ where: { id: team.id }, data: { status: 'missing' } });
      expect((await pub('GET', s.token)).statusCode).toBe(404);
    });
  });

  describe('owner API', () => {
    it('creates, lists, patches, rotates and revokes', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      expect(s).toMatchObject({ itemId: t.A.id, itemName: 'A', itemType: 'folder', hasPassword: false, allowDownload: true, allowUpload: false, revokedAt: null, hits: 0, expiresAt: null });
      expect(s.url).toMatch(/^\/s\/[A-Za-z0-9_-]{43}$/);
      // The token is stored only as hash + ciphertext.
      const row = await ctx.prisma.shareLink.findUniqueOrThrow({ where: { id: s.id } });
      expect(row.tokenHash).not.toContain(s.token);
      expect(row.tokenEnc).not.toContain(s.token);
      expect(row.tokenEnc.split('.')).toHaveLength(3);

      const s2 = await share(t.a.id, { password: 'pw', expiresAt: new Date(Date.now() + 3600_000).toISOString(), allowDownload: false });
      expect(s2).toMatchObject({ itemType: 'file', hasPassword: true, allowDownload: false });
      expect((await api('GET', '/shares')).json().map((x: ShareLinkWire) => x.id)).toEqual([s2.id, s.id]);
      const byItem = (await api('GET', `/shares?itemId=${t.A.id}`)).json();
      expect(byItem).toEqual([expect.objectContaining({ id: s.id, url: s.url })]); // same link can be copied again

      const p = await api('PATCH', `/shares/${s.id}`, { payload: { password: 'secret', allowUpload: true, expiresAt: null } });
      expect(p.json()).toMatchObject({ hasPassword: true, allowUpload: true, url: s.url });
      expect((await api('PATCH', `/shares/${s.id}`, { payload: { password: null } })).json().hasPassword).toBe(false);
      expect((await api('PATCH', `/shares/${s2.id}`, { payload: { allowUpload: true } })).json().code).toBe('invalid_request');
      expect((await api('PATCH', `/shares/${s.id}`, { payload: { expiresAt: '2000-01-01T00:00:00Z' } })).statusCode).toBe(400);
      expect((await api('PATCH', `/shares/${s.id}`, { payload: { bogus: 1 } })).statusCode).toBe(400);

      const r = await api('POST', `/shares/${s.id}/rotate`);
      expect(r.statusCode).toBe(200);
      const rotated = r.json() as ShareLinkWire;
      expect(rotated.url).not.toBe(s.url);
      expect((await pub('GET', s.token)).statusCode).toBe(404);
      expect((await pub('GET', rotated.url.split('/s/')[1])).statusCode).toBe(200);

      expect((await api('DELETE', `/shares/${s.id}`)).statusCode).toBe(204);
      expect((await pub('GET', rotated.url.split('/s/')[1])).json().code).toBe('not_found');
      expect((await api('GET', '/shares')).json().map((x: ShareLinkWire) => x.id)).toEqual([s2.id]);
      expect((await api('PATCH', `/shares/${s.id}`, { payload: { allowDownload: false } })).statusCode).toBe(404);
      expect((await api('POST', `/shares/${s.id}/rotate`)).statusCode).toBe(404);
    });

    it('lists shares of trashed items with itemTrashed (revocable); restoring re-activates the link', async () => {
      const t = await tree();
      const sA = await share(t.A.id);
      const sx = await share(t.x.id);
      const sTop = await share(t.top.id);
      const gone = await share(t.secret.id);
      expect(sA.itemTrashed).toBe(false);
      expect((await api('DELETE', `/sync/v1/items/${t.A.id}`)).statusCode).toBe(204);
      expect((await api('DELETE', `/sync/v1/items/${t.B.id}`)).statusCode).toBe(204);
      await ctx.app.get(FilesService).pendingTrash();
      // B is deleted for good: its share disappears from the list.
      const trashB = (await api('GET', '/trash')).json().find((e: { name: string }) => e.name === 'B');
      expect((await api('DELETE', `/trash/${trashB.id}`)).statusCode).toBe(204);

      const list = (await api('GET', '/shares')).json() as ShareLinkWire[];
      expect(list.map((x) => [x.id, x.itemTrashed])).toEqual([[sTop.id, false], [sx.id, true], [sA.id, true]]);
      expect(list.find((x) => x.id === sA.id)).toMatchObject({ itemId: t.A.id, itemName: 'A', itemType: 'folder', url: sA.url });
      expect(list.find((x) => x.id === sx.id)).toMatchObject({ itemId: t.x.id, itemName: 'x.txt', itemType: 'file' });
      expect(list.some((x) => x.id === gone.id)).toBe(false);
      expect((await api('GET', `/shares?itemId=${t.A.id}`)).json()).toEqual([expect.objectContaining({ id: sA.id, itemTrashed: true })]);
      // Public routes stay 404 while the item is in the trash.
      expect((await pub('GET', sA.token)).statusCode).toBe(404);
      expect((await pub('GET', sx.token)).statusCode).toBe(404);

      expect((await api('DELETE', `/shares/${sx.id}`)).statusCode).toBe(204);
      const entryA = (await api('GET', '/trash')).json().find((e: { name: string }) => e.name === 'A');
      expect((await api('POST', `/trash/${entryA.id}/restore`)).statusCode).toBe(200);
      expect((await pub('GET', sA.token)).statusCode).toBe(200); // re-activated by the restore
      expect((await pub('GET', sx.token)).statusCode).toBe(404); // revoked while trashed
      const after = (await api('GET', '/shares')).json() as ShareLinkWire[];
      expect(after.map((x) => [x.id, x.itemTrashed])).toEqual([[sTop.id, false], [sA.id, false]]);
    });

    it('rejects foreign, missing and invalid items; shares of other users are invisible', async () => {
      const t = await tree();
      expect((await api('POST', '/shares', { payload: { itemId: 'root' } })).statusCode).toBe(400);
      expect((await api('POST', '/shares', { payload: { itemId: 'd_3f2b8c1e-1d2a-4c3b-9a8b-0123456789ab' } })).statusCode).toBe(404);
      expect((await api('POST', '/shares', { payload: { itemId: t.a.id, allowUpload: true } })).statusCode).toBe(400);
      const bob = await createTestUser(ctx, 'bob');
      const bobFile = await ctx.app.get(FilesService).upload(personalSpace(ctx, bob), null, 'b.txt', Readable.from([Buffer.from('bob')]), {});
      expect((await api('POST', '/shares', { payload: { itemId: `f_${bobFile.id}` } })).statusCode).toBe(404);
      const bobShare = await ctx.prisma.shareLink.create({ data: { ownerId: bob.id, spaceId: bob.id, itemId: bobFile.id, tokenHash: 'x', tokenEnc: 'y' } });
      expect((await api('GET', '/shares')).json()).toEqual([]);
      expect((await api('PATCH', `/shares/${bobShare.id}`, { payload: { allowDownload: false } })).statusCode).toBe(404);
      expect((await api('DELETE', `/shares/${bobShare.id}`)).statusCode).toBe(404);
      expect((await api('DELETE', '/shares/not-a-uuid')).statusCode).toBe(404);
      expect((await ctx.app.inject({ method: 'GET', url: '/api/shares' })).statusCode).toBe(401);
    });
  });

  describe('public API', () => {
    it('info for file and folder shares; hits count info requests', async () => {
      const t = await tree();
      const f = await share(t.a.id);
      expect((await pub('GET', f.token)).json()).toEqual({
        id: t.a.id, name: 'a.txt', type: 'file', size: 5, mime: 'text/plain', ownerDisplayName: 'Jens Owner',
        allowDownload: true, allowUpload: false, expiresAt: null,
      });
      const d = await share(t.A.id, { allowUpload: true });
      const info = await pub('GET', d.token);
      expect(info.json()).toMatchObject({ id: t.A.id, name: 'A', type: 'folder', size: 'alpha'.length + 'inside x'.length, mime: null, allowUpload: true });
      expect(info.headers['x-robots-tag']).toContain('noindex');
      expect(info.headers['cache-control']).toBe('private, no-store');
      await pub('GET', d.token);
      await pub('GET', `${d.token}/items`);
      expect((await api('GET', `/shares?itemId=${t.A.id}`)).json()[0].hits).toBe(2);
    });

    it('unknown and malformed tokens 404, revoked 404, expired 410, trashed item 404', async () => {
      const t = await tree();
      expect((await pub('GET', 'A'.repeat(43))).json().code).toBe('not_found');
      expect((await pub('GET', 'short')).statusCode).toBe(404);
      expect((await pub('GET', `${'A'.repeat(43)}/items`)).statusCode).toBe(404);
      const s = await share(t.A.id);
      await ctx.prisma.shareLink.update({ where: { id: s.id }, data: { expiresAt: new Date(Date.now() - 1000) } });
      expect((await pub('GET', s.token)).json().code).toBe('share_expired');
      expect((await pub('GET', s.token)).statusCode).toBe(410);
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`)).statusCode).toBe(410);
      await ctx.prisma.shareLink.update({ where: { id: s.id }, data: { expiresAt: null, revokedAt: new Date() } });
      expect((await pub('GET', s.token)).statusCode).toBe(404);
      const s2 = await share(t.sub.id);
      await api('DELETE', `/sync/v1/items/${t.sub.id}`);
      expect((await pub('GET', s2.token)).statusCode).toBe(404);
    });

    it('password flow: 401 until unlocked; the cookie is bound to its share and password', async () => {
      const t = await tree();
      const s = await share(t.A.id, { password: 'open sesame' });
      const other = await share(t.B.id, { password: 'open sesame' });
      expect((await pub('GET', s.token)).json().code).toBe('share_password_required');
      expect((await pub('GET', `${s.token}/items`)).statusCode).toBe(401);
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`)).statusCode).toBe(401);
      const wrong = await pub('POST', `${s.token}/unlock`, { payload: { password: 'nope' } });
      expect(wrong.statusCode).toBe(401);
      expect(cookieOf(wrong)).toBeUndefined();
      const ok = await pub('POST', `${s.token}/unlock`, { payload: { password: 'open sesame' } });
      expect(ok.statusCode).toBe(204);
      const c = ok.cookies.find((x) => x.name === unlockCookieName(s.id))!;
      expect(c).toMatchObject({ path: `/api/public/shares/${s.token}`, httpOnly: true, sameSite: 'Lax', maxAge: 12 * 3600 });
      const cookies = cookieOf(ok)!;
      expect((await pub('GET', s.token, { cookies })).statusCode).toBe(200);
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`, { cookies })).body).toBe('alpha');
      // Share A's unlock presented for share B (under B's cookie name): rejected.
      expect((await pub('GET', other.token, { cookies: { [unlockCookieName(other.id)]: c.value } })).statusCode).toBe(401);
      expect((await pub('GET', other.token, { cookies })).statusCode).toBe(401);
      // Garbage cookie.
      expect((await pub('GET', s.token, { cookies: { [unlockCookieName(s.id)]: 'x.y.z' } })).statusCode).toBe(401);
      // Changing the password invalidates earlier unlocks.
      await api('PATCH', `/shares/${s.id}`, { payload: { password: 'new password' } });
      expect((await pub('GET', s.token, { cookies })).statusCode).toBe(401);
    });

    it('rate limits password checks and requests per IP', async () => {
      const t = await tree();
      const s = await share(t.A.id, { password: 'pw' });
      for (let i = 0; i < 5; i++) expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'bad' } })).statusCode).toBe(401);
      const limited = await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' } });
      expect(limited.statusCode).toBe(429);
      expect(limited.json().code).toBe('rate_limited');
      expect(Number(limited.headers['retry-after'])).toBeGreaterThan(0);
      // Another client is not affected.
      expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' }, ip: '198.51.100.7' })).statusCode).toBe(204);

      ctx.app.get(ShareRateLimits).requests = new RateLimiter({ capacity: 3, refillPerSec: 0.001 });
      for (let i = 0; i < 3; i++) expect((await pub('GET', 'A'.repeat(43), { ip: '192.0.2.9' })).statusCode).toBe(404);
      expect((await pub('GET', s.token, { ip: '192.0.2.9' })).statusCode).toBe(429);
    });

    it('limits password guesses per share across clients and per IPv6 /64', async () => {
      const t = await tree();
      const s = await share(t.A.id, { password: 'pw' });
      // Same /64: one bucket; IPv4-mapped IPv6 counts as the IPv4 address.
      for (let i = 0; i < 5; i++) {
        expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'bad' }, ip: `2001:db8:1:2::${i + 1}` })).statusCode).toBe(401);
      }
      expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' }, ip: '2001:db8:1:2:ffff::9' })).statusCode).toBe(429);
      expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' }, ip: '2001:db8:1:3::1' })).statusCode).toBe(204);
      for (let i = 0; i < 5; i++) await pub('POST', `${s.token}/unlock`, { payload: { password: 'bad' }, ip: '192.0.2.50' });
      expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' }, ip: '::ffff:192.0.2.50' })).statusCode).toBe(429);

      // Per share: fresh addresses do not get fresh guesses beyond the share budget.
      const s2 = await share(t.B.id, { password: 'pw2' });
      ctx.app.get(ShareRateLimits).unlockShare = new RateLimiter({ capacity: 3, refillPerSec: 0.0001 });
      for (let i = 0; i < 3; i++) {
        expect((await pub('POST', `${s2.token}/unlock`, { payload: { password: 'bad' }, ip: `198.51.100.${i + 20}` })).statusCode).toBe(401);
      }
      const limited = await pub('POST', `${s2.token}/unlock`, { payload: { password: 'pw2' }, ip: '198.51.100.99' });
      expect(limited.statusCode).toBe(429);
      expect(limited.headers['retry-after']).toBe('30');
      // Another share is unaffected; a share without password never consumes the share budget.
      expect((await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' }, ip: '198.51.100.98' })).statusCode).toBe(204);
    });

    it('a locked link and its unlock answer 404 for a trashed item or a disabled owner', async () => {
      const t = await tree();
      const s = await share(t.sub.id, { password: 'pw' });
      const s2 = await share(t.A.id, { password: 'pw' });
      expect((await pub('GET', s.token)).statusCode).toBe(401);
      await api('DELETE', `/sync/v1/items/${t.sub.id}`);
      expect((await pub('GET', s.token)).statusCode).toBe(404); // no password prompt that leads nowhere
      const res = await pub('POST', `${s.token}/unlock`, { payload: { password: 'pw' } });
      expect(res.statusCode).toBe(404);
      expect(cookieOf(res)).toBeUndefined();
      await ctx.prisma.user.update({ where: { id: userId }, data: { disabledAt: new Date() } });
      expect((await pub('POST', `${s2.token}/unlock`, { payload: { password: 'pw' }, ip: '198.51.100.3' })).statusCode).toBe(404);
      expect((await pub('GET', s2.token)).statusCode).toBe(404);
    });

    it('browses the shared folder and its live descendants only', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const root = (await pub('GET', `${s.token}/items`)).json();
      expect(root.map((e: { name: string; type: string }) => `${e.type}:${e.name}`)).toEqual(['folder:empty', 'folder:sub', 'file:a.txt']);
      expect(root[2]).toEqual({ id: t.a.id, name: 'a.txt', type: 'file', size: 5, mime: 'text/plain', modifiedAt: t.a.modifiedAt, hasThumbnail: false });
      expect((await pub('GET', `${s.token}/items?folder=${t.sub.id}`)).json().map((e: { name: string }) => e.name)).toEqual(['x.txt']);
      expect((await pub('GET', `${s.token}/items?folder=${t.A.id}`)).statusCode).toBe(200);
      // A file share has no listing.
      const f = await share(t.a.id);
      expect((await pub('GET', `${f.token}/items`)).statusCode).toBe(400);
    });

    it('scope escape: ids outside the share, other users, parents and prefix siblings are 404', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const bob = await createTestUser(ctx, 'bob');
      const bobFile = await ctx.app.get(FilesService).upload(personalSpace(ctx, bob), null, 'b.txt', Readable.from([Buffer.from('bob')]), {});
      const outside = [t.secret.id, t.bx.id, t.ax.id, t.top.id, `f_${bobFile.id}`, bobFile.id];
      for (const id of outside) {
        expect((await pub('GET', `${s.token}/items/${id}/content`)).statusCode).toBe(404);
        expect((await pub('GET', `${s.token}/items/${id}/thumbnail`)).statusCode).toBe(404);
      }
      for (const f of [t.P.id, t.B.id, t.Ax.id, 'root', '..', '../B', t.a.id]) {
        expect((await pub('GET', `${s.token}/items?folder=${encodeURIComponent(f)}`)).statusCode).toBe(404);
        expect((await pub('GET', `${s.token}/zip?folder=${encodeURIComponent(f)}`)).statusCode).toBe(404);
      }
      expect((await pub('GET', `${s.token}/items/..%2F..%2Fetc%2Fpasswd/content`)).statusCode).toBe(404);
      // A file share serves only that file.
      const f = await share(t.a.id);
      expect((await pub('GET', `${f.token}/items/${t.a.id}/content`)).body).toBe('alpha');
      expect((await pub('GET', `${f.token}/items/${t.x.id}/content`)).statusCode).toBe(404);
      // Trashed descendants are gone.
      await api('DELETE', `/sync/v1/items/${t.x.id}`);
      expect((await pub('GET', `${s.token}/items/${t.x.id}/content`)).statusCode).toBe(404);
    });

    it('follows the shared folder when it is moved and stays scoped', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const Q = await folder('root', 'Q');
      const moved = await api('PATCH', `/sync/v1/items/${t.A.id}`, { payload: { parentId: Q.id, name: 'A2' } });
      expect(moved.statusCode).toBe(200);
      expect((await pub('GET', s.token)).json().name).toBe('A2');
      expect((await pub('GET', `${s.token}/items/${t.x.id}/content`)).body).toBe('inside x');
      expect((await pub('GET', `${s.token}/items?folder=${t.sub.id}`)).statusCode).toBe(200);
      // A sibling whose path starts with the new path is still outside.
      const sib = await folder(Q.id, 'A2x');
      const sibFile = await upload(sib.id, 'z.txt', 'z');
      expect((await pub('GET', `${s.token}/items/${sibFile.id}/content`)).statusCode).toBe(404);
      expect((await pub('GET', `${s.token}/items?folder=${Q.id}`)).statusCode).toBe(404);
      expect((await pub('GET', `${s.token}/items/${t.secret.id}/content`)).statusCode).toBe(404);
    });

    it('symlinks on disk are neither listed nor followed', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      // A symlink created on the host is never indexed, hence never listed.
      await symlink(path.join(userRoot(), 'P', 'B'), path.join(userRoot(), 'P', 'A', 'link'));
      await ctx.app.get(IndexerService).fullScan(personalSpace(ctx, { id: userId, username: 'jens' }));
      const names = (await pub('GET', `${s.token}/items`)).json().map((e: { name: string }) => e.name);
      expect(names).not.toContain('link');
      // An indexed subfolder swapped for a symlink to outside (before the indexer notices) is not served.
      await rename(path.join(userRoot(), 'P', 'A', 'sub'), path.join(userRoot(), 'P', 'sub-moved'));
      await symlink(path.join(userRoot(), 'P', 'B'), path.join(userRoot(), 'P', 'A', 'sub'));
      expect((await pub('GET', `${s.token}/items/${t.x.id}/content`)).statusCode).toBe(404);
      expect((await pub('GET', `${s.token}/items?folder=${t.sub.id}`)).statusCode).toBe(404);
      const zip = await pub('GET', `${s.token}/zip`);
      expect(zip.statusCode).toBe(200);
      const entries = await unzip(zip.rawPayload);
      expect(entries.get('sub/x.txt')).toBeUndefined();
      expect([...entries.values()]).not.toContain('outside x');
      // The same for the shared folder itself.
      await rename(path.join(userRoot(), 'P', 'A'), path.join(userRoot(), 'P', 'A-moved'));
      await symlink(path.join(userRoot(), 'P', 'B'), path.join(userRoot(), 'P', 'A'));
      expect((await pub('GET', `${s.token}/items`)).statusCode).toBe(404);
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`)).statusCode).toBe(404);
    });

    it('serves content with range, etag and sandbox headers; download=1 as attachment', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const res = await pub('GET', `${s.token}/items/${t.a.id}/content`);
      expect(res.statusCode).toBe(200);
      expect(res.body).toBe('alpha');
      expect(res.headers).toMatchObject({ etag: '"v1"', 'x-content-type-options': 'nosniff', 'accept-ranges': 'bytes', 'cache-control': 'private, no-store' });
      expect(res.headers['content-security-policy']).toContain('sandbox');
      expect(res.headers['content-disposition']).toBeUndefined();
      const part = await pub('GET', `${s.token}/items/${t.a.id}/content`, { headers: { range: 'bytes=1-2' } });
      expect(part.statusCode).toBe(206);
      expect(part.body).toBe('lp');
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`, { headers: { 'if-none-match': '"v1"' } })).statusCode).toBe(304);
      const dl = await pub('GET', `${s.token}/items/${t.a.id}/content?download=1`);
      expect(dl.headers['content-disposition']).toContain("filename*=UTF-8''a.txt");
      expect((await pub('GET', `${s.token}/items/${t.sub.id}/content`)).statusCode).toBe(404); // folders have no content
    });

    it('allowDownload=false blocks downloads and zip but keeps inline previews of images', async () => {
      const t = await tree();
      const png = await upload(t.A.id, 'pic.png', 'not really a png');
      const bin = await upload(t.A.id, 'data.bin', 'raw');
      const s = await share(t.A.id, { allowDownload: false });
      expect((await pub('GET', `${s.token}/items/${png.id}/content?download=1`)).statusCode).toBe(403);
      const inline = await pub('GET', `${s.token}/items/${png.id}/content`);
      expect(inline.statusCode).toBe(200);
      expect(inline.headers['content-type']).toBe('image/png');
      expect(inline.headers['content-security-policy']).toContain('sandbox');
      expect((await pub('GET', `${s.token}/items/${t.a.id}/content`)).statusCode).toBe(200); // text preview
      expect((await pub('GET', `${s.token}/items/${bin.id}/content`)).statusCode).toBe(403);
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(403);
      expect((await pub('GET', s.token)).json().allowDownload).toBe(false);
    });

    it('allowDownload=false shows text, markdown and code as plain text; nothing the browser would run or download', async () => {
      const t = await tree();
      const s = await share(t.A.id, { allowDownload: false });
      const get = async (name: string, body: string) => pub('GET', `${s.token}/items/${(await upload(t.A.id, name, body)).id}/content`);
      // Several of these have a type browsers download (application/json, application/x-sh, text/csv, video/mp2t …).
      for (const name of ['c.json', 'c.xml', 'c.toml', 'c.sql', 'c.sh', 'c.php', 'c.py', 'c.go', 'c.rs', 'c.kt', 'c.swift', 'c.cs', 'c.rb', 'c.tsx', 'c.ts', 'c.js', 'c.yml', 'c.csv', 'c.md', 'c.txt', 'c.ics']) {
        const res = await get(name, `body of ${name}`);
        expect([name, res.statusCode, res.headers['content-type']]).toEqual([name, 200, 'text/plain; charset=utf-8']);
        expect(res.body).toBe(`body of ${name}`);
        expect(res.headers['x-content-type-options']).toBe('nosniff');
        expect(res.headers['content-security-policy']).toMatch(/default-src 'none'.*; sandbox$/);
        expect(res.headers['content-disposition']).toBeUndefined();
      }
      // HTML is source text, never a page; there is no viewer for XHTML and binaries.
      for (const name of ['p.html', 'p.htm']) {
        const res = await get(name, '<script>alert(1)</script>');
        expect([res.statusCode, res.headers['content-type'], res.headers['x-content-type-options']]).toEqual([200, 'text/plain; charset=utf-8', 'nosniff']);
      }
      expect((await get('p.xhtml', '<html/>')).statusCode).toBe(403);
      expect((await get('p.exe', 'MZ')).statusCode).toBe(403);
      // SVG stays an image; the sandbox without allow-scripts keeps its scripts from running.
      const svg = await get('p.svg', '<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>');
      expect([svg.statusCode, svg.headers['content-type'], svg.headers['x-content-type-options']]).toEqual([200, 'image/svg+xml', 'nosniff']);
      expect(svg.headers['content-security-policy']).toMatch(/default-src 'none'.*; sandbox$/);
      expect(svg.headers['content-disposition']).toBeUndefined();
      const json = await upload(t.A.id, 'd.json', '{}');
      expect((await pub('GET', `${s.token}/items/${json.id}/content?download=1`)).statusCode).toBe(403);
      // With downloads allowed the real type is kept.
      const open = await share(t.A.id);
      expect((await pub('GET', `${open.token}/items/${json.id}/content`)).headers['content-type']).toBe('application/json');
    });

    it('zip contains exactly the shared subtree with relative names', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const res = await pub('GET', `${s.token}/zip`);
      expect(res.statusCode).toBe(200);
      expect(res.headers['content-type']).toBe('application/zip');
      expect(res.headers['content-disposition']).toContain("filename*=UTF-8''A.zip");
      const entries = await unzip(res.rawPayload);
      expect(Object.fromEntries(entries)).toEqual({ 'a.txt': 'alpha', 'empty/': '', 'sub/': '', 'sub/x.txt': 'inside x' });
      const sub = await unzip((await pub('GET', `${s.token}/zip?folder=${t.sub.id}`)).rawPayload);
      expect(Object.fromEntries(sub)).toEqual({ 'x.txt': 'inside x' });
      // A file vanished on disk (not indexed yet) is skipped, the archive stays valid.
      await rename(path.join(userRoot(), 'P', 'A', 'a.txt'), path.join(userRoot(), 'gone.txt'));
      const after = await unzip((await pub('GET', `${s.token}/zip`)).rawPayload);
      expect([...after.keys()]).toEqual(['empty/', 'sub/', 'sub/x.txt']);
      const f = await share(t.a.id);
      expect((await pub('GET', `${f.token}/zip`)).statusCode).toBe(400);
    });

    it('zip entry names never contain backslashes or control characters', async () => {
      const t = await tree();
      const name = '..\\..\\x.bat';
      try {
        await writeFile(path.join(userRoot(), 'P', 'A', name), 'bat');
      } catch {
        return skipForEnvironment('the file system does not allow backslashes in names');
      }
      await ctx.app.get(IndexerService).fullScan(personalSpace(ctx, { id: userId, username: 'jens' }));
      const s = await share(t.A.id);
      const entries = await unzip((await pub('GET', `${s.token}/zip`)).rawPayload);
      expect(entries.get('.._.._x.bat')).toBe('bat');
      expect([...entries.keys()].some((k) => k.includes('\\'))).toBe(false);
    });

    it('caps concurrent zip streams per share and globally (503), releasing slots when done', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const other = await share(t.B.id);
      const quotas = ctx.app.get(ShareQuotas);
      quotas.zipPerShare = 1;
      quotas.zipGlobal = 2;
      // Sequential downloads release their slot.
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(200);
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(200);
      const fakeReply = { header: () => fakeReply } as never;
      const shareRow = await ctx.prisma.shareLink.findUniqueOrThrow({ where: { id: s.id } });
      const release = quotas.acquireZip(shareRow.id, fakeReply);
      const busy = await pub('GET', `${s.token}/zip`);
      expect(busy.statusCode).toBe(503);
      expect(busy.json().code).toBe('rate_limited');
      expect(busy.headers['retry-after']).toBeDefined();
      expect((await pub('GET', `${other.token}/zip`)).statusCode).toBe(200); // other share has its own slot
      const release2 = quotas.acquireZip('some-other-share', fakeReply);
      expect((await pub('GET', `${other.token}/zip`)).statusCode).toBe(503); // global cap reached
      release(); release2(); release();
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(200);
      // Denied requests (403) do not leak slots.
      await api('PATCH', `/shares/${s.id}`, { payload: { allowDownload: false } });
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(403);
      await api('PATCH', `/shares/${s.id}`, { payload: { allowDownload: true } });
      expect((await pub('GET', `${s.token}/zip`)).statusCode).toBe(200);
    });

    it('serves thumbnails produced by the worker, 404 before', async () => {
      const t = await tree();
      const img = await upload(t.A.id, 'img.jpg', 'jpeg bytes');
      const s = await share(t.A.id);
      expect((await pub('GET', `${s.token}/items/${img.id}/thumbnail`)).statusCode).toBe(404);
      const sha = (await ctx.prisma.item.findUniqueOrThrow({ where: { id: img.id.slice(2) } })).contentHash!;
      const store = new DerivedStore(ctx.config.metaRoot);
      await store.writeAtomic(store.pathFor(sha, 'thumb', 256), Buffer.from('webp-256'));
      await ctx.prisma.derivativeJob.create({ data: { sha, kind: 'thumb', status: 'done' } });
      const res = await pub('GET', `${s.token}/items/${img.id}/thumbnail?size=256`);
      expect(res.statusCode).toBe(200);
      expect(res.headers['content-type']).toBe('image/webp');
      expect(res.headers['x-content-type-options']).toBe('nosniff');
      expect(res.headers['cache-control']).toBe('private, no-store');
      expect(res.body).toBe('webp-256');
      expect((await pub('GET', `${s.token}/items/${img.id}/thumbnail?size=999`)).statusCode).toBe(400);
      const listed = (await pub('GET', `${s.token}/items`)).json().find((e: { id: string }) => e.id === img.id);
      expect(listed.hasThumbnail).toBe(true);
      // A done job whose file is missing (derived store deleted): 404 and the job is requeued.
      expect((await pub('GET', `${s.token}/items/${img.id}/thumbnail?size=1024`)).statusCode).toBe(404);
      expect(await ctx.prisma.derivativeJob.findUnique({ where: { sha_kind: { sha, kind: 'thumb' } } })).toMatchObject({ status: 'pending', attempts: 0 });
      const relisted = (await pub('GET', `${s.token}/items`)).json().find((e: { id: string }) => e.id === img.id);
      expect(relisted.hasThumbnail).toBe(false);
    });

    it('external upload lands in the shared folder or a subfolder, renames on conflict, and is journaled', async () => {
      const t = await tree();
      const s = await share(t.A.id, { allowUpload: true });
      const c0 = (await api('GET', '/sync/v1/cursor')).json().cursor;
      const up = await pub('POST', `${s.token}/upload?name=a.txt`, { body: 'from outside' });
      expect(up.statusCode).toBe(201);
      expect(up.json()).toMatchObject({ name: 'a (2).txt', type: 'file', size: 12, mime: 'text/plain', hasThumbnail: false });
      const intoSub = await pub('POST', `${s.token}/upload?folder=${t.sub.id}&name=new.txt`, { body: 'n' });
      expect(intoSub.statusCode).toBe(201);
      expect((await pub('GET', `${s.token}/items?folder=${t.sub.id}`)).json().map((e: { name: string }) => e.name)).toEqual(['new.txt', 'x.txt']);
      const changes = (await api('GET', `/sync/v1/changes?cursor=${c0}`)).json().changes;
      expect(changes).toEqual(expect.arrayContaining([
        expect.objectContaining({ op: 'upsert', item: expect.objectContaining({ name: 'a (2).txt', parentId: t.A.id }) }),
        expect.objectContaining({ op: 'upsert', item: expect.objectContaining({ name: 'new.txt', parentId: t.sub.id }) }),
      ]));
      // Outside the share, invalid names, wrong content type.
      expect((await pub('POST', `${s.token}/upload?folder=${t.B.id}&name=evil.txt`, { body: 'x' })).statusCode).toBe(404);
      expect((await pub('POST', `${s.token}/upload?name=..`, { body: 'x' })).statusCode).toBe(400);
      expect((await pub('POST', `${s.token}/upload?name=${encodeURIComponent('../evil.txt')}`, { body: 'x' })).statusCode).toBe(400);
      const json = await pub('POST', `${s.token}/upload?name=j.txt`, { payload: { a: 1 } });
      expect(json.statusCode).toBe(400);
    });

    it('upload refused unless allowed; per-IP upload limit', async () => {
      const t = await tree();
      const s = await share(t.A.id);
      const res = await pub('POST', `${s.token}/upload?name=n.txt`, { body: 'x' });
      expect(res.statusCode).toBe(403);
      expect(res.json().code).toBe('upload_not_allowed');
      const f = await share(t.a.id);
      expect((await pub('POST', `${f.token}/upload?name=n.txt`, { body: 'x' })).json().code).toBe('upload_not_allowed');

      const u = await share(t.A.id, { allowUpload: true });
      ctx.app.get(ShareRateLimits).upload = new RateLimiter({ capacity: 2, refillPerSec: 0.0001 });
      expect((await pub('POST', `${u.token}/upload?name=1.txt`, { body: '1' })).statusCode).toBe(201);
      expect((await pub('POST', `${u.token}/upload?name=2.txt`, { body: '2' })).statusCode).toBe(201);
      const limited = await pub('POST', `${u.token}/upload?name=3.txt`, { body: '3' });
      expect(limited.statusCode).toBe(429);
      expect(limited.headers['retry-after']).toBeDefined();
      expect((await pub('POST', `${u.token}/upload?name=3.txt`, { body: '3', ip: '198.51.100.8' })).statusCode).toBe(201);
    });

    it('external uploads share a daily byte budget per link (413 when used up)', async () => {
      const t = await tree();
      const s = await share(t.A.id, { allowUpload: true });
      ctx.app.get(ShareQuotas).uploadBytesPerDay = 10;
      expect((await pub('POST', `${s.token}/upload?name=one.txt`, { body: '123456' })).statusCode).toBe(201);
      const over = await pub('POST', `${s.token}/upload?name=two.txt`, { body: '123456' });
      expect(over.statusCode).toBe(413);
      expect(over.json().code).toBe('too_large');
      expect(await ctx.prisma.item.count({ where: { name: 'two.txt' } })).toBe(0);
      expect((await pub('POST', `${s.token}/upload?name=three.txt`, { body: '1234' })).statusCode).toBe(201);
      expect((await pub('POST', `${s.token}/upload?name=four.txt`, { body: '1' })).statusCode).toBe(413);
    });

    it('a shared folder created on the host is shareable after indexing', async () => {
      await mkdir(path.join(userRoot(), 'Host'), { recursive: true });
      await writeFile(path.join(userRoot(), 'Host', 'h.txt'), 'host');
      await ctx.app.get(IndexerService).fullScan(personalSpace(ctx, { id: userId, username: 'jens' }));
      const host = await ctx.prisma.item.findFirstOrThrow({ where: { name: 'Host' } });
      const s = await share(`d_${host.id}`);
      const [entry] = (await pub('GET', `${s.token}/items`)).json();
      expect((await pub('GET', `${s.token}/items/${entry.id}/content`)).body).toBe('host');
    });
  });
});
