import { Prisma } from '@prisma/client';

/**
 * SQL condition on `path`: strictly below the folder `folderPath` (at any depth). In byte order (COLLATE "C")
 * everything starting with `<folder>/` lies between `<folder>/` and `<folder>0`, as '0' follows '/'. Unlike LIKE
 * nothing needs escaping, and the partial index "Item_subtree_idx" serves it for live items ("deletedAt" IS NULL).
 */
export function pathBelow(folderPath: string): Prisma.Sql {
  return Prisma.sql`(path COLLATE "C" >= ${`${folderPath}/`} AND path COLLATE "C" < ${`${folderPath}0`})`;
}
