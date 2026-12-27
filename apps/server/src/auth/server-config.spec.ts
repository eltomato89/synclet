import { mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { createTestApp, TestContext } from '../../test/context';
import type { AppConfig } from '../config';
import { ServerConfigService } from './server-config.service';

describe('signing secret at rest', () => {
  let ctx: TestContext;
  beforeEach(async () => { ctx = await createTestApp(); });
  afterEach(() => ctx.close());

  /** A server process starting on the same database. */
  const boot = (over: Partial<AppConfig> = {}) => new ServerConfigService(ctx.prisma, { ...ctx.config, ...over }).get();
  const stored = async () => (await ctx.prisma.serverConfig.findUniqueOrThrow({ where: { id: 1 } })).jwtSecret;
  const keyFile = () => path.join(ctx.config.metaRoot, 'secret.key');

  it('is stored encrypted; the key is a private file in /meta, the same after a restart', async () => {
    const a = await boot();
    expect(a.jwtSecret.length).toBeGreaterThanOrEqual(43);
    expect(await stored()).not.toContain(a.jwtSecret);
    expect((await stat(keyFile())).mode & 0o777).toBe(0o600);
    expect(await stored()).not.toContain((await readFile(keyFile(), 'utf8')).trim());
    expect(await boot()).toEqual(a);
  });

  it('encrypts the plaintext secret of an older version and keeps its value', async () => {
    await ctx.prisma.serverConfig.create({ data: { id: 1, serverId: '00000000-0000-4000-8000-000000000001', jwtSecret: 'old-plaintext-secret' } });
    expect((await boot()).jwtSecret).toBe('old-plaintext-secret');
    expect(await stored()).not.toContain('old-plaintext-secret');
    expect((await boot()).jwtSecret).toBe('old-plaintext-secret');
  });

  it('two processes starting at once on a fresh instance agree', async () => {
    const all = await Promise.all([boot(), boot(), boot()]);
    expect(new Set(all.map((c) => c.jwtSecret)).size).toBe(1);
    expect((await boot()).jwtSecret).toBe(all[0].jwtSecret);
  });

  it('SYNCLET_SECRET_KEY replaces the file, also on an instance that already has one', async () => {
    const secretKey = 'k'.repeat(40);
    const a = await boot();
    expect((await boot({ secretKey })).jwtSecret).toBe(a.jwtSecret);
    await rm(keyFile());
    expect((await boot({ secretKey })).jwtSecret).toBe(a.jwtSecret);
    await expect(boot({ secretKey: 'x'.repeat(40) })).rejects.toThrow(/SYNCLET_SECRET_KEY/);
  });

  it('a lost key stops the start and changes nothing; an emptied value starts over', async () => {
    const a = await boot();
    const before = await stored();
    await rm(keyFile());
    await expect(boot()).rejects.toThrow(/secret\.key/);
    expect(await stored()).toBe(before);
    await expect(stat(keyFile())).rejects.toThrow();
    await writeFile(keyFile(), 'another key that does not match at all');
    await expect(boot()).rejects.toThrow(/secret\.key/);
    await ctx.prisma.serverConfig.update({ where: { id: 1 }, data: { jwtSecret: '' } });
    const b = await boot();
    expect(b.serverId).toBe(a.serverId);
    expect(b.jwtSecret).not.toBe(a.jwtSecret);
  });

  it('refuses an empty key file', async () => {
    await mkdir(ctx.config.metaRoot, { recursive: true });
    await writeFile(keyFile(), '');
    await expect(boot()).rejects.toThrow(/secret\.key/);
  });
});
