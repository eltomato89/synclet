import type { FastifyRequest } from 'fastify';
import type { AppConfig } from '../config';

/**
 * Secure flag for a cookie set in answer to `req`: as configured (SYNCLET_SECURE_COOKIES, or an https
 * SYNCLET_PUBLIC_URL), otherwise when the browser uses https. `req.protocol` reads X-Forwarded-Proto
 * only with `trustProxy` (the bundled Caddy).
 */
export function secureCookie(config: Pick<AppConfig, 'secureCookies'>, req: FastifyRequest): boolean {
  return config.secureCookies ?? req.protocol === 'https';
}
