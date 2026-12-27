import { constants } from 'node:fs';
import { FileHandle, open } from 'node:fs/promises';
import type { Readable } from 'node:stream';
import * as yauzl from 'yauzl';
import { ToolFailedError, ToolTimeoutError } from './tools';

export interface ZipReadOptions {
  timeoutMs?: number;
  /** Directory entries looked at; members listed after that many are not found. */
  maxEntries?: number;
}

const DEFAULT_TIMEOUT_MS = 60_000;
/** Far above any real office document. */
const MAX_ENTRIES = 50_000;

/**
 * Concatenated contents of the matching zip members in directory order, cut off after `maxBytes`:
 * a decompression bomb only ever yields that much. A string names exactly one member (the search
 * ends there), a RegExp any number. The archive is read through one descriptor that never follows
 * a symlink. An unusable archive is a ToolFailedError, like the failure of an external tool.
 */
export async function readZipMembers(abs: string, member: string | RegExp, maxBytes: number, opts: ZipReadOptions = {}): Promise<string> {
  const fh = await open(abs, constants.O_RDONLY | constants.O_NOFOLLOW);
  try {
    if (!(await fh.stat()).isFile()) throw new ToolFailedError('not a regular file');
    return await collect(fh, member, maxBytes, opts);
  } finally {
    await fh.close();
  }
}

async function collect(fh: FileHandle, member: string | RegExp, maxBytes: number, opts: ZipReadOptions): Promise<string> {
  const timeoutMs = opts.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const timeout = AbortSignal.timeout(timeoutMs);
  const chunks: Buffer[] = [];
  let left = maxBytes;
  try {
    // Raw names: yauzl would reject the whole archive for one odd name of an unrelated member.
    const zip = await yauzl.fromFdPromise(fh.fd, { autoClose: false, decodeStrings: false, validateEntrySizes: false });
    let seen = 0;
    for await (const entry of zip.eachEntry()) {
      timeout.throwIfAborted();
      if (++seen > (opts.maxEntries ?? MAX_ENTRIES)) break;
      const name = entry.fileNameRaw.toString('latin1').replace(/\\/g, '/');
      if (typeof member === 'string' ? name !== member : !member.test(name)) continue;
      left -= await readEntry(await zip.openReadStreamPromise(entry), left, chunks, timeout);
      if (left <= 0 || typeof member === 'string') break;
    }
  } catch (e) {
    if (timeout.aborted) throw new ToolTimeoutError(`reading the zip archive timed out after ${timeoutMs} ms`);
    const err = e as NodeJS.ErrnoException;
    // A failed system call (e.g. EIO) says nothing about the archive: left as it is, for a retry.
    if (err.syscall) throw err;
    throw new ToolFailedError(`unreadable zip archive: ${err.message.slice(0, 500)}`);
  }
  return Buffer.concat(chunks).toString('utf8');
}

/** Appends at most `max` bytes of the stream to `chunks`; returns how many. */
function readEntry(stream: Readable, max: number, chunks: Buffer[], timeout: AbortSignal): Promise<number> {
  return new Promise((resolve, reject) => {
    let got = 0;
    const settle = (err?: unknown) => {
      timeout.removeEventListener('abort', onAbort);
      stream.destroy();
      if (err) reject(err); else resolve(got);
    };
    const onAbort = () => settle(timeout.reason);
    if (timeout.aborted) { onAbort(); return; }
    timeout.addEventListener('abort', onAbort);
    stream.on('error', settle);
    stream.on('end', () => settle());
    stream.on('data', (chunk: Buffer) => {
      if (got >= max) return;
      const part = chunk.subarray(0, max - got);
      chunks.push(part);
      got += part.length;
      if (got >= max) settle();
    });
  });
}
