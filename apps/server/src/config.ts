import { parseCidr } from './sso/net';

export const APP_CONFIG = Symbol('APP_CONFIG');

export interface AppConfig {
  dataRoot: string;
  metaRoot: string;
  /** Parent of the team folders (each direct subfolder is a team space). Missing = no team spaces. */
  teamsRoot: string;
  /** Parent of the external storages (each direct subfolder, usually a mount, is a space). Missing = none. */
  storageRoot: string;
  port: number;
  background: boolean;
  watch: boolean;
  scanIntervalSec: number;
  tombstoneWindowSec: number;
  journalRetentionDays: number;
  /** Refuse to empty a user root holding more live root items than this (0 = no limit). */
  massDeleteThreshold: number;
  maxUploadBytes: number;
  publicUrl: string | null;
  /** Required by POST /api/setup; null = generated at start and logged. */
  setupToken: string | null;
  /** Encrypts the signing secret in the database; null = the key file in metaRoot. */
  secretKey: string | null;
  /** Secure flag of cookies; null = decided per request (see common/secure-cookie.ts). */
  secureCookies: boolean | null;
  /**
   * Trust X-Forwarded-For (client IP for rate limiting): `true` = from every peer, only behind a proxy
   * that replaces the header (the bundled Caddy); a list = the addresses of proxies that append to it.
   */
  trustProxy: boolean | string[];
  /** Days a trashed item is kept before purge (0 = never). */
  trashRetentionDays: number;
  /** Postgres text search configuration for full-text search ('simple' = no stemming). */
  searchLanguage: string;
  workerConcurrency: number;
  /** Files above this size get no derivative (thumbnail / extracted text). */
  previewMaxBytes: number;
  /** Keep superseded file contents as versions (off by default). */
  versions: boolean;
  /** Cap for the stored version bytes of each space (0 = unlimited). */
  versionsMaxBytes: number;
  /**
   * Browser-facing Document Server URL, e.g. https://files.example.com/documentserver or
   * https://office.example.com (null = office disabled).
   */
  officeUrl: string | null;
  officeJwtSecret: string | null;
  /** This server as seen by the Document Server. */
  officeApiUrl: string;
  /** Document Server as seen by this server. */
  officeInternalUrl: string;
  /** Ignore OIDC/forward-auth and allow password login for everyone (`1`, `true`, `on`, `yes`, ...). */
  ssoEmergency: boolean;
  /**
   * Accept an `http://` OIDC issuer whose host is loopback/private (test and lab setups only).
   * Without it, issuers must use https.
   */
  ssoAllowHttpIssuer: boolean;
  /**
   * The operator's own proxy strips the custom forward-auth header names from client requests. Only
   * needed when that proxy does not send the peer marker of the bundled Caddy (see ForwardAuthService).
   */
  forwardAuthCustomHeadersStripped: boolean;
  /** Interval of the `: ping` comment on SSE event streams; the token is re-checked before each ping. */
  eventsPingSeconds: number;
  /** Version baked into the image (`1.2.3`, `edge`, ...); `dev` for source builds. */
  buildVersion: string;
  /** Git commit the image was built from (null when unknown). */
  buildRevision: string | null;
  /** Ask GitHub for the latest release (admin status). Off = no outbound request at all. */
  updateCheck: boolean;
  /** `owner/repo` whose releases are checked (forks override it). */
  updateRepo: string;
  /** Process role; set by the entrypoint, not by the environment. */
  role: 'server' | 'worker';
}

// Empty values (compose passes `${VAR:-}`) mean "use the default".
const bool = (v: string | undefined, dflt: boolean) => {
  const t = v?.trim();
  return t === undefined || t === '' ? dflt : !['0', 'false', 'off', 'no'].includes(t.toLowerCase());
};
/** A number as typed: without surrounding spaces or a trailing ` # comment` (systemd and Docker env files keep both). */
const bare = (v: string | undefined) => v?.replace(/\s#.*$/, '').trim();
/** On, off, or a comma-separated list of proxy addresses (`a.b.c.d`, `a.b.c.d/n`, IPv6 alike). */
const trustProxy = (raw: string | undefined): boolean | string[] => {
  const v = bare(raw)?.toLowerCase();
  if (v === undefined || v === '') return false;
  if (['1', 'true', 'on', 'yes'].includes(v)) return true;
  if (['0', 'false', 'off', 'no'].includes(v)) return false;
  return v.split(',').map((entry) => {
    const c = parseCidr(entry);
    if (!c) throw new Error(`SYNCLET_TRUST_PROXY must be on, off or the addresses of the proxies (e.g. 192.168.1.10/32), got "${raw}"`);
    return `${c.address}/${c.prefix}`;
  });
};
const UNITS = { days: /^(d|days?)$/i, seconds: /^(s|secs?|seconds?)$/i };
/**
 * A whole number; anything else stops the start with the name of the variable, instead of a NaN or
 * a number that was never meant (`1e3` = 1, `1d` = 1 second). The setting's own unit may follow.
 * Values below `min` are refused, or raised to it with `raise`; values above `max` are lowered to it.
 */
const int = (name: string, raw: string | undefined, dflt: number, o: { unit?: keyof typeof UNITS; min?: number; raise?: boolean; max?: number } = {}) => {
  const v = bare(raw);
  if (v === undefined || v === '') return dflt;
  const m = /^([+-]?\d+)(?:\.0*)?\s*([a-z]*)$/i.exec(v);
  const n = m && (m[2] === '' || (o.unit && UNITS[o.unit].test(m[2]))) ? Number(m[1]) : NaN;
  const min = o.min ?? 0;
  if (Number.isNaN(n) || (n < min && !o.raise)) throw new Error(`${name} must be a whole number${o.unit ? ` of ${o.unit}` : ''} (digits only, e.g. ${dflt}), got "${raw}"`);
  return Math.min(Math.max(n, min), o.max ?? Number.MAX_SAFE_INTEGER);
};
const port = (name: string, raw: string | undefined, dflt: number) => {
  const n = int(name, raw, dflt);
  if (n > 65535) throw new Error(`${name} must be a whole number from 0 to 65535, got "${raw}"`);
  return n;
};
/** Longest delay of a Node timer (a longer one fires at once). */
const MAX_TIMER_SEC = Math.floor((2 ** 31 - 1) / 1000);
/** "For ever": far enough, and still a valid date before and after today. */
const MAX_DAYS = 365_000;
/**
 * A plain byte count (digits only). Suffixes such as `50G` are refused instead of being read as
 * 50 bytes; the bundled Caddy, which uses SYNCLET_MAX_UPLOAD_BYTES in its config, cannot parse
 * them either.
 */
const byteCount = (name: string, v: string | undefined, dflt: number) => {
  if (v === undefined || v === '') return dflt;
  if (!/^\d+$/.test(v)) throw new Error(`${name} must be a plain number of bytes (digits only, e.g. 53687091200), got "${v}"`);
  return Number(v);
};

const repoSlug = (v: string | undefined) => {
  if (v === undefined || v === '') return 'eltomato89/synclet';
  if (!/^[\w.-]+\/[\w.-]+$/.test(v)) throw new Error(`SYNCLET_UPDATE_REPO must look like owner/repo, got "${v}"`);
  return v;
};

/** A secret set by the admin; a short one could be guessed offline. */
const longSecret = (name: string, raw: string | undefined): string | null => {
  if (!raw) return null;
  if (raw.length < 32) throw new Error(`${name} must have at least 32 characters (openssl rand -hex 32)`);
  return raw;
};

/**
 * OFFICE_URL, only together with OFFICE_JWT_SECRET (compose always passes a default URL below
 * SYNCLET_PUBLIC_URL; without the secret office editing is off). It must be an absolute http(s)
 * URL; it is returned without trailing slash and with repeated slashes collapsed (a
 * SYNCLET_PUBLIC_URL ending in "/" plus "/documentserver").
 */
const officeUrl = (raw: string | undefined, secret: string | undefined): string | null => {
  if (!raw || !secret) return null;
  const invalid = () => new Error(`OFFICE_URL must be an absolute http(s) URL such as https://files.example.com/documentserver, got "${raw}" (set SYNCLET_PUBLIC_URL or SYNCLET_OFFICE_PUBLIC_URL)`);
  let u: URL;
  try { u = new URL(raw); } catch { throw invalid(); }
  if ((u.protocol !== 'http:' && u.protocol !== 'https:') || u.username || u.password || u.search || u.hash) throw invalid();
  return `${u.origin}${u.pathname.replace(/\/{2,}/g, '/').replace(/\/+$/, '')}`;
};

export function loadConfig(env: NodeJS.ProcessEnv = process.env): AppConfig {
  const publicUrl = env.SYNCLET_PUBLIC_URL || null;
  return {
    dataRoot: env.SYNCLET_DATA_ROOT ?? '/data',
    metaRoot: env.SYNCLET_META_ROOT ?? '/meta',
    teamsRoot: env.SYNCLET_TEAMS_ROOT || '/teams',
    storageRoot: env.SYNCLET_STORAGE_ROOT || '/storage',
    port: port('PORT', env.PORT, 3000),
    background: bool(env.SYNCLET_BACKGROUND, true),
    watch: bool(env.SYNCLET_WATCH, true),
    scanIntervalSec: int('SYNCLET_SCAN_INTERVAL', env.SYNCLET_SCAN_INTERVAL, bool(env.SYNCLET_WATCH, true) ? 900 : 120, { unit: 'seconds', max: MAX_TIMER_SEC }),
    tombstoneWindowSec: int('SYNCLET_TOMBSTONE_WINDOW', env.SYNCLET_TOMBSTONE_WINDOW, 3600, { unit: 'seconds', raise: true, max: MAX_DAYS * 24 * 3600 }),
    journalRetentionDays: int('SYNCLET_JOURNAL_RETENTION_DAYS', env.SYNCLET_JOURNAL_RETENTION_DAYS, 30, { unit: 'days', max: MAX_DAYS }),
    massDeleteThreshold: int('SYNCLET_MASS_DELETE_THRESHOLD', env.SYNCLET_MASS_DELETE_THRESHOLD, 25, { raise: true }),
    maxUploadBytes: byteCount('SYNCLET_MAX_UPLOAD_BYTES', env.SYNCLET_MAX_UPLOAD_BYTES, 50 * 1024 ** 3),
    publicUrl,
    secretKey: longSecret('SYNCLET_SECRET_KEY', env.SYNCLET_SECRET_KEY),
    setupToken: env.SYNCLET_SETUP_TOKEN?.trim() || null,
    secureCookies: env.SYNCLET_SECURE_COOKIES ? bool(env.SYNCLET_SECURE_COOKIES, false) : publicUrl?.startsWith('https://') ? true : null,
    trustProxy: trustProxy(env.SYNCLET_TRUST_PROXY),
    trashRetentionDays: int('SYNCLET_TRASH_RETENTION_DAYS', env.SYNCLET_TRASH_RETENTION_DAYS, 30, { unit: 'days', raise: true, max: MAX_DAYS }),
    searchLanguage: env.SYNCLET_SEARCH_LANGUAGE || 'simple',
    workerConcurrency: int('SYNCLET_WORKER_CONCURRENCY', env.SYNCLET_WORKER_CONCURRENCY, 2, { min: 1, raise: true }),
    previewMaxBytes: byteCount('SYNCLET_PREVIEW_MAX_BYTES', bare(env.SYNCLET_PREVIEW_MAX_BYTES), 2 * 1024 ** 3),
    versions: bool(env.SYNCLET_VERSIONS, false),
    versionsMaxBytes: byteCount('SYNCLET_VERSIONS_MAX_BYTES', bare(env.SYNCLET_VERSIONS_MAX_BYTES), 0),
    officeUrl: officeUrl(env.OFFICE_URL, env.OFFICE_JWT_SECRET),
    officeJwtSecret: longSecret('OFFICE_JWT_SECRET', env.OFFICE_JWT_SECRET),
    officeApiUrl: env.OFFICE_API_URL || 'http://server:3000/api',
    officeInternalUrl: env.OFFICE_INTERNAL_URL || 'http://office',
    ssoEmergency: bool(env.SYNCLET_SSO_EMERGENCY, false),
    ssoAllowHttpIssuer: env.SYNCLET_SSO_ALLOW_HTTP_ISSUER === '1',
    forwardAuthCustomHeadersStripped: bool(env.SYNCLET_FORWARD_AUTH_CUSTOM_HEADERS_STRIPPED, false),
    eventsPingSeconds: int('SYNCLET_EVENTS_PING_SECONDS', env.SYNCLET_EVENTS_PING_SECONDS, 25, { unit: 'seconds', min: 1, raise: true, max: MAX_TIMER_SEC }),
    buildVersion: env.SYNCLET_BUILD_VERSION?.trim() || 'dev',
    buildRevision: env.SYNCLET_BUILD_REVISION?.trim() || null,
    updateCheck: bool(env.SYNCLET_UPDATE_CHECK, true),
    updateRepo: repoSlug(env.SYNCLET_UPDATE_REPO),
    role: 'server',
  };
}
