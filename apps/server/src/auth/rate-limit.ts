import { Injectable } from '@nestjs/common';
import type { FastifyReply } from 'fastify';
import { SyncError } from '../common/sync-error';
import { hashToken } from './crypto';

export interface RateLimiterOptions {
  capacity: number;
  refillPerSec: number;
  /** LRU bound on tracked keys (default 10 000). */
  maxKeys?: number;
}

/** Longer keys are stored as their SHA-256, so `maxKeys` also bounds the memory. */
const MAX_KEY_LENGTH = 128;
const bucketKey = (key: string) => (key.length > MAX_KEY_LENGTH ? `sha256:${hashToken(key)}` : key);

/** In-memory token bucket per key. Least recently used keys are evicted beyond `maxKeys`. */
export class RateLimiter {
  private readonly buckets = new Map<string, { tokens: number; at: number }>();
  private readonly maxKeys: number;

  constructor(private readonly opts: RateLimiterOptions, private readonly now: () => number = Date.now) {
    this.maxKeys = opts.maxKeys ?? 10_000;
  }

  /** Consumes one token; false when the bucket is empty. */
  take(rawKey: string): boolean {
    const key = bucketKey(rawKey);
    const now = this.now();
    const b = this.buckets.get(key) ?? { tokens: this.opts.capacity, at: now };
    b.tokens = Math.min(this.opts.capacity, b.tokens + ((now - b.at) / 1000) * this.opts.refillPerSec);
    b.at = now;
    this.buckets.delete(key); // re-insert: Map order = recency
    this.buckets.set(key, b);
    while (this.buckets.size > this.maxKeys) this.buckets.delete(this.buckets.keys().next().value as string);
    if (b.tokens < 1) return false;
    b.tokens -= 1;
    return true;
  }

  reset(key: string): void { this.buckets.delete(bucketKey(key)); }

  /** Seconds until the next token is available for `key` (0 when one is available now). */
  retryAfterSec(key: string): number {
    const b = this.buckets.get(bucketKey(key));
    if (!b) return 0;
    const tokens = Math.min(this.opts.capacity, b.tokens + ((this.now() - b.at) / 1000) * this.opts.refillPerSec);
    return tokens >= 1 ? 0 : Math.ceil((1 - tokens) / this.opts.refillPerSec);
  }
}

/** Shared limiters for unauthenticated endpoints (login, setup, public share password checks). */
@Injectable()
export class RateLimits {
  /** Per client IP, every attempt (CPU guard): 10 burst, one more per 6 s. */
  readonly ip = new RateLimiter({ capacity: 10, refillPerSec: 1 / 6 });
  /** Per (client IP + normalized login), failed password checks only: 10 burst, one more per 30 s. */
  readonly login = new RateLimiter({ capacity: 10, refillPerSec: 1 / 30 });
  /** Per normalized login, whatever the number of clients: 20 burst, one more per 60 s; a success resets it. */
  readonly account = new RateLimiter({ capacity: 20, refillPerSec: 1 / 60 });
  /** Per client IP, refresh cookies the server does not know (`/auth/refresh`, `/auth/logout`): 60 burst, one more per s. */
  readonly unknownSession = new RateLimiter({ capacity: 60, refillPerSec: 1 });
  /** (client IP + login) pairs that signed in, most recent last: guessing from elsewhere never locks them out. */
  private readonly known = new Map<string, true>();

  /**
   * Checks the buckets of a password login before the (expensive) password check, or throws 429.
   * Report the outcome with `failed()` (wrong password) or `succeeded()`.
   */
  passwordLogin(client: string, rawLogin: string, reply: FastifyReply): { failed(): void; succeeded(): void } {
    this.takeIp(client, reply);
    const login = rawLogin.trim().toLowerCase();
    // Keyed by IP too, so one attacker cannot lock a victim's login name out for everybody else.
    const key = `${client}|${login}`;
    if (this.login.retryAfterSec(key) > 0) throw this.limited(this.login, key, reply);
    const knownKey = hashToken(key);
    // Taken up front, so parallel guesses count as well.
    if (!this.known.has(knownKey) && !this.account.take(login)) throw this.limited(this.account, login, reply);
    return {
      failed: () => { this.login.take(key); },
      succeeded: () => {
        this.login.reset(key);
        this.account.reset(login);
        this.known.delete(knownKey);
        this.known.set(knownKey, true);
        if (this.known.size > 10_000) this.known.delete(this.known.keys().next().value as string);
      },
    };
  }

  /** Throws 429 rate_limited (and sets Retry-After) when the per-IP bucket is empty. `ip` is an `ipKey()`. */
  takeIp(ip: string, reply: FastifyReply): void {
    if (!this.ip.take(ip)) throw this.limited(this.ip, ip, reply);
  }

  /**
   * Guards the session lookup of a refresh cookie, or throws 429 (the browser keeps its cookie and
   * tries again later). Call `unknown()` when the token was refused: valid ones are never counted, so
   * many people or tabs behind one address do not use up anything.
   */
  sessionToken(ip: string, reply: FastifyReply): { unknown(): void } {
    if (this.unknownSession.retryAfterSec(ip) > 0) throw this.limited(this.unknownSession, ip, reply);
    return { unknown: () => { this.unknownSession.take(ip); } };
  }

  limited(limiter: RateLimiter, key: string, reply: FastifyReply): SyncError {
    reply.header('Retry-After', String(Math.max(1, limiter.retryAfterSec(key))));
    return new SyncError('rate_limited', 'too many attempts, try again later');
  }
}
