import { Inject, Injectable, Logger, type OnApplicationBootstrap } from '@nestjs/common';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { APP_CONFIG, AppConfig } from '../config';
import { PrismaService } from '../prisma/prisma.service';

const digest = (s: string) => createHash('sha256').update(s).digest();

/**
 * Proof that whoever creates the first administrator runs this server: SYNCLET_SETUP_TOKEN, or a random
 * token (new on every start) that is only shown in the server log. Without it, the first visitor of a
 * fresh instance could claim it.
 */
@Injectable()
export class SetupToken implements OnApplicationBootstrap {
  private readonly log = new Logger(SetupToken.name);
  readonly value: string;

  constructor(@Inject(APP_CONFIG) private readonly config: AppConfig, private readonly prisma: PrismaService) {
    this.value = config.setupToken ?? randomBytes(12).toString('hex');
  }

  async onApplicationBootstrap() {
    if (this.config.role !== 'server' || this.config.setupToken || (await this.prisma.user.count()) > 0) return;
    this.log.warn(`No account exists yet. Setup code for creating the administrator in the web app: ${this.value}`);
  }

  matches(token: string | null | undefined): boolean {
    return timingSafeEqual(digest((token ?? '').trim()), digest(this.value));
  }
}
