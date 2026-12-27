import { createTestApp, TestContext } from '../../test/context';
import { DevicesService } from './devices.service';
import { AuthGuard } from './auth.guard';

describe('devices', () => {
  let ctx: TestContext;
  beforeEach(async () => { ctx = await createTestApp(); });
  afterEach(async () => { await ctx.close(); });

  async function adminUser() {
    const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery' } });
    const u = res.json().user;
    return { id: u.id, username: u.username, role: 'admin' as const, deviceId: null };
  }

  it('issues syd_ tokens once, stores only a hash, and dedupes by installationId', async () => {
    const svc = ctx.app.get(DevicesService);
    const user = await adminUser();
    const a = await svc.register(user, { name: 'Mac', platform: 'macos', appVersion: '1.0', installationId: 'abc' });
    expect(a.token).toMatch(/^syd_[A-Za-z0-9_-]{43}$/);
    const row = await ctx.prisma.syncDevice.findUniqueOrThrow({ where: { id: a.device.id } });
    expect(row.tokenHash).not.toContain(a.token);
    const b = await svc.register(user, { name: 'Mac', platform: 'macos', appVersion: '1.1', installationId: 'abc' });
    const list = await svc.list(user.id);
    expect(list.map((d) => d.id)).toEqual([b.device.id]);
  });

  it('a device token cannot register further devices', async () => {
    const svc = ctx.app.get(DevicesService);
    const { token } = await svc.register(await adminUser(), { name: 'Mac', platform: 'macos', appVersion: '1.0', installationId: 'abc' });
    const res = await ctx.app.inject({ method: 'POST', url: '/api/sync/v1/devices', headers: { authorization: `Bearer ${token}` }, payload: { name: 'other', platform: 'linux', appVersion: '1' } });
    expect([res.statusCode, res.json().code]).toEqual([403, 'forbidden']);
    expect(await ctx.prisma.syncDevice.count()).toBe(1);
  });

  it('revoking a device ends the share links it created or renewed; signing it out or registering it again does not', async () => {
    const svc = ctx.app.get(DevicesService);
    const user = await adminUser();
    const web = (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'correct horse battery' } })).json().accessToken as string;
    const call = (method: 'POST' | 'DELETE', url: string, token: string, payload?: object) =>
      ctx.app.inject({ method, url: `/api${url}`, headers: { authorization: `Bearer ${token}` }, ...(payload ? { payload } : {}) });
    const folder = (await call('POST', '/sync/v1/items', web, { parentId: 'root', type: 'folder', name: 'Docs' })).json().id as string;
    const share = async (token: string) => (await call('POST', '/shares', token, { itemId: folder })).json().id as string;
    const active = async () => (await ctx.prisma.shareLink.findMany({ where: { revokedAt: null } })).map((s) => s.id).sort();
    const mac = (installationId: string) => svc.register(user, { name: 'Mac', platform: 'macos', appVersion: '1.0', installationId });

    const fromWeb = await share(web);
    const renewed = await share(web);
    const lost = await mac('lost');
    const fromLost = await share(lost.token);
    expect((await call('POST', `/shares/${renewed}/rotate`, lost.token)).statusCode).toBe(200);
    const kept = await mac('kept');
    const fromKept = await share(kept.token);
    expect(await active()).toEqual([fromWeb, renewed, fromLost, fromKept].sort());

    expect((await call('DELETE', `/sync/v1/devices/${lost.device.id}`, web)).statusCode).toBe(204);
    expect(await active()).toEqual([fromWeb, fromKept].sort());
    const again = await mac('kept'); // replaces the old registration
    const fromAgain = await share(again.token);
    expect((await call('DELETE', '/sync/v1/devices/current', again.token)).statusCode).toBe(204);
    expect(await active()).toEqual([fromWeb, fromKept, fromAgain].sort());
  });

  it('device tokens authenticate; revoked ones get device_revoked', async () => {
    const svc = ctx.app.get(DevicesService);
    const user = await adminUser();
    const { device, token } = await svc.register(user, { name: 'PC', platform: 'windows', appVersion: '1.0' });
    const me = await ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: { authorization: `Bearer ${token}` } });
    expect(me.statusCode).toBe(200);
    await svc.revoke(user.id, device.id);
    const res = await ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: { authorization: `Bearer ${token}` } });
    expect(res.statusCode).toBe(401);
    expect(res.json().code).toBe('device_revoked');
    expect(ctx.app.get(AuthGuard)).toBeDefined();
  });
});
