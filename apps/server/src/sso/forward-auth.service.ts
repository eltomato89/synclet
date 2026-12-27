import { Inject, Injectable, Logger } from '@nestjs/common';
import type { User } from '@prisma/client';
import { SyncError } from '../common/sync-error';
import { APP_CONFIG, AppConfig } from '../config';
import { cidrMatcher } from './net';
import { normalizeEmail, ProvisioningService } from './provisioning.service';
import { EffectiveForwardAuth, SsoSettingsService } from './sso-settings.service';

/**
 * Set by the bundled Caddy on every request, replacing whatever the client sent: `trusted` when its
 * own direct peer is in SYNCLET_FORWARD_AUTH_PROXIES, else `untrusted`. Every outside request
 * reaches the server from Caddy's address, so the peer check alone cannot tell them apart.
 */
export const PEER_MARKER = 'x-synclet-forward-auth-peer';
/** The names every version of the bundled Caddyfile removes from untrusted requests. */
const ALWAYS_STRIPPED = new Set(['remote-user', 'remote-email', 'remote-name', 'remote-groups']);

export interface ForwardRequest {
  headers: Record<string, string | string[] | undefined>;
  /** Direct TCP peer (never `req.ip`: X-Forwarded-For must not make a client "trusted"). */
  peer: string | undefined;
}

/** Proxies send UTF-8 bytes in headers; Node exposes them as latin1. Decode when valid UTF-8. */
function headerText(v: string): string {
  const utf8 = Buffer.from(v, 'latin1').toString('utf8');
  return utf8.includes('�') ? v : utf8;
}

/**
 * Forward-auth (trusted reverse proxy such as Authelia/Authentik outposts): identity headers are
 * honored only when the socket peer is inside `trustedProxies`.
 */
@Injectable()
export class ForwardAuthService {
  private readonly log = new Logger('ForwardAuth');

  constructor(
    private readonly settings: SsoSettingsService,
    private readonly provisioning: ProvisioningService,
    @Inject(APP_CONFIG) private readonly config: AppConfig,
  ) {}

  /**
   * Whether the identity headers of this request can only come from the authenticating proxy. Without
   * a marker (another proxy, or an older Caddyfile) that holds for the default names only; custom
   * names need the operator's word (SYNCLET_FORWARD_AUTH_CUSTOM_HEADERS_STRIPPED).
   */
  private headersVouchedFor(req: ForwardRequest, fa: EffectiveForwardAuth): boolean {
    const marker = req.headers[PEER_MARKER];
    if (marker !== undefined) return marker === 'trusted';
    const names = [fa.userHeader, fa.emailHeader, fa.nameHeader, fa.groupsHeader];
    if (this.config.forwardAuthCustomHeadersStripped || names.every((n) => ALWAYS_STRIPPED.has(n.toLowerCase()))) return true;
    this.log.warn('forward-auth with custom header names refused: the proxy in front of the server does not say that it strips them (see docs/single-sign-on.md)');
    return false;
  }

  async authenticate(req: ForwardRequest): Promise<User> {
    const fa = (await this.settings.effective()).forwardAuth;
    if (!fa) throw new SyncError('unauthorized', 'forward-auth disabled');
    if (!cidrMatcher(fa.trustedProxies)(req.peer)) {
      this.log.debug(`ignoring forward-auth request from untrusted peer ${req.peer}`);
      throw new SyncError('unauthorized');
    }
    if (!this.headersVouchedFor(req, fa)) throw new SyncError('unauthorized');
    const get = (name: string): string | null => {
      const v = req.headers[name.toLowerCase()]; // Node joins repeated custom headers with ', '
      const t = typeof v === 'string' ? headerText(v).trim() : '';
      return t ? t : null;
    };
    const subject = get(fa.userHeader);
    if (!subject || subject.length > 256) throw new SyncError('unauthorized');
    const groups = (get(fa.groupsHeader) ?? '').split(/[,|]/).map((g) => g.trim()).filter(Boolean);
    return this.provisioning.resolve(
      {
        provider: 'forward', subject,
        // The trusted proxy asserts the email; forward-auth never links accounts by email though.
        email: normalizeEmail(get(fa.emailHeader)), emailVerified: true,
        preferredUsername: subject, name: get(fa.nameHeader), groups,
      },
      fa,
    );
  }
}
