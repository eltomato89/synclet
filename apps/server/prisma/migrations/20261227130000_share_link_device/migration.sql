-- Device whose token created or last rotated a share link: revoking the device revokes the link.
-- AlterTable
ALTER TABLE "ShareLink" ADD COLUMN     "deviceId" UUID;

-- CreateIndex
CREATE INDEX "ShareLink_deviceId_idx" ON "ShareLink"("deviceId");
