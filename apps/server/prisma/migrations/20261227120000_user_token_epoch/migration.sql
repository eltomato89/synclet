-- Ends access/download tokens together with the sessions (password reset, "revoke all sessions").
-- AlterTable
ALTER TABLE "User" ADD COLUMN     "tokenEpoch" INTEGER NOT NULL DEFAULT 0;
