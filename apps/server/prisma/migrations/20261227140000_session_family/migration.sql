-- Grace period for concurrent refreshes: one login may have several live sessions, ended together.
-- AlterEnum
ALTER TYPE "SessionRevokeReason" ADD VALUE 'reuse';

-- AlterTable
ALTER TABLE "Session" ADD COLUMN     "familyId" UUID;

-- CreateIndex
CREATE INDEX "Session_familyId_idx" ON "Session"("familyId");
