import { Inject, Injectable, Logger, type OnApplicationBootstrap } from '@nestjs/common';
import { APP_CONFIG, AppConfig } from '../config';
import { PrismaService } from '../prisma/prisma.service';

/**
 * Users whose names differ in case only, from a version that did not rule them out. The migration
 * then leaves out the unique index and warns in the PostgreSQL log only, so the server repeats it
 * at every start until one of the users is gone.
 */
@Injectable()
export class UsernameCaseCheck implements OnApplicationBootstrap {
  private readonly log = new Logger(UsernameCaseCheck.name);

  constructor(@Inject(APP_CONFIG) private readonly config: AppConfig, private readonly prisma: PrismaService) {}

  async onApplicationBootstrap() {
    if (this.config.role !== 'server') return;
    const rows = await this.prisma.$queryRaw<{ names: string[] }[]>`
      SELECT array_agg("username" ORDER BY "username") AS names FROM "User" GROUP BY LOWER("username") HAVING COUNT(*) > 1`;
    for (const { names } of rows) {
      this.log.warn(`Users whose names differ in case only: ${names.join(', ')}. Signing in by name reaches only one of them; keep one of these users and delete the others.`);
    }
  }
}
