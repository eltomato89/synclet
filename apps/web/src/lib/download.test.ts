import { afterEach, expect, it, vi } from 'vitest';
import { downloads } from './download';

afterEach(() => { document.body.replaceChildren(); vi.useRealTimers(); });

/** Lets the frame of the running download "load" a document with this text. */
function answer(text: string | null, url = 'http://localhost/api/x') {
  const frame = document.querySelector('iframe')!;
  const doc = text === null ? null : Object.assign(document.implementation.createHTMLDocument(), {});
  if (doc) {
    doc.body.textContent = text;
    Object.defineProperty(doc, 'URL', { value: url });
  }
  Object.defineProperty(frame, 'contentDocument', { value: doc, configurable: true });
  frame.dispatchEvent(new Event('load'));
}

function begin() {
  const onError = vi.fn();
  downloads.start('about:blank#x', onError);
  return onError;
}

it('loads the URL in a hidden frame and stays quiet while nothing but the empty frame loads', () => {
  const onError = begin();
  expect(document.querySelector('iframe')).not.toBeVisible();
  expect(document.querySelector('iframe')!.getAttribute('src')).toBe('about:blank#x');
  answer('', 'about:blank');
  expect(onError).not.toHaveBeenCalled();
});

it('reports an error response and removes the frame', () => {
  const onError = begin();
  answer('{"statusCode":429,"code":"rate_limited","message":"too many"}');
  expect(onError).toHaveBeenCalledExactlyOnceWith({ status: 429, code: 'rate_limited', message: 'too many' });
  expect(document.querySelector('iframe')).toBeNull();
});

it.each([['an unreadable document', null], ['a proxy error page', 'Bad Gateway'], ['JSON that is no error body', 'null']])('reports %s as unknown', (_name, text) => {
  const onError = begin();
  answer(text);
  expect(onError).toHaveBeenCalledWith(expect.objectContaining({ status: 0, code: 'unknown' }));
});

it('drops the frame of a download that started', () => {
  vi.useFakeTimers();
  begin();
  vi.advanceTimersByTime(10 * 60_000);
  expect(document.querySelector('iframe')).toBeNull();
});
