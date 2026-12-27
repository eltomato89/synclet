import { Inject, Injectable } from '@nestjs/common';
import { randomBytes, randomUUID } from 'node:crypto';
import { link, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { SecretBox } from '../common/secret-box';
import { APP_CONFIG, AppConfig } from '../config';
import { PrismaService } from '../prisma/prisma.service';

const PURPOSE = 'server-config:jwt-secret';
/** Marks an encrypted `jwtSecret`; anything else is the plaintext of an older version. */
const SEALED = 'enc1:';

/**
 * Server identity and the secret behind all signed tokens and sealed values. The database holds the
 * secret only encrypted; the key is SYNCLET_SECRET_KEY or `<metaRoot>/secret.key` (created on first
 * use), so a database dump alone is of no use.
 */
@Injectable()
export class ServerConfigService {
  private cached?: Promise<{ serverId: string; jwtSecret: string }>;
  constructor(private readonly prisma: PrismaService, @Inject(APP_CONFIG) private readonly config: AppConfig) {}

  get(): Promise<{ serverId: string; jwtSecret: string }> {
    this.cached ??= this.load().catch((e) => {
      this.cached = undefined;
      throw e;
    });
    return this.cached;
  }

  private get keyFile() { return path.join(this.config.metaRoot, 'secret.key'); }

  private async load(): Promise<{ serverId: string; jwtSecret: string }> {
    let row = await this.prisma.serverConfig.findUnique({ where: { id: 1 } });
    if (!row) {
      const serverId = randomUUID();
      const sealed = this.seal(this.newSecret(), await this.keyForSealing(), serverId);
      row = await this.prisma.serverConfig.upsert({ where: { id: 1 }, update: {}, create: { id: 1, serverId, jwtSecret: sealed } });
    } else if (!row.jwtSecret.startsWith(SEALED)) {
      // Plaintext of an older version keeps its value; an emptied one (lost key, see docs) starts over.
      const sealed = this.seal(row.jwtSecret || this.newSecret(), await this.keyForSealing(), row.serverId);
      await this.prisma.serverConfig.updateMany({ where: { id: 1, jwtSecret: row.jwtSecret }, data: { jwtSecret: sealed } });
      row = await this.prisma.serverConfig.findUniqueOrThrow({ where: { id: 1 } });
    }
    return { serverId: row.serverId, jwtSecret: await this.open(row.jwtSecret, row.serverId) };
  }

  private newSecret() { return randomBytes(48).toString('base64url'); }

  private seal(secret: string, key: string, serverId: string) { return SEALED + new SecretBox(key).seal(secret, PURPOSE, serverId); }

  private async open(stored: string, serverId: string): Promise<string> {
    const { secretKey } = this.config;
    const tryKey = (key: string | null) => {
      if (!key) return null;
      try { return new SecretBox(key).open(stored.slice(SEALED.length), PURPOSE, serverId); } catch { return null; }
    };
    const direct = tryKey(secretKey);
    if (direct) return direct;
    const viaFile = tryKey(await this.readKeyFile());
    if (!viaFile) {
      throw new Error(`The key that encrypts this server's secrets is missing or wrong (${secretKey ? 'SYNCLET_SECRET_KEY or ' : ''}${this.keyFile}). `
        + 'Restore it from the backup, or see "Backup" in docs/installation.md for starting over without it.');
    }
    // SYNCLET_SECRET_KEY was set on an instance that used the file so far.
    if (secretKey) await this.prisma.serverConfig.updateMany({ where: { id: 1, jwtSecret: stored }, data: { jwtSecret: this.seal(viaFile, secretKey, serverId) } });
    return viaFile;
  }

  private async readKeyFile(): Promise<string | null> {
    try {
      return (await readFile(this.keyFile, 'utf8')).trim();
    } catch (e) {
      if ((e as NodeJS.ErrnoException).code === 'ENOENT') return null;
      throw e;
    }
  }

  /** SYNCLET_SECRET_KEY, else the key file, created when there is none. */
  private async keyForSealing(): Promise<string> {
    if (this.config.secretKey) return this.config.secretKey;
    if ((await this.readKeyFile()) === null) {
      // Complete before it gets its name, and never over a key another process just created.
      const tmp = `${this.keyFile}.${randomUUID()}`;
      try {
        await writeFile(tmp, `${randomBytes(32).toString('base64url')}\n`, { mode: 0o600, flag: 'wx', flush: true });
        await link(tmp, this.keyFile).catch((e: NodeJS.ErrnoException) => { if (e.code !== 'EEXIST') throw e; });
      } finally {
        await rm(tmp, { force: true });
      }
    }
    const key = await this.readKeyFile();
    if (!key || key.length < 32) throw new Error(`${this.keyFile} is empty or damaged; restore it from the backup, or delete it if this server was never used`);
    return key;
  }
}
