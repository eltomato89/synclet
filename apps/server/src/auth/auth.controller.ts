import { Body, Controller, Get, HttpCode, Post, Req, Res, UseGuards } from '@nestjs/common';
import type { FastifyReply, FastifyRequest } from 'fastify';
import { z } from 'zod';
import { ipKey } from '../common/ip-key';
import { secureCookie } from '../common/secure-cookie';
import { SyncError } from '../common/sync-error';
import type { AuthUser } from '../common/types';
import { ZodPipe } from '../common/zod.pipe';
import { PrismaService } from '../prisma/prisma.service';
import { AuthGuard } from './auth.guard';
import { AuthService, REFRESH_COOKIE, REFRESH_TTL_MS } from './auth.service';
import { CurrentUser } from './current-user.decorator';
import { RateLimits } from './rate-limit';
import { UsersService } from './users.service';

export function setRefreshCookie(reply: FastifyReply, token: string, secure: boolean) {
  reply.setCookie(REFRESH_COOKIE, token, { path: '/api/auth', httpOnly: true, sameSite: 'strict', secure, maxAge: REFRESH_TTL_MS / 1000 });
}

/**
 * A new login in this browser (password, setup, forward-auth, OIDC): ends the session of the
 * refresh cookie the browser still sent (and of any token hashes carried along, e.g. through the
 * OIDC flow cookie), then sets the new cookie. Otherwise the replaced session would stay active
 * for 30 days with a token no client holds any more.
 */
export async function replaceRefreshCookie(auth: AuthService, req: FastifyRequest, reply: FastifyReply, token: string, previousHashes: string[] = []) {
  await auth.logout(req.cookies[REFRESH_COOKIE]);
  for (const h of previousHashes) await auth.revokeByHash(h);
  setRefreshCookie(reply, token, secureCookie(auth.config, req));
}

// Same bounds as the app login: the login becomes a limiter key and a query parameter, the password argon2 input.
const LoginBody = z.object({ login: z.string().min(1).max(320), password: z.string().min(1).max(1024) });

@Controller('auth')
export class AuthController {
  constructor(private readonly auth: AuthService, private readonly prisma: PrismaService, private readonly users: UsersService, private readonly limits: RateLimits) {}

  @Post('login')
  @HttpCode(200)
  async login(@Body(new ZodPipe(LoginBody)) body: z.infer<typeof LoginBody>, @Req() req: FastifyRequest, @Res({ passthrough: true }) reply: FastifyReply) {
    // IPv6 by /64: rotating addresses within one network gains nothing
    const attempt = this.limits.passwordLogin(ipKey(req.ip), body.login, reply);
    let result;
    try {
      result = await this.auth.login(body.login, body.password, req.headers['user-agent']);
    } catch (e) {
      if (e instanceof SyncError && e.code === 'unauthorized') attempt.failed();
      throw e;
    }
    const { access, refreshToken } = result;
    attempt.succeeded();
    await replaceRefreshCookie(this.auth, req, reply, refreshToken);
    return access;
  }

  @Post('refresh')
  @HttpCode(200)
  async refresh(@Req() req: FastifyRequest, @Res({ passthrough: true }) reply: FastifyReply) {
    const token = req.cookies[REFRESH_COOKIE];
    if (!token) throw new SyncError('unauthorized');
    const lookup = this.limits.sessionToken(ipKey(req.ip), reply);
    const { access, refreshToken } = await this.auth.refresh(token, req.headers['user-agent']).catch((e) => {
      if (e instanceof SyncError && e.code === 'unauthorized') lookup.unknown();
      throw e;
    });
    setRefreshCookie(reply, refreshToken, secureCookie(this.auth.config, req));
    return access;
  }

  @Post('logout')
  @HttpCode(204)
  async logout(@Req() req: FastifyRequest, @Res({ passthrough: true }) reply: FastifyReply) {
    const token = req.cookies[REFRESH_COOKIE];
    if (token) {
      const lookup = this.limits.sessionToken(ipKey(req.ip), reply);
      if (!(await this.auth.logout(token))) lookup.unknown();
    }
    reply.clearCookie(REFRESH_COOKIE, { path: '/api/auth' });
  }

  @Get('me')
  @UseGuards(AuthGuard)
  async me(@CurrentUser() user: AuthUser) {
    return this.users.toPublic(await this.prisma.user.findUniqueOrThrow({ where: { id: user.id } }));
  }
}
