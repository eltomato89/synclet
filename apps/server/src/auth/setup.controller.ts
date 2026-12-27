import { Body, Controller, Get, HttpCode, Post, Req, Res } from '@nestjs/common';
import type { FastifyReply, FastifyRequest } from 'fastify';
import { z } from 'zod';
import { ipKey } from '../common/ip-key';
import { SyncError } from '../common/sync-error';
import { ZodPipe } from '../common/zod.pipe';
import { PrismaService } from '../prisma/prisma.service';
import { AuthService } from './auth.service';
import { replaceRefreshCookie } from './auth.controller';
import { RateLimits } from './rate-limit';
import { SetupToken } from './setup-token';
import { UsersService } from './users.service';

const SetupBody = z.object({
  setupToken: z.string().max(200).nullish(),
  username: z.string(),
  displayName: z.string().min(1).max(100),
  email: z.string().email().nullish(),
  password: z.string().min(10).max(200),
});

@Controller('setup')
export class SetupController {
  constructor(private readonly prisma: PrismaService, private readonly users: UsersService, private readonly auth: AuthService, private readonly limits: RateLimits, private readonly token: SetupToken) {}

  @Get('status')
  async status() {
    return { needsSetup: (await this.prisma.user.count()) === 0 };
  }

  @Post()
  @HttpCode(201)
  async setup(@Body(new ZodPipe(SetupBody)) body: z.infer<typeof SetupBody>, @Req() req: FastifyRequest, @Res({ passthrough: true }) reply: FastifyReply) {
    this.limits.takeIp(ipKey(req.ip), reply);
    if ((await this.prisma.user.count()) > 0) throw new SyncError('setup_done', 'setup already completed');
    const { setupToken, ...input } = body;
    if (!this.token.matches(setupToken)) throw new SyncError('forbidden', 'wrong setup token (see the server log or SYNCLET_SETUP_TOKEN)');
    const user = await this.users.create({ ...input, role: 'admin', adoptExistingFolder: 'if-present', firstUserOnly: true });
    const { access, refreshToken } = await this.auth.issueLogin(user, req.headers['user-agent']);
    await replaceRefreshCookie(this.auth, req, reply, refreshToken);
    return access;
  }
}
