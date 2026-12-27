-- Subtree queries (everything below a folder) read a range of paths in byte order; the database's own
-- collation cannot give that range, so they scanned the whole table. Raw SQL, not modeled in
-- schema.prisma (partial index; see the header comment there).
CREATE INDEX "Item_subtree_idx" ON "Item" ("spaceId", path COLLATE "C") WHERE "deletedAt" IS NULL;

-- Lookups of one path only concern live items and use the unique index "Item_space_path_live_key".
-- DropIndex
DROP INDEX "Item_spaceId_path_idx";
