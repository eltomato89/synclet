import { mkdir, mkdtemp, readdir, readFile, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { logFsOps } from '../../test/fs-log';
import { isIgnored, isTempName } from '../common/names';
import { copyNoReplace, copyThenRemove, copyTreeTracked, linkNoReplace, moveAcrossFs, moveNoReplace, replaceAtomic } from './fs-ops';

it('linkNoReplace never clobbers an existing file', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  await writeFile(path.join(dir, 'src'), 'new');
  await writeFile(path.join(dir, 'dst'), 'old');
  await expect(linkNoReplace(path.join(dir, 'src'), path.join(dir, 'dst'))).rejects.toMatchObject({ code: 'EEXIST' });
  expect(await readFile(path.join(dir, 'dst'), 'utf8')).toBe('old');
  await linkNoReplace(path.join(dir, 'src'), path.join(dir, 'fresh'));
  expect(await readFile(path.join(dir, 'fresh'), 'utf8')).toBe('new');
});

it('moveNoReplace never clobbers a different entry but allows renaming onto itself', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  await writeFile(path.join(dir, 'a'), 'a');
  await writeFile(path.join(dir, 'b'), 'b');
  await expect(moveNoReplace(path.join(dir, 'a'), path.join(dir, 'b'))).rejects.toMatchObject({ code: 'EEXIST' });
  expect(await readFile(path.join(dir, 'b'), 'utf8')).toBe('b');
  await moveNoReplace(path.join(dir, 'a'), path.join(dir, 'A'));
  expect((await readdir(dir)).sort()).toEqual(['A', 'b']);
});

it('copyNoReplace (no-hard-link fallback) never removes a pre-existing destination', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  await writeFile(path.join(dir, 'dst'), 'user file');
  // Source vanished (e.g. temp file deleted on the host): must fail without touching dst.
  await expect(copyNoReplace(path.join(dir, 'missing'), path.join(dir, 'dst'))).rejects.toMatchObject({ code: 'ENOENT' });
  expect(await readFile(path.join(dir, 'dst'), 'utf8')).toBe('user file');
  await writeFile(path.join(dir, 'src'), 'new');
  await expect(copyNoReplace(path.join(dir, 'src'), path.join(dir, 'dst'))).rejects.toMatchObject({ code: 'EEXIST' });
  expect(await readFile(path.join(dir, 'dst'), 'utf8')).toBe('user file');
});

it('copyNoReplace copies content and mtime to a fresh destination', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  const when = new Date('2024-05-01T10:00:00.000Z');
  await writeFile(path.join(dir, 'src'), 'payload');
  await utimes(path.join(dir, 'src'), when, when);
  await copyNoReplace(path.join(dir, 'src'), path.join(dir, 'fresh'));
  expect(await readFile(path.join(dir, 'fresh'), 'utf8')).toBe('payload');
  expect((await stat(path.join(dir, 'fresh'))).mtime.toISOString()).toBe(when.toISOString());
});

it('replaceAtomic replaces the destination content', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  await writeFile(path.join(dir, 'src'), 'new');
  await writeFile(path.join(dir, 'dst'), 'old');
  await replaceAtomic(path.join(dir, 'src'), path.join(dir, 'dst'));
  expect(await readFile(path.join(dir, 'dst'), 'utf8')).toBe('new');
  expect((await readdir(dir)).sort()).toEqual(['dst']);
});

describe('cross-device move (copyThenRemove, the EXDEV half of moveAcrossFs)', () => {
  it('moves files and folders via an ignored temp name and removes the source', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await writeFile(path.join(dir, 'f'), 'file');
    await mkdir(path.join(dir, 'd'));
    await writeFile(path.join(dir, 'd', 'x'), 'x');
    await mkdir(path.join(dir, 'out'));
    await copyThenRemove(path.join(dir, 'f'), path.join(dir, 'out', 'f'));
    await copyThenRemove(path.join(dir, 'd'), path.join(dir, 'out', 'd'));
    expect((await readdir(dir)).sort()).toEqual(['out']);
    expect((await readdir(path.join(dir, 'out'))).sort()).toEqual(['d', 'f']);
    expect(await readFile(path.join(dir, 'out', 'd', 'x'), 'utf8')).toBe('x');
  });

  it('never overwrites an existing destination and leaves the source and no temp behind', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await writeFile(path.join(dir, 'f'), 'mine');
    await mkdir(path.join(dir, 'd'));
    await mkdir(path.join(dir, 'out'));
    await writeFile(path.join(dir, 'out', 'f'), 'host');
    await mkdir(path.join(dir, 'out', 'd'));
    await expect(copyThenRemove(path.join(dir, 'f'), path.join(dir, 'out', 'f'))).rejects.toMatchObject({ code: 'EEXIST' });
    await expect(copyThenRemove(path.join(dir, 'd'), path.join(dir, 'out', 'd'))).rejects.toMatchObject({ code: 'EEXIST' });
    expect(await readFile(path.join(dir, 'out', 'f'), 'utf8')).toBe('host');
    expect(await readFile(path.join(dir, 'f'), 'utf8')).toBe('mine');
    expect((await readdir(path.join(dir, 'out'))).sort()).toEqual(['d', 'f']);
  });

  it('flushes every copied file and folder and the published name before the source goes', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await mkdir(path.join(dir, 'd', 'sub'), { recursive: true });
    await writeFile(path.join(dir, 'd', 'x'), 'x');
    await writeFile(path.join(dir, 'd', 'sub', 'y'), 'y');
    await mkdir(path.join(dir, 'out'));
    const log = logFsOps();
    try {
      await copyThenRemove(path.join(dir, 'd'), path.join(dir, 'out', 'd'));
    } finally {
      jest.restoreAllMocks();
    }
    const rel = log.map((l) => l.replace(`${dir}/`, '').replace(/\.synclet-tmp-[0-9a-f]+/, 'TMP'));
    const published = rel.indexOf('rename out/d');
    expect(rel.slice(0, published).sort()).toEqual(['sync out/TMP', 'sync out/TMP/sub', 'sync out/TMP/sub/y', 'sync out/TMP/x']);
    expect(rel.slice(published + 1).filter((l) => l !== 'rm out/TMP')).toEqual(['sync out', 'rm d']);
  });

  it('keeps the source when the copy cannot be flushed', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await writeFile(path.join(dir, 'f'), 'only copy');
    await mkdir(path.join(dir, 'out'));
    const fsp = jest.requireActual<typeof import('node:fs/promises')>('node:fs/promises');
    const real = fsp.open;
    jest.spyOn(fsp, 'open').mockImplementation(async (...args: Parameters<typeof real>) => {
      const fh = await real(...args);
      fh.sync = () => Promise.reject(Object.assign(new Error('EIO'), { code: 'EIO' }));
      return fh;
    });
    try {
      await expect(copyThenRemove(path.join(dir, 'f'), path.join(dir, 'out', 'f'))).rejects.toMatchObject({ code: 'EIO' });
    } finally {
      jest.restoreAllMocks();
    }
    expect(await readFile(path.join(dir, 'f'), 'utf8')).toBe('only copy');
    expect(await readdir(path.join(dir, 'out'))).toEqual([]);
  });

  it('works on file systems that cannot fsync folders', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await writeFile(path.join(dir, 'f'), 'file');
    await mkdir(path.join(dir, 'out'));
    const fsp = jest.requireActual<typeof import('node:fs/promises')>('node:fs/promises');
    const real = fsp.open;
    jest.spyOn(fsp, 'open').mockImplementation(async (...args: Parameters<typeof real>) => {
      const fh = await real(...args);
      if ((await fh.stat()).isDirectory()) fh.sync = () => Promise.reject(Object.assign(new Error('EINVAL'), { code: 'EINVAL' }));
      return fh;
    });
    try {
      await copyThenRemove(path.join(dir, 'f'), path.join(dir, 'out', 'f'));
    } finally {
      jest.restoreAllMocks();
    }
    expect(await readdir(dir)).toEqual(['out']);
    expect(await readFile(path.join(dir, 'out', 'f'), 'utf8')).toBe('file');
  });

  it('uses temp names the indexer ignores', () => {
    expect(isIgnored('.synclet-tmp-0a1b2c3d4e5f6a7b')).toBe(true);
    expect(isTempName('.synclet-tmp-0a1b2c3d4e5f6a7b')).toBe(true);
  });
});

it('moveAcrossFs never overwrites an existing destination on the same file system', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
  await writeFile(path.join(dir, 'a'), 'mine');
  await writeFile(path.join(dir, 'b'), 'host');
  await expect(moveAcrossFs(path.join(dir, 'a'), path.join(dir, 'b'))).rejects.toMatchObject({ code: 'EEXIST' });
  expect(await readFile(path.join(dir, 'b'), 'utf8')).toBe('host');
  expect(await readFile(path.join(dir, 'a'), 'utf8')).toBe('mine');
});

describe('copyTreeTracked', () => {
  it('copies a tree with file and folder mtimes, reports bytes and skips symlinks', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    const when = new Date('2024-05-01T10:00:00.000Z');
    await mkdir(path.join(dir, 'src', 'sub'), { recursive: true });
    await writeFile(path.join(dir, 'src', 'a.txt'), 'aaaa');
    await writeFile(path.join(dir, 'src', 'sub', 'b.txt'), 'bb');
    await symlink('/etc/passwd', path.join(dir, 'src', 'link'));
    await utimes(path.join(dir, 'src', 'sub', 'b.txt'), when, when);
    await utimes(path.join(dir, 'src', 'sub'), when, when);
    let bytes = 0;
    await copyTreeTracked(path.join(dir, 'src'), path.join(dir, 'dst'), { onBytes: (n) => { bytes += n; } });
    expect(bytes).toBe(6);
    expect((await readdir(path.join(dir, 'dst'))).sort()).toEqual(['a.txt', 'sub']);
    expect(await readFile(path.join(dir, 'dst', 'sub', 'b.txt'), 'utf8')).toBe('bb');
    expect((await stat(path.join(dir, 'dst', 'sub', 'b.txt'))).mtime.toISOString()).toBe(when.toISOString());
    expect((await stat(path.join(dir, 'dst', 'sub'))).mtime.toISOString()).toBe(when.toISOString());
  });

  it('copies a single file', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await writeFile(path.join(dir, 'f'), 'x');
    await copyTreeTracked(path.join(dir, 'f'), path.join(dir, 'g'));
    expect(await readFile(path.join(dir, 'g'), 'utf8')).toBe('x');
  });

  it('refuses an existing destination', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await mkdir(path.join(dir, 'src'));
    await mkdir(path.join(dir, 'dst'));
    await expect(copyTreeTracked(path.join(dir, 'src'), path.join(dir, 'dst'))).rejects.toMatchObject({ code: 'EEXIST' });
  });

  it('stops between files when aborted', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await mkdir(path.join(dir, 'src'));
    for (const n of ['1', '2', '3']) await writeFile(path.join(dir, 'src', n), n);
    const ctl = new AbortController();
    const p = copyTreeTracked(path.join(dir, 'src'), path.join(dir, 'dst'), { signal: ctl.signal, onBytes: () => ctl.abort() });
    await expect(p).rejects.toMatchObject({ name: 'AbortError' });
    expect((await readdir(path.join(dir, 'dst'))).length).toBe(1);
  });

  it('refuses to copy a folder into itself', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await mkdir(path.join(dir, 'src'));
    await writeFile(path.join(dir, 'src', 'a'), 'a');
    await expect(copyTreeTracked(path.join(dir, 'src'), path.join(dir, 'src', 'sub'))).rejects.toMatchObject({ code: 'EINVAL' });
    await expect(copyTreeTracked(path.join(dir, 'src'), path.join(dir, 'src'))).rejects.toMatchObject({ code: 'EINVAL' });
    expect(await readdir(path.join(dir, 'src'))).toEqual(['a']);
  });

  it('refuses a destination reached through a symlink into the source', async () => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-ops-'));
    await mkdir(path.join(dir, 'r', 'src'), { recursive: true });
    await writeFile(path.join(dir, 'r', 'src', 'a'), 'a');
    await symlink(path.join(dir, 'r'), path.join(dir, 'l'));
    await expect(copyTreeTracked(path.join(dir, 'r', 'src'), path.join(dir, 'l', 'src', 'sub'))).rejects.toMatchObject({ code: 'EINVAL' });
    expect(await readdir(path.join(dir, 'r', 'src'))).toEqual(['a']);
  });
});
