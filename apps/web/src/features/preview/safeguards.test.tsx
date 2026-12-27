import type { SyncItem } from '@synclet/shared';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import * as client from '@/lib/api';
import i18n from '@/lib/i18n';
import { syncItem } from '@/test/spaces';
import { highlight } from './highlight';
import { clearPreviewTokens } from './preview-url';
import { type PreviewSource, syncPreviewSource } from './source';
import { PreviewStage, viewerKey } from './viewers';

/** Previews show files of other people: nothing in them may run in the app. */
const HOSTILE = '<script>window.pwned = 1</script><img src=x onerror="window.pwned = 1"><svg onload="window.pwned = 1"></svg>';

beforeAll(async () => { await i18n.changeLanguage('en'); });
beforeEach(() => { clearPreviewTokens(); });
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

const source = (kind: PreviewSource['kind'], name: string, text: string, language?: string): PreviewSource => ({
  kind, name, size: text.length, mime: null, contentUrl: '/content', thumbnailUrl: () => null, rasterSafe: false, language,
  loadText: async () => ({ text, truncated: false, encoding: 'utf-8' }),
});

function expectInert(container: HTMLElement) {
  expect(container.querySelector('script, img, svg:not([aria-hidden]), iframe')).toBeNull();
  for (const el of container.querySelectorAll('*')) {
    for (const a of el.attributes) expect(a.name).not.toMatch(/^on/i);
  }
  expect('pwned' in window).toBe(false);
}

describe('syncPreviewSource', () => {
  beforeEach(() => { vi.spyOn(client, 'api').mockResolvedValue({ url: '/content?dt=t', token: 't' }); });
  const image = (name: string, thumbnail: boolean): SyncItem => syncItem({ id: `f_${name}`, name, preview: { kind: 'image', thumbnail } });

  it.each(['x.svg', 'X.SVG', 'x.png.svg', 'x.heic', 'x.tiff', 'x.bmp', 'png'])('never loads the original of %s as an image', async (name) => {
    const bare = await syncPreviewSource(image(name, false));
    expect(bare.rasterSafe).toBe(false);
    expect(viewerKey(bare)).toBe('none');
  });

  it('loads raster originals', async () => {
    expect((await syncPreviewSource(image('x.PNG', false))).rasterSafe).toBe(true);
  });
});

describe('highlight', () => {
  it.each([undefined, 'no-such-language', 'xml', 'typescript', 'php'])('escapes markup in the code (language %s)', (language) => {
    const div = document.createElement('div');
    div.innerHTML = highlight(HOSTILE, language);
    expectInert(div);
    expect(div.textContent).toBe(HOSTILE);
  });
});

describe('viewers with hostile files', () => {
  it.each([undefined, 'xml'])('code (language %s)', async (language) => {
    const { container } = render(<PreviewStage source={source('code', 'a.html', HOSTILE, language)} />);
    await waitFor(() => expect(container.querySelector('pre.hljs')).not.toBeNull());
    expectInert(container);
    expect(container.querySelector('code')!.textContent).toBe(HOSTILE);
  });

  it('code of another file is never shown under the new one', async () => {
    const { container, rerender } = render(<PreviewStage source={source('code', 'a.ts', 'const first = 1;', 'typescript')} />);
    await waitFor(() => expect(container.querySelector('pre.hljs')).not.toBeNull());
    const seen: (string | null)[] = [];
    const watch = new MutationObserver(() => seen.push([...container.querySelectorAll('.tabular-nums > div')].length + ':' + (container.querySelector('code')?.textContent ?? '')));
    watch.observe(container, { childList: true, subtree: true, characterData: true });
    rerender(<PreviewStage source={source('code', 'b.ts', 'const second = 2;\nlet x;', 'typescript')} />);
    await waitFor(() => expect(container.querySelector('pre.hljs')?.textContent).toContain('second'));
    watch.disconnect();
    expect(seen.filter((x) => x?.startsWith('2:') && x.includes('first'))).toEqual([]);
  });

  it('text', async () => {
    const { container } = render(<PreviewStage source={source('text', 'a.txt', HOSTILE)} />);
    expect(await screen.findByText(HOSTILE)).toBeInTheDocument();
    expectInert(container);
  });

  it('markdown', async () => {
    const { container } = render(<PreviewStage source={source('markdown', 'a.md', `# Title\n\n${HOSTILE}\n\n[link](javascript:alert(1))`)} />);
    expect(await screen.findByRole('heading', { name: 'Title' })).toBeInTheDocument();
    expectInert(container);
    expect(screen.getByText('link')).not.toHaveAttribute('href');
  });
});
