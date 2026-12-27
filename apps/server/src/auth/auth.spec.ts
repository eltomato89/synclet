import { JwtService } from '@nestjs/jwt';
import { randomUUID } from 'node:crypto';
import { mkdir, readdir, stat, symlink } from 'node:fs/promises';
import path from 'node:path';
import { createTestApp, TEST_SETUP_TOKEN, TestContext } from '../../test/context';
import type { AppConfig } from '../config';
import { AuthService, PREVIEW_TOKEN_TTL_S } from './auth.service';
import { RateLimits } from './rate-limit';
import { ServerConfigService } from './server-config.service';
import { SetupToken } from './setup-token';

describe('first-run setup', () => {
  let ctx: TestContext;
  const post = (body: object) => ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery', ...body } });
  afterEach(() => ctx.close());

  it('needs the setup token', async () => {
    ctx = await createTestApp();
    for (const setupToken of ['', 'wrong', null]) {
      const res = await post({ setupToken });
      expect(res.statusCode).toBe(403);
    }
    expect(await ctx.prisma.user.count()).toBe(0);
    expect((await post({ setupToken: ` ${TEST_SETUP_TOKEN}\n` })).statusCode).toBe(201); // copied with blanks
    expect((await post({ setupToken: 'wrong' })).json().code).toBe('setup_done');
  });

  it('without a configured token, a generated one is needed', async () => {
    ctx = await createTestApp({ setupToken: null });
    expect((await post({})).statusCode).toBe(403);
    const generated = ctx.app.get(SetupToken).value;
    expect(generated.length).toBeGreaterThanOrEqual(20);
    expect((await post({ setupToken: generated })).statusCode).toBe(201);
  });

  it('two concurrent setups: exactly one administrator', async () => {
    ctx = await createTestApp();
    const codes = await Promise.all(['anna', 'bert', 'carl'].map((username) => post({ username }).then((r) => r.statusCode)));
    expect(codes.sort()).toEqual([201, 409, 409]);
    expect((await ctx.prisma.user.findMany()).length).toBe(1);
    expect(await readdir(ctx.config.dataRoot)).toHaveLength(1);
  });
});

describe('Secure flag of the session cookie', () => {
  const cookie = async (config: Partial<AppConfig>, headers: Record<string, string>) => {
    const ctx = await createTestApp(config);
    try {
      const res = await ctx.app.inject({ method: 'POST', url: '/api/setup', headers, payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery' } });
      return String(res.headers['set-cookie']);
    } finally {
      await ctx.close();
    }
  };
  const https = { 'x-forwarded-proto': 'https' };

  it('follows the scheme of the request when nothing is configured', async () => {
    expect(await cookie({ trustProxy: true }, https)).toContain('Secure');
    expect(await cookie({ trustProxy: true }, {})).not.toContain('Secure');
    expect(await cookie({ trustProxy: false }, https)).not.toContain('Secure');
  });

  it('an explicit setting wins', async () => {
    expect(await cookie({ trustProxy: true, secureCookies: false }, https)).not.toContain('Secure');
    expect(await cookie({ secureCookies: true }, {})).toContain('Secure');
  });
});

describe('auth', () => {
  let ctx: TestContext;
  beforeEach(async () => { ctx = await createTestApp(); });
  afterEach(async () => { await ctx.close(); });

  const setup = (body: object = {}) =>
    ctx.app.inject({ method: 'POST', url: '/api/setup', payload: { username: 'jens', displayName: 'Jens', password: 'correct horse battery', ...body } });

  /** Moves the rotations so far out of the grace period for concurrent refreshes. */
  const agePastGrace = () => ctx.prisma.session.updateMany({ where: { revokedReason: 'rotated' }, data: { revokedAt: new Date(Date.now() - 60_000) } });

  it('reports needsSetup until the first admin exists', async () => {
    expect((await ctx.app.inject({ method: 'GET', url: '/api/setup/status' })).json()).toEqual({ needsSetup: true });
    const res = await setup();
    expect(res.statusCode).toBe(201);
    expect(res.json().user).toMatchObject({ username: 'jens', role: 'admin' });
    expect(res.cookies.find((c) => c.name === 'synclet_refresh')).toBeTruthy();
    expect((await ctx.app.inject({ method: 'GET', url: '/api/setup/status' })).json()).toEqual({ needsSetup: false });
    expect((await setup({ username: 'other' })).json().code).toBe('setup_done');
  });

  it('creates (or adopts) the user folder', async () => {
    await setup();
    expect((await stat(path.join(ctx.config.dataRoot, 'jens'))).isDirectory()).toBe(true);
  });

  it('setup takes over an existing folder but refuses a symlink', async () => {
    const outside = path.join(ctx.config.metaRoot, 'outside');
    await mkdir(outside);
    await symlink(outside, path.join(ctx.config.dataRoot, 'linked'));
    await mkdir(path.join(ctx.config.dataRoot, 'jens'));
    expect((await setup({ username: 'linked' })).statusCode).toBe(400);
    expect((await setup()).statusCode).toBe(201);
  });

  it('rejects unsafe usernames', async () => {
    for (const username of ['../x', '.hidden', 'a/b', 'CON', '']) {
      expect((await setup({ username })).statusCode).toBe(400);
    }
  });

  it('logs in by username or email, refreshes with rotation and detects reuse', async () => {
    await setup({ email: 'jens@example.com' });
    const bad = await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'nope' } });
    expect(bad.statusCode).toBe(401);
    const ok = await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'JENS@example.com', password: 'correct horse battery' } });
    expect(ok.statusCode).toBe(200);
    const rt1 = ok.cookies.find((c) => c.name === 'synclet_refresh')!.value;

    const me = await ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: { authorization: `Bearer ${ok.json().accessToken}` } });
    expect(me.json()).toMatchObject({ username: 'jens' });

    const r2 = await ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: rt1 } });
    expect(r2.statusCode).toBe(200);
    const rt2 = r2.cookies.find((c) => c.name === 'synclet_refresh')!.value;
    expect(rt2).not.toBe(rt1);

    // Reusing the rotated token (after the grace period for concurrent refreshes) revokes every session of the user.
    await agePastGrace();
    expect((await ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: rt1 } })).statusCode).toBe(401);
    expect((await ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: rt2 } })).statusCode).toBe(401);
  });

  it('refuses an oversized login or password before any lookup or limiter entry', async () => {
    await setup();
    const verify = jest.spyOn(ctx.app.get(AuthService), 'login');
    const take = jest.spyOn(ctx.app.get(RateLimits).login, 'take');
    const big = 'x'.repeat(500_000);
    for (const payload of [{ login: big, password: 'nope' }, { login: 'jens', password: big }]) {
      const res = await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload });
      expect(res.statusCode).toBe(400);
      expect(res.json().code).toBe('invalid_request');
    }
    expect(verify).not.toHaveBeenCalled();
    expect(take).not.toHaveBeenCalled();
  });

  it('concurrent refreshes with one cookie all succeed; logging out ends every session that came from it', async () => {
    const rt = (await setup()).cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const other = (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'correct horse battery' } }))
      .cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const refresh = (synclet_refresh: string) => ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh } });
    const all = await Promise.all([refresh(rt), refresh(rt), refresh(rt)]);
    expect(all.map((r) => r.statusCode)).toEqual([200, 200, 200]);
    const tokens = all.map((r) => r.cookies.find((c) => c.name === 'synclet_refresh')!.value);
    expect(new Set(tokens).size).toBe(3);
    expect((await refresh(tokens[1])).statusCode).toBe(200);

    await ctx.app.inject({ method: 'POST', url: '/api/auth/logout', cookies: { synclet_refresh: tokens[0] } });
    for (const t of tokens) expect((await refresh(t)).statusCode).toBe(401);
    expect((await refresh(other)).statusCode).toBe(200); // another browser's session is not affected
  });

  it('sessions ended by reuse detection stay ended, also right afterwards', async () => {
    const rt = (await setup()).cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const refresh = (synclet_refresh: string) => ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh } });
    const next = (await refresh(rt)).cookies.find((c) => c.name === 'synclet_refresh')!.value;
    await agePastGrace();
    expect((await refresh(rt)).statusCode).toBe(401);
    expect((await refresh(next)).statusCode).toBe(401); // no grace for these
  });

  it('reuse detection also ends the access and preview tokens already handed out and pending app sign-ins', async () => {
    const created = await setup();
    const { accessToken, user } = created.json();
    const rt = created.cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const me = () => ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: { authorization: `Bearer ${accessToken}` } });
    const item = `f_${randomUUID()}`;
    const dt = await ctx.app.get(AuthService).signDownloadToken(user.id, item, PREVIEW_TOKEN_TTL_S, user.id, { purpose: 'preview' });
    const preview = () => ctx.app.inject({ method: 'GET', url: `/api/sync/v1/items/${item}/content?dt=${dt}` });
    await ctx.prisma.appAuthCode.create({ data: { userId: user.id, codeHash: 'h', clientId: 'c', redirectUri: 'r', codeChallenge: 'x', expiresAt: new Date(Date.now() + 60_000) } });
    const refresh = () => ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: rt } });

    expect((await refresh()).statusCode).toBe(200);
    expect((await refresh()).statusCode).toBe(200); // a retry within the grace period ends nothing
    expect((await me()).statusCode).toBe(200);
    expect((await preview()).statusCode).toBe(404); // accepted, but there is no such item

    await agePastGrace();
    expect((await refresh()).statusCode).toBe(401);
    expect((await me()).statusCode).toBe(401);
    expect((await preview()).statusCode).toBe(401);
    expect(await ctx.prisma.appAuthCode.count()).toBe(0);
    expect(await ctx.prisma.session.count({ where: { revokedReason: 'reuse' } })).toBe(2);
  });

  it('a logout during a refresh also ends the session the refresh creates', async () => {
    const created = await setup();
    const userId = created.json().user.id;
    const cookies = { synclet_refresh: created.cookies.find((c) => c.name === 'synclet_refresh')!.value };
    const waiting = async () => Number((await ctx.prisma.$queryRaw<{ n: bigint }[]>`
      SELECT count(*) AS n FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'`)[0].n);
    const until = async (cond: () => Promise<boolean>) => { while (!(await cond())) await new Promise((r) => setTimeout(r, 10)); };
    let refreshing!: Promise<unknown>;
    let loggingOut!: Promise<unknown>;
    await ctx.prisma.$transaction(async (tx) => {
      // Holds the refresh up in the middle, until the logout has finished or is waiting as well.
      await tx.$queryRaw`SELECT id FROM "User" WHERE id = ${userId}::uuid FOR UPDATE`;
      refreshing = ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies }).then((r) => r);
      await until(async () => (await waiting()) >= 1);
      let done = false;
      loggingOut = ctx.app.inject({ method: 'POST', url: '/api/auth/logout', cookies }).then(() => { done = true; });
      await until(async () => done || (await waiting()) >= 2);
    }, { timeout: 20_000 });
    await Promise.all([refreshing, loggingOut]);
    expect(await ctx.prisma.session.count({ where: { userId, revokedAt: null } })).toBe(0);
  });

  it('a new login ends the session of the refresh cookie the browser still sent', async () => {
    const created = await setup();
    const fromSetup = created.cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const other = (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'correct horse battery' } }))
      .cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const res = await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'correct horse battery' }, cookies: { synclet_refresh: fromSetup } });
    expect(res.statusCode).toBe(200);
    const refresh = (rt: string) => ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: rt } });
    expect((await refresh(fromSetup)).statusCode).toBe(401);
    // Not taken as token theft: another browser's session and the new one keep working.
    expect((await refresh(other)).statusCode).toBe(200);
    expect((await refresh(res.cookies.find((c) => c.name === 'synclet_refresh')!.value)).statusCode).toBe(200);
  });

  it('a logged-out token is rejected without ending the other sessions', async () => {
    await setup();
    const login = async () => (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'jens', password: 'correct horse battery' } }))
      .cookies.find((c) => c.name === 'synclet_refresh')!.value;
    const [a, b] = [await login(), await login()];
    await ctx.app.inject({ method: 'POST', url: '/api/auth/logout', cookies: { synclet_refresh: a } });
    expect((await ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: a } })).statusCode).toBe(401);
    expect((await ctx.app.inject({ method: 'POST', url: '/api/auth/refresh', cookies: { synclet_refresh: b } })).statusCode).toBe(200);
  });

  it('rejects missing/invalid bearer tokens with code unauthorized', async () => {
    const { accessToken, user } = (await setup()).json();
    const me = (authorization?: string) => ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: authorization === undefined ? {} : { authorization } });
    const { jwtSecret } = await ctx.app.get(ServerConfigService).get();
    const jwt = new JwtService();
    const claims = { sub: user.id, username: 'jens', role: 'admin', typ: 'access', ep: 0 };
    const b64 = (v: object) => Buffer.from(JSON.stringify(v)).toString('base64url');
    const now = Math.floor(Date.now() / 1000);
    // The same claims are accepted when they are signed as the server does it.
    expect((await me(`Bearer ${jwt.sign(claims, { secret: jwtSecret, expiresIn: 60 })}`)).statusCode).toBe(200);
    const [head, payload, signature] = accessToken.split('.');
    const bad: Record<string, string | undefined> = {
      missing: undefined,
      empty: 'Bearer ',
      'not a token': 'Bearer garbage',
      'other scheme': `Basic ${accessToken}`,
      'other secret': `Bearer ${jwt.sign(claims, { secret: 'x'.repeat(64), expiresIn: 60 })}`,
      'alg none': `Bearer ${b64({ alg: 'none', typ: 'JWT' })}.${b64({ ...claims, iat: now, exp: now + 60 })}.`,
      'alg none, old signature': `Bearer ${b64({ alg: 'none', typ: 'JWT' })}.${payload}.${signature}`,
      'changed claims': `Bearer ${head}.${b64({ ...claims, iat: now, exp: now + 9999 })}.${signature}`,
      expired: `Bearer ${jwt.sign({ ...claims, iat: now - 120, exp: now - 60 }, { secret: jwtSecret })}`,
      'other type': `Bearer ${jwt.sign({ ...claims, typ: 'dl' }, { secret: jwtSecret, expiresIn: 60 })}`,
      'unknown device': `Bearer syd_${'a'.repeat(43)}`,
    };
    for (const [name, authorization] of Object.entries(bad)) {
      const res = await me(authorization);
      expect([name, res.statusCode, res.json().code]).toEqual([name, 401, 'unauthorized']);
    }
  });

  it('admin creates users; non-admins cannot', async () => {
    const admin = (await setup()).json().accessToken;
    const created = await ctx.app.inject({
      method: 'POST', url: '/api/admin/users', headers: { authorization: `Bearer ${admin}` },
      payload: { username: 'anna', displayName: 'Anna', password: 'another long password' },
    });
    expect(created.statusCode).toBe(201);
    const anna = (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'anna', password: 'another long password' } })).json().accessToken;
    const denied = await ctx.app.inject({ method: 'GET', url: '/api/admin/users', headers: { authorization: `Bearer ${anna}` } });
    expect(denied.statusCode).toBe(403);
  });

  it('disabled users can no longer authenticate', async () => {
    const admin = (await setup()).json().accessToken;
    const anna = (await ctx.app.inject({
      method: 'POST', url: '/api/admin/users', headers: { authorization: `Bearer ${admin}` },
      payload: { username: 'anna', displayName: 'Anna', password: 'another long password' },
    })).json();
    const token = (await ctx.app.inject({ method: 'POST', url: '/api/auth/login', payload: { login: 'anna', password: 'another long password' } })).json().accessToken;
    await ctx.app.inject({ method: 'PATCH', url: `/api/admin/users/${anna.id}`, headers: { authorization: `Bearer ${admin}` }, payload: { disabled: true } });
    expect((await ctx.app.inject({ method: 'GET', url: '/api/auth/me', headers: { authorization: `Bearer ${token}` } })).statusCode).toBe(401);
  });
});
