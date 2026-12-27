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
  /** Trust X-Forwarded-For (client IP for rate limiting). Only behind a reverse proxy that sets it. */
  trustProxy: boolean;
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
const int = (v: string | undefined, dflt: number) => (v === undefined || v === '' ? dflt : Number.parseInt(v, 10));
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

/** At least 1 s (0 and negative values mean 1 s); unparsable values fall back to 25 s. */
const pingSeconds = (v: number) => (Number.isFinite(v) ? Math.max(1, v) : 25);

export function loadConfig(env: NodeJS.ProcessEnv = process.env): AppConfig {
  const publicUrl = env.SYNCLET_PUBLIC_URL || null;
  return {
    dataRoot: env.SYNCLET_DATA_ROOT ?? '/data',
    metaRoot: env.SYNCLET_META_ROOT ?? '/meta',
    teamsRoot: env.SYNCLET_TEAMS_ROOT || '/teams',
    storageRoot: env.SYNCLET_STORAGE_ROOT || '/storage',
    port: int(env.PORT, 3000),
    background: bool(env.SYNCLET_BACKGROUND, true),
    watch: bool(env.SYNCLET_WATCH, true),
    scanIntervalSec: int(env.SYNCLET_SCAN_INTERVAL, bool(env.SYNCLET_WATCH, true) ? 900 : 120),
    tombstoneWindowSec: int(env.SYNCLET_TOMBSTONE_WINDOW, 3600),
    journalRetentionDays: int(env.SYNCLET_JOURNAL_RETENTION_DAYS, 30),
    massDeleteThreshold: int(env.SYNCLET_MASS_DELETE_THRESHOLD, 25),
    maxUploadBytes: byteCount('SYNCLET_MAX_UPLOAD_BYTES', env.SYNCLET_MAX_UPLOAD_BYTES, 50 * 1024 ** 3),
    publicUrl,
    secretKey: longSecret('SYNCLET_SECRET_KEY', env.SYNCLET_SECRET_KEY),
    setupToken: env.SYNCLET_SETUP_TOKEN?.trim() || null,
    secureCookies: env.SYNCLET_SECURE_COOKIES ? bool(env.SYNCLET_SECURE_COOKIES, false) : publicUrl?.startsWith('https://') ? true : null,
    trustProxy: bool(env.SYNCLET_TRUST_PROXY, false),
    trashRetentionDays: int(env.SYNCLET_TRASH_RETENTION_DAYS, 30),
    searchLanguage: env.SYNCLET_SEARCH_LANGUAGE || 'simple',
    workerConcurrency: int(env.SYNCLET_WORKER_CONCURRENCY, 2),
    previewMaxBytes: byteCount('SYNCLET_PREVIEW_MAX_BYTES', env.SYNCLET_PREVIEW_MAX_BYTES, 2 * 1024 ** 3),
    versions: bool(env.SYNCLET_VERSIONS, false),
    versionsMaxBytes: byteCount('SYNCLET_VERSIONS_MAX_BYTES', env.SYNCLET_VERSIONS_MAX_BYTES, 0),
    officeUrl: officeUrl(env.OFFICE_URL, env.OFFICE_JWT_SECRET),
    officeJwtSecret: longSecret('OFFICE_JWT_SECRET', env.OFFICE_JWT_SECRET),
    officeApiUrl: env.OFFICE_API_URL || 'http://server:3000/api',
    officeInternalUrl: env.OFFICE_INTERNAL_URL || 'http://office',
    ssoEmergency: bool(env.SYNCLET_SSO_EMERGENCY, false),
    ssoAllowHttpIssuer: env.SYNCLET_SSO_ALLOW_HTTP_ISSUER === '1',
    forwardAuthCustomHeadersStripped: bool(env.SYNCLET_FORWARD_AUTH_CUSTOM_HEADERS_STRIPPED, false),
    eventsPingSeconds: pingSeconds(int(env.SYNCLET_EVENTS_PING_SECONDS, 25)),
    buildVersion: env.SYNCLET_BUILD_VERSION?.trim() || 'dev',
    buildRevision: env.SYNCLET_BUILD_REVISION?.trim() || null,
    updateCheck: bool(env.SYNCLET_UPDATE_CHECK, true),
    updateRepo: repoSlug(env.SYNCLET_UPDATE_REPO),
    role: 'server',
  };
}
