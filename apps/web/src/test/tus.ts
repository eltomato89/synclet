import type { SyncItem } from '@synclet/shared';
import type { DetailedError, HttpRequest, HttpResponse, PreviousUpload, UploadOptions } from 'tus-js-client';
import type { UploadTransport } from '@/features/files/uploads';

export const item = (id = 'f_1', name = 'a.txt') => ({ id, name }) as SyncItem;

export function response(status: number, body = '', headers: Record<string, string> = {}): HttpResponse {
  return {
    getStatus: () => status,
    getHeader: (h: string) => Object.entries(headers).find(([k]) => k.toLowerCase() === h.toLowerCase())?.[1],
    getBody: () => body,
    getUnderlyingObject: () => null,
  };
}
export const itemResponse = (it: SyncItem, status = 200) => response(status, JSON.stringify(it), { 'X-Synclet-Item': it.id });

export function request(method = 'PATCH'): HttpRequest & { headers: Record<string, string> } {
  const headers: Record<string, string> = {};
  return {
    headers,
    getMethod: () => method, getURL: () => '', setHeader: (k, v) => { headers[k] = v; }, getHeader: (k) => headers[k],
    setProgressHandler: () => {}, send: () => Promise.reject(new Error('unused')), abort: () => Promise.resolve(), getUnderlyingObject: () => null,
  };
}
export function httpError(status: number, body = ''): DetailedError {
  return Object.assign(new Error(`HTTP ${status}`), { originalRequest: request(), originalResponse: status ? response(status, body) : null, causingError: null });
}

/** Stand-in for tus.Upload: records options and lets the test drive the callbacks. */
export class FakeUpload {
  static instances: FakeUpload[] = [];
  static previous: PreviousUpload[] = [];
  url: string | null = null;
  started = false;
  resumedFrom: PreviousUpload | null = null;
  aborted: boolean | undefined;
  constructor(readonly file: File, readonly options: UploadOptions) { FakeUpload.instances.push(this); }
  start() { this.started = true; }
  abort(terminate?: boolean) { this.aborted = !!terminate; return Promise.resolve(); }
  findPreviousUploads() { return Promise.resolve(FakeUpload.previous); }
  resumeFromPreviousUpload(p: PreviousUpload) { this.resumedFrom = p; this.url = p.uploadUrl; }
  /** Runs onShouldRetry like tus-js-client would and reports its verdict. */
  shouldRetry(err: DetailedError) { return this.options.onShouldRetry!(err, 0, this.options); }
}

export const TUS: UploadTransport = { Upload: FakeUpload as unknown as UploadTransport['Upload'], publishRetryMs: 0 };
