import { expect, type Page, test } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import { mkdir, readZip, row, signIn, upload } from './helpers';

test.use({ locale: 'de-DE' });

/** Clicks "Download (ZIP)" in the open item menu and returns the file name and the entries. */
async function downloadZip(page: Page) {
  const started = page.waitForEvent('download');
  await page.getByRole('menuitem', { name: 'Herunterladen (ZIP)' }).click();
  const download = await started;
  const entries = readZip(await readFile(await download.path()));
  return { name: download.suggestedFilename(), files: Object.fromEntries([...entries].filter(([n]) => !n.endsWith('/')).map(([n, b]) => [n, b.toString('utf8')])), names: [...entries.keys()] };
}

test('a single folder downloads as a ZIP with its subfolders (right-click and "⋯", list and grid)', async ({ page }) => {
  const { api } = await signIn(page, 'folderzip');
  const top = await mkdir(api, 'root', 'Urlaub Köln');
  const sub = await mkdir(api, top, 'Bilder');
  await mkdir(api, top, 'Leer');
  await upload(api, top, 'notiz.txt', 'hallo');
  await upload(api, sub, 'größe.txt', 'unterordner');
  await upload(api, 'root', 'daneben.txt', 'nicht im ZIP');
  await page.reload();

  const check = (zip: Awaited<ReturnType<typeof downloadZip>>) => {
    expect(zip.name).toBe('Urlaub Köln.zip');
    expect(zip.files).toEqual({ 'Urlaub Köln/notiz.txt': 'hallo', 'Urlaub Köln/Bilder/größe.txt': 'unterordner' });
    expect(zip.names).toContain('Urlaub Köln/Leer/');
  };

  await row(page, 'Urlaub Köln').click({ button: 'right' });
  check(await downloadZip(page));

  await row(page, 'Urlaub Köln').hover();
  await page.getByRole('button', { name: 'Aktionen für Urlaub Köln' }).click();
  check(await downloadZip(page));

  await page.getByRole('radio', { name: 'Raster' }).click();
  await expect(page.getByRole('radio', { name: 'Raster' })).toBeChecked();
  await page.getByTitle('Urlaub Köln', { exact: true }).first().click({ button: 'right' });
  check(await downloadZip(page));

  await page.getByTitle('daneben.txt', { exact: true }).first().click({ button: 'right' });
  await expect(page.getByRole('menuitem', { name: 'Herunterladen' })).toBeVisible();
  await expect(page.getByRole('menuitem', { name: 'Herunterladen (ZIP)' })).toHaveCount(0);
});
