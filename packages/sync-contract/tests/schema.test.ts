import { describe, expect, it } from 'vitest';
import { contract } from '../src/context.js';
import { doc, lenient, schemaErrors } from '../src/schema.js';

const { api } = contract();

// Guards the guard: the response validator must reject fields openapi.yaml does not document.
describe('schema validator', () => {
  it('rejects undocumented fields (strict mode) and wrong types', async () => {
    const root = (await api.get('/sync/v1/items/root')).json();
    expect(schemaErrors('SyncItem', root)).toBe('');
    if (lenient) {
      expect(schemaErrors('SyncItem', { ...root, path: '/x' })).toBe('');
    } else {
      expect(schemaErrors('SyncItem', { ...root, path: '/x' })).toMatch(/unevaluated/);
      expect(schemaErrors('SyncItem', { ...root, capabilities: { ...root.capabilities, share: true } })).toMatch(/unevaluated/);
      expect(schemaErrors('SyncChange', { op: 'delete', id: 'root', item: root })).not.toBe('');
    }
    expect(schemaErrors('SyncItem', { ...root, size: '0' })).toMatch(/integer/);
    expect(schemaErrors('SyncChange', { op: 'remove', id: 'root' })).not.toBe('');
  });
});

// Answers that need two file systems or a full disk, so the live suite cannot provoke them
// (the server side is covered by apps/server/src/files/cross-space-move.e2e.spec.ts).
describe('documented responses', () => {
  const described = (path: string, method: string, status: string) => {
    const r = doc.paths[path]?.[method]?.responses[status];
    return r?.$ref ? doc.components.responses[r.$ref.split('/').pop()!]?.description : r?.description;
  };

  it('PATCH /items/{id}: 409 is name_conflict or conflict, 507 insufficient_storage', () => {
    expect(described('/sync/v1/items/{id}', 'patch', '409')).toMatch(/`name_conflict`.*`conflict`/s);
    expect(described('/sync/v1/items/{id}', 'patch', '507')).toMatch(/`insufficient_storage`/);
  });

  it('PATCH /uploads/{uploadId}: completion can also answer 403, 412 and 503', () => {
    expect(described('/sync/v1/uploads/{uploadId}', 'patch', '403')).toMatch(/`forbidden`/);
    expect(described('/sync/v1/uploads/{uploadId}', 'patch', '412')).toMatch(/`conflict`/);
    expect(described('/sync/v1/uploads/{uploadId}', 'patch', '503')).toMatch(/`space_unavailable`/);
  });
});
