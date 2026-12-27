import { Inject, Injectable, Logger, OnModuleInit } from '@nestjs/common';
import { HttpAdapterHost } from '@nestjs/core';
import type { SyncItem } from '@synclet/shared';
import type { FileStore as TusFileStore } from '@tus/file-store';
import type { Server as TusServer, ServerOptions, Upload } from '@tus/server';
import type { FastifyInstance, FastifyReply, FastifyRequest } from 'fastify';
import { randomBytes } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { mkdir, readdir, readFile, rm, statfs } from 'node:fs/promises';
import type { IncomingMessage } from 'node:http';
import path from 'node:path';
import type { Readable } from 'node:stream';
import { AuthGuard } from '../auth/auth.guard';
import { APP_CONFIG, AppConfig } from '../config';
import { validateName } from '../common/names';
import { InsufficientStorageError, isStorageFull } from '../common/storage-errors';
import { SyncError } from '../common/sync-error';
import type { AuthUser, IndexSpace } from '../common/types';
import { FilesService, OnConflict } from '../files/files.service';
import { importEsm } from '../common/import-esm';
import { apiSpaceId } from '../spaces/space-ids';
import { ItemResolver } from '../sync/item-resolver';
import { SerializerService } from '../sync/serializer.service';
import { parseRootId, parseSyncId, ROOT_ID } from '../sync/sync-ids';

export const TUS_PATH = '/api/sync/v1/uploads';
/** Unfinished uploads older than this are refused (410) and removed by maintenance. */
export const UPLOAD_EXPIRY_MS = 24 * 3600 * 1000;

/** What `namingFunction` puts after `<user id>-`. */
const UPLOAD_ID_SUFFIX = /^[0-9a-f]{32}$/;

type TusRequest = Parameters<NonNullable<ServerOptions['onIncomingRequest']>>[0];
type TusError = { status_code: number; body: string };

type TusModules = { Server: typeof import('@tus/server').Server; FileStore: typeof import('@tus/file-store').FileStore };
let tusModules: Promise<TusModules> | undefined;
/** Loaded once and sequentially (Jest's ESM linker fails on concurrent imports of shared deps). */
function loadTus(): Promise<TusModules> {
  tusModules ??= (async () => {
    const { Server } = await importEsm<typeof import('@tus/server')>('@tus/server');
    const { FileStore } = await importEsm<typeof import('@tus/file-store')>('@tus/file-store');
    return { Server, FileStore };
  })();
  return tusModules;
}

const tusError = (status_code: number, body: string): TusError => ({ status_code, body });

/** Resolved, validated `Upload-Metadata` of a replace (`itemId` + `ifMatch`). */
interface ReplaceMeta {
  /** Space of the file (write access checked). */
  space: IndexSpace;
  /** Live file row id. */
  itemId: string;
  /** Expected content version (`ifMatch` = `v<n>`). */
  version: number;
  modifiedAt: Date | null;
}

/** Resolved, validated `Upload-Metadata` of a create. */
interface UploadMeta {
  /** Space of the parent folder (write access checked). */
  space: IndexSpace;
  /** Sync id as sent (default `root`). */
  parentId: string;
  /** Resolved live folder row id (null = the space root). */
  parent: string | null;
  name: string;
  onConflict: OnConflict;
  modifiedAt: Date | null;
}

/**
 * Resumable uploads (tus 1.0) at /api/sync/v1/uploads. Parts are staged in /meta/uploads; the
 * user folder only ever sees the finished file, published through FilesService.upload.
 */
@Injectable()
export class TusService implements OnModuleInit {
  private readonly log = new Logger(TusService.name);
  private server!: TusServer;
  private store!: TusFileStore;
  /** Caller of each in-flight tus request (set by the route before handing over to tus). */
  private readonly callers = new WeakMap<IncomingMessage, AuthUser>();
  /** Uploads currently being published (tus releases its lock before onUploadFinish). */
  private readonly finishing = new Set<string>();
  /** Upload published by a request; its staged part is dropped once tus has answered. */
  private readonly published = new WeakMap<IncomingMessage, string>();
  /** Upload created by a POST request, so a failed creation can drop its staged part. */
  private readonly created = new WeakMap<IncomingMessage, string>();
  readonly directory: string;

  // Limits of /meta/uploads, which shares its disk with trash and versions. Plain fields: tests lower them.
  /** Unfinished uploads per user. */
  maxStagedCount = 500;
  /** Declared size of all unfinished uploads per user. */
  maxStagedBytes: number;
  /** Free space on /meta that staged uploads leave alone. */
  minFreeBytes = 1024 ** 3;
  freeBytes = async (): Promise<number> => {
    const s = await statfs(this.directory);
    return s.bavail * s.bsize;
  };
  /** Accepted uploads whose info file tus may not have written yet. */
  private readonly reserved = new Map<string, { size: number; at: number }>();

  constructor(
    private readonly guard: AuthGuard,
    private readonly files: FilesService,
    private readonly serializer: SerializerService,
    private readonly resolver: ItemResolver,
    private readonly adapterHost: HttpAdapterHost,
    @Inject(APP_CONFIG) private readonly config: AppConfig,
  ) {
    this.directory = path.join(config.metaRoot, 'uploads');
    this.maxStagedBytes = 2 * config.maxUploadBytes;
  }

  async onModuleInit(): Promise<void> {
    const { Server, FileStore } = await loadTus();
    // FileStore creates its directory asynchronously and throws uncaught on failure: do it first.
    await mkdir(this.directory, { recursive: true });
    this.store = new FileStore({ directory: this.directory, expirationPeriodInMilliseconds: UPLOAD_EXPIRY_MS });
    this.server = new Server({
      path: TUS_PATH,
      datastore: this.store,
      maxSize: this.config.maxUploadBytes,
      // Behind Caddy the public host/proto differ; a path-only Location is always right.
      relativeLocation: true,
      // Same-origin app: never emit Access-Control-Allow-Origin (the default would be `*`).
      allowedOrigins: [],
      namingFunction: (req) => `${this.caller(req).id}-${randomBytes(16).toString('hex')}`,
      onIncomingRequest: async (req, id) => {
        // Upload ids are namespaced by user; someone else's upload is indistinguishable from none.
        // Only ids as made by namingFunction: they become file names below `directory`.
        const user = this.caller(req).id;
        if (!id.startsWith(`${user}-`) || !UPLOAD_ID_SUFFIX.test(id.slice(user.length + 1))) throw tusError(404, 'The file for this url was not found\n');
        // Neither append to nor terminate an upload that is being published right now.
        if (this.finishing.has(id) && (req.method === 'PATCH' || req.method === 'DELETE')) throw tusError(423, 'Upload is being finished\n');
      },
      onUploadCreate: async (req, upload) => {
        const raw = this.rawRequest(req);
        if (raw) this.created.set(raw, upload.id);
        const meta = await this.validateMeta(this.caller(req), upload.metadata);
        await this.reserve(this.caller(req), upload);
        if ('itemId' in meta) return { metadata: upload.metadata };
        return { metadata: { ...upload.metadata, parentId: meta.parentId, onConflict: meta.onConflict } };
      },
      onUploadFinish: (req, upload) => this.finish(req, upload),
      onResponseError: async (_req, err) => {
        // Full disk while tus stages a chunk (POST with body, PATCH): the offset stays consistent, the client resumes later.
        if (isStorageFull(err)) {
          // Creation-with-upload: the client never got a Location, so nobody can resume this upload.
          const raw = this.rawRequest(_req);
          const id = raw && this.created.get(raw);
          if (id && _req.method === 'POST') await this.discard(id);
          const full = new InsufficientStorageError();
          return { status_code: full.status, body: JSON.stringify({ statusCode: full.status, message: full.message, code: full.code }) };
        }
        if (!(err instanceof SyncError)) return undefined;
        const body: Record<string, unknown> = { statusCode: err.status, message: err.message, code: err.code };
        if (err.itemRow) {
          const raw = this.rawRequest(_req);
          const user = raw && this.callers.get(raw);
          const view = user ? await this.serializer.viewFor(user, err.itemRow.spaceId) : undefined;
          body.item = (await this.serializer.toSyncItems({ id: err.itemRow.spaceId }, [err.itemRow], view))[0];
        }
        return { status_code: err.status, body: JSON.stringify(body) };
      },
    });
    const fastify = this.adapterHost.httpAdapter?.getInstance<FastifyInstance>();
    if (fastify) this.register(fastify);
  }

  /** Mounts the tus routes. Bodies are never parsed by Fastify: tus reads the raw request. */
  register(fastify: FastifyInstance): void {
    void fastify.register(async (scope) => {
      scope.removeAllContentTypeParsers();
      scope.addContentTypeParser('*', (_req: FastifyRequest, _payload: Readable, done: (err: Error | null, body?: unknown) => void) => done(null));
      const handler = (req: FastifyRequest, reply: FastifyReply) => this.handle(req, reply);
      const methods = ['POST', 'HEAD', 'PATCH', 'DELETE', 'OPTIONS'] as const;
      scope.route({ method: [...methods], url: TUS_PATH, handler, exposeHeadRoute: false });
      scope.route({ method: [...methods], url: `${TUS_PATH}/:id`, handler, exposeHeadRoute: false });
    });
  }

  private async handle(req: FastifyRequest, reply: FastifyReply): Promise<void> {
    if (req.method !== 'OPTIONS') {
      try {
        this.callers.set(req.raw, await this.guard.resolveFromHeaders(req));
      } catch (e) {
        if (!(e instanceof SyncError)) throw e;
        await reply.status(e.status).header('Tus-Resumable', '1.0.0').send({ statusCode: e.status, message: e.message, code: e.code });
        return;
      }
    }
    reply.hijack();
    try {
      await this.server.handle(req.raw, reply.raw);
    } catch (e) {
      this.log.error(`tus ${req.method} failed: ${(e as Error).message}`);
      if (!reply.raw.headersSent) reply.raw.writeHead(500).end();
      else reply.raw.destroy();
    } finally {
      if (req.method === 'DELETE' && reply.raw.statusCode === 204) this.reserved.delete((req.params as { id: string }).id);
      const id = this.published.get(req.raw);
      if (id) {
        await this.discard(id);
        this.finishing.delete(id);
      }
    }
  }

  /** Refuses (507) an upload beyond the user's staging limits or the free-space floor. */
  private async reserve(user: AuthUser, upload: Upload): Promise<void> {
    const size = upload.size ?? this.config.maxUploadBytes; // Upload-Defer-Length: could become this big
    const staged = new Map<string, number>();
    const [names, free] = await Promise.all([readdir(this.directory), this.freeBytes()]);
    await Promise.all(names.filter((n) => n.startsWith(`${user.id}-`) && n.endsWith('.json')).map(async (n) => {
      try {
        const info = JSON.parse(await readFile(path.join(this.directory, n), 'utf8')) as { size?: number };
        staged.set(n.slice(0, -'.json'.length), info.size ?? this.config.maxUploadBytes);
      } catch { /* finished or being written right now */ }
    }));
    // No await from here on, so concurrent creations see each other's reservation.
    for (const [id, r] of this.reserved) {
      if (Date.now() - r.at > 60_000) this.reserved.delete(id);
      else if (id.startsWith(`${user.id}-`)) staged.set(id, r.size);
    }
    const bytes = [...staged.values()].reduce((a, b) => a + b, 0);
    if (staged.size >= this.maxStagedCount || bytes + size > this.maxStagedBytes) throw new InsufficientStorageError('too many unfinished uploads');
    if (free - size < this.minFreeBytes) throw new InsufficientStorageError();
    this.reserved.set(upload.id, { size, at: Date.now() });
  }

  private rawRequest(req: TusRequest): IncomingMessage | undefined {
    return (req as unknown as { runtime?: { node?: { req?: IncomingMessage } } }).runtime?.node?.req;
  }

  private caller(req: TusRequest): AuthUser {
    const raw = this.rawRequest(req);
    const user = raw && this.callers.get(raw);
    if (!user) throw tusError(401, 'Unauthorized\n'); // unreachable: the route authenticates first
    return user;
  }

  /** The folder (or space root) to upload into; write access to its space is required. */
  private async resolveParent(user: AuthUser, rawId: string): Promise<{ space: IndexSpace; parent: string | null }> {
    const parsed = parseSyncId(rawId);
    if (parsed?.kind === 'file') throw new SyncError('invalid_request', 'parent is not a folder');
    if (!parsed && !parseRootId(rawId)) throw new SyncError('invalid_request', 'invalid parentId');
    const { space, item } = await this.resolver.resolve(user, rawId, 'write');
    return { space, parent: item?.id ?? null };
  }

  private parseModifiedAt(raw: string | null | undefined): Date | null {
    if (!raw) return null;
    const d = new Date(raw);
    if (Number.isNaN(d.getTime())) throw new SyncError('invalid_request', 'invalid modifiedAt');
    return d;
  }

  /** Replace of an existing file: same checks as `PUT /items/:id/content` with If-Match, at creation time. */
  private async validateReplaceMeta(user: AuthUser, m: NonNullable<Upload['metadata']>): Promise<ReplaceMeta> {
    for (const key of ['name', 'parentId', 'onConflict']) {
      if (m[key] !== undefined) throw new SyncError('invalid_request', `${key} cannot be combined with itemId`);
    }
    const parsed = parseSyncId(m.itemId);
    if (!parsed || parsed.kind !== 'file') throw new SyncError('invalid_request', 'itemId must be a file id');
    const ifMatch = m.ifMatch;
    if (!ifMatch) throw new SyncError('precondition_required', 'ifMatch required with itemId');
    const modifiedAt = this.parseModifiedAt(m.modifiedAt);
    const { space, item: row } = await this.resolver.resolve(user, m.itemId!, 'write');
    if (!row) throw new SyncError('not_found', 'item not found');
    const match = /^v(\d+)$/.exec(ifMatch);
    if (!match) throw new SyncError('conflict', 'unknown etag', row);
    const version = Number(match[1]);
    if (row.version !== version) throw new SyncError('conflict', 'version mismatch', row);
    return { space, itemId: row.id, version, modifiedAt };
  }

  private async validateMeta(user: AuthUser, metadata: Upload['metadata']): Promise<UploadMeta | ReplaceMeta> {
    const m = metadata ?? {};
    if (m.itemId !== undefined || m.ifMatch !== undefined) {
      if (m.itemId === undefined) throw new SyncError('invalid_request', 'ifMatch requires itemId');
      return this.validateReplaceMeta(user, m);
    }
    const name = m.name ?? '';
    const nameError = validateName(name);
    if (nameError) throw new SyncError('invalid_name', `invalid name (${nameError})`);
    const parentId = m.parentId || ROOT_ID;
    const { space, parent } = await this.resolveParent(user, parentId);
    const onConflict = m.onConflict || 'rename';
    if (onConflict !== 'fail' && onConflict !== 'rename') throw new SyncError('invalid_request', 'invalid onConflict');
    const modifiedAt = this.parseModifiedAt(m.modifiedAt);
    return { space, parentId, parent, name, onConflict, modifiedAt };
  }

  /** Publishes a completed upload into its space and drops the staged part. */
  private async finish(req: TusRequest, upload: Upload): Promise<{ status_code: number; headers: Record<string, string>; body: string }> {
    const user = this.caller(req);
    // A retried empty PATCH at the final offset while we publish must not publish twice.
    if (this.finishing.has(upload.id)) throw tusError(423, 'Upload is being finished\n');
    this.finishing.add(upload.id);
    let item: SyncItem;
    try {
      // Checked again: access may have been revoked since the upload was created (→ 404).
      const meta = await this.validateMeta(user, upload.metadata);
      const space = meta.space;
      const source = createReadStream(path.join(this.directory, upload.id));
      // A replace re-checks the base version under the user lock (412 → upload dropped below).
      const row = 'itemId' in meta
        ? await this.files.replaceContent(space, meta.itemId, source, { ifMatchVersion: meta.version, modifiedAt: meta.modifiedAt, by: user.id })
        : await this.files.upload(space, meta.parent, meta.name, source, { onConflict: meta.onConflict, modifiedAt: meta.modifiedAt });
      item = (await this.serializer.toSyncItems(space, [row], { apiSpaceId: apiSpaceId(space, user), role: 'write' }))[0];
    } catch (e) {
      // Client errors (conflict, parent gone) cannot be fixed by retrying this upload: drop it.
      // Anything else (I/O, database, full disk = 507) keeps it; an empty PATCH at the final offset retries.
      // A 507 on a creation-with-upload POST has no Location the client could resume: drop it too.
      if (e instanceof SyncError && (!(e instanceof InsufficientStorageError) || req.method === 'POST')) await this.discard(upload.id);
      this.finishing.delete(upload.id);
      throw e;
    }
    // A final POST still reads the upload after this hook: handle() drops it once tus answered
    // (the id stays in `finishing` until then). A final PATCH does not, so drop it right away.
    const raw = this.rawRequest(req);
    if (req.method === 'POST' && raw) {
      this.published.set(raw, upload.id);
    } else {
      await this.discard(upload.id);
      this.finishing.delete(upload.id);
    }
    return {
      // A POST that completed the upload (creation-with-upload, empty file) must stay 201 with
      // its Location header; the final PATCH answers 200 with the item.
      status_code: req.method === 'POST' ? 201 : 200,
      headers: { 'Content-Type': 'application/json; charset=utf-8', 'X-Synclet-Item': item.id },
      body: JSON.stringify(item),
    };
  }

  private async discard(id: string): Promise<void> {
    this.reserved.delete(id);
    await this.store.remove(id).catch((e) => this.log.warn(`cannot remove staged upload ${id}: ${(e as Error).message ?? JSON.stringify(e)}`));
    // tus may write the info file after the data file was dropped (a POST that completes the upload).
    await rm(path.join(this.directory, `${id}.json`), { force: true });
  }

  /** Removes unfinished uploads older than 24 h from /meta/uploads. */
  async expire(): Promise<number> {
    return this.server.cleanUpExpiredUploads();
  }
}
