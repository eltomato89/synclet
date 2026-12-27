import type { FileHandle } from 'node:fs/promises';

/**
 * Records fsyncs, publishing links/renames and removals made through node:fs/promises, in order:
 * `sync <path>`, `link <new path>`, `rename <new path>`, `rm <path>`. Undone by jest.restoreAllMocks().
 */
export function logFsOps(): string[] {
  const log: string[] = [];
  // The module object the code under test uses (an `import *` would be a copy).
  const fsp = jest.requireActual<typeof import('node:fs/promises')>('node:fs/promises');
  const { open, link, rename, rm } = fsp;
  jest.spyOn(fsp, 'open').mockImplementation(async (...args: Parameters<typeof open>): Promise<FileHandle> => {
    const fh = await open(...args);
    const sync = fh.sync.bind(fh);
    fh.sync = async () => { await sync(); log.push(`sync ${String(args[0])}`); };
    return fh;
  });
  jest.spyOn(fsp, 'link').mockImplementation(async (from, to) => { await link(from, to); log.push(`link ${String(to)}`); });
  jest.spyOn(fsp, 'rename').mockImplementation(async (from, to) => { await rename(from, to); log.push(`rename ${String(to)}`); });
  jest.spyOn(fsp, 'rm').mockImplementation(async (p, opts) => { log.push(`rm ${String(p)}`); await rm(p, opts); });
  return log;
}
