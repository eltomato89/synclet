import { mkdir, mkdtemp, realpath, rename, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createTestApp, createTestUser, TestContext } from '../../test/context';
import { IndexerService } from './indexer.service';
import { RawEvent, WatcherService } from './watcher.service';

/** The other watcher specs replace the subscription; this one uses the real @parcel/watcher. */
describe('WatcherService with the real file watcher', () => {
  let ctx: TestContext;
  let dataRoot: string;
  beforeEach(async () => {
    // macOS reports real paths (/private/var/…), os.tmpdir() is a symlink there.
    dataRoot = await realpath(await mkdtemp(path.join(os.tmpdir(), 'synclet-watch-')));
    ctx = await createTestApp({ watch: true, dataRoot });
  });
  afterEach(async () => {
    jest.restoreAllMocks();
    ctx.config.background = false;
    await ctx.close();
    await rm(dataRoot, { recursive: true, force: true });
  });

  it('indexes created, renamed and deleted entries, staging entries never reach it', async () => {
    const user = await createTestUser(ctx);
    const root = path.join(dataRoot, user.username);
    const watcher = ctx.app.get(WatcherService);
    const reconcile = jest.spyOn(ctx.app.get(IndexerService), 'reconcileDir');
    const seen: RawEvent[] = [];
    const handle = watcher.handleEvents.bind(watcher);
    jest.spyOn(watcher, 'handleEvents').mockImplementation((events) => { seen.push(...events); handle(events); });
    const live = async () => (await ctx.prisma.item.findMany({ where: { deletedAt: null }, orderBy: { path: 'asc' } })).map((i) => i.path);
    /** Handles the events arriving until the index lists exactly `paths` (or 20 s have passed). */
    const indexed = async (paths: string[]) => {
      for (const end = Date.now() + 20_000; Date.now() < end; await new Promise((r) => setTimeout(r, 50))) {
        await watcher.flush();
        if (JSON.stringify(await live()) === JSON.stringify(paths)) break;
      }
      expect(await live()).toEqual(paths);
    };

    ctx.config.background = true;
    await watcher.refresh();
    await watcher.start();
    await watcher.whenSettled();
    expect(watcher.mode).toBe('active');

    await writeFile(path.join(root, 'a.txt'), 'x');
    await indexed(['a.txt']);
    expect(seen).toContainEqual({ type: 'create', path: path.join(root, 'a.txt') });
    expect(reconcile).toHaveBeenCalledWith(expect.objectContaining({ id: user.id }), '', { recursive: false });
    const { id } = await ctx.prisma.item.findFirstOrThrow({ where: { path: 'a.txt' } });

    await rename(path.join(root, 'a.txt'), path.join(root, 'b.txt'));
    await indexed(['b.txt']);
    expect((await ctx.prisma.item.findFirstOrThrow({ where: { path: 'b.txt' } })).id).toBe(id);

    await mkdir(path.join(root, 'dir'));
    await writeFile(path.join(root, 'dir', 'c.txt'), 'x');
    await indexed(['b.txt', 'dir', 'dir/c.txt']);

    // Staging entries at the root and below, then a normal file whose event arrives after theirs.
    await writeFile(path.join(root, '.synclet-tmp-0123abcd'), 'x');
    await writeFile(path.join(root, 'dir', '.synclet-tmp-4567cdef'), 'x');
    await mkdir(path.join(root, '.synclet-trash-0123abcd'));
    await writeFile(path.join(root, '.synclet-trash-0123abcd', 'inner.txt'), 'x');
    await writeFile(path.join(root, 'last.txt'), 'x');
    await indexed(['b.txt', 'dir', 'dir/c.txt', 'last.txt']);
    // The watcher drops the entries themselves (ignore globs). What is inside a staged folder may
    // still be reported (FSEvents), but never reaches the indexer.
    expect(seen.filter((e) => path.basename(e.path).startsWith('.synclet-'))).toEqual([]);
    expect(reconcile.mock.calls.filter(([, dir]) => dir.includes('.synclet-'))).toEqual([]);

    await rm(path.join(root, 'b.txt'));
    await rm(path.join(root, 'dir'), { recursive: true });
    await indexed(['last.txt']);
    expect(seen).toContainEqual({ type: 'delete', path: path.join(root, 'b.txt') });
  }, 120_000);
});
