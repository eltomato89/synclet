import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { writeZip } from '../../test/text-fixtures';
import { ToolFailedError, ToolTimeoutError } from './tools';
import { readZipMembers } from './zip-members';

describe('readZipMembers', () => {
  let dir: string;
  let zip: string;
  beforeEach(async () => { dir = await mkdtemp(path.join(os.tmpdir(), 'synclet-zip-')); zip = path.join(dir, 'a.zip'); });
  afterEach(async () => { await rm(dir, { recursive: true, force: true }); });

  it('joins all members matching a pattern, or reads the one named', async () => {
    await writeZip(zip, { 's/1.xml': 'one', 'other.xml': 'no', 's/2.xml': 'zwö' });
    expect(await readZipMembers(zip, /^s\/\d\.xml$/, 1000)).toBe('onezwö');
    expect(await readZipMembers(zip, 's/2.xml', 1000)).toBe('zwö');
    expect(await readZipMembers(zip, 'missing', 1000)).toBe('');
  });

  it('cuts the output off across members', async () => {
    await writeZip(zip, { 's/1.xml': 'a'.repeat(600), 's/2.xml': 'b'.repeat(600), 's/3.xml': 'c' });
    expect(await readZipMembers(zip, /^s\//, 1000)).toBe('a'.repeat(600) + 'b'.repeat(400));
  });

  it('stops after the entry limit', async () => {
    await writeZip(zip, { a: '1', b: '2', c: '3' });
    expect(await readZipMembers(zip, /./, 1000, { maxEntries: 2 })).toBe('12');
  });

  it('odd names of other members do not matter', async () => {
    await writeZip(zip, { 'aa/evil': 'x', 'content.xml': 'text' });
    const buf = await readFile(zip);
    for (let i = buf.indexOf('aa/evil'); i >= 0; i = buf.indexOf('aa/evil', i + 1)) buf.write('../evil', i);
    await writeFile(zip, buf);
    expect(await readZipMembers(zip, 'content.xml', 1000)).toBe('text');
  });

  it('a truncated or damaged archive is a tool failure', async () => {
    await writeZip(zip, { 'content.xml': 'text '.repeat(1000) });
    const buf = await readFile(zip);
    await writeFile(zip, buf.subarray(0, buf.length - 30));
    await expect(readZipMembers(zip, 'content.xml', 100_000)).rejects.toBeInstanceOf(ToolFailedError);
    buf.fill(0xff, 41, 60); // the compressed data, after the local header and the name
    await writeFile(zip, buf);
    await expect(readZipMembers(zip, 'content.xml', 100_000)).rejects.toBeInstanceOf(ToolFailedError);
  });

  it('gives up after the timeout', async () => {
    await writeZip(zip, Object.fromEntries(Array.from({ length: 3000 }, (_, i) => [`${i}`, 'x'])));
    await expect(readZipMembers(zip, /./, 1_000_000, { timeoutMs: 1 })).rejects.toBeInstanceOf(ToolTimeoutError);
  });
});
