# Installing and updating

The short version is in the [README](../README.md#get-started). The details:

## Requirements

A 64-bit Linux machine or NAS (amd64 or arm64) with Docker and Docker Compose. The values are for Synclet alone; add what else runs on the machine.

| | Minimum | Recommended | Recommended with Office |
|---|---|---|---|
| **Processor** | 2 cores | 4 cores | 4 cores |
| **Memory** | 2 GB | 4 GB | 8 GB |
| **Disk space** for Synclet itself | 1.3 GB (0.4 GB download) | 1.3 GB (0.4 GB download) | 4.4 GB (1.5 GB download) |

These are guide values, not hard limits. What they depend on:

- **Memory:** idle, Synclet without Office takes about 250 MB. Creating previews takes the most: with 4K videos and 48-megapixel photos we measured about 1 GB for the whole stack. [`SYNCLET_WORKER_CONCURRENCY=1`](configuration.md) lowers that on small machines.
- **Office** needs about 4 GB of free memory on top; see [Office](office.md#office-euro-office-editing). Without Office you do not need to plan for it.
- **Disk space:** the table shows the unpacked images, PostgreSQL included. Newer Docker versions may also keep the downloaded, compressed data and then show the sum of both. Your files come on top, and a little for what Synclet keeps about them: previews, the trash, optional file versions (all in `SYNCLET_META`) and the database (1 to 2 GB for 500,000 files). During an update the old and new images exist side by side; `docker image prune -a` removes all images that no container uses, also those of other apps.

## Updating

Image tags: `X.Y.Z` (a release), `X.Y` (the newest patch release of that line), `latest` (the newest release) and `edge` (the latest image build from `main`, untested). Set `SYNCLET_VERSION` in `.env` to the version you want (recommended: a pinned release instead of `latest`), then:

```bash
docker compose pull
docker compose up -d
```

The server migrates the database on start. Downgrading after a migration is not supported, so back up the database before updating if you want a way back. If the release notes say that `compose.yml` changed, download it again (for a pinned release from its tag, e.g. `https://raw.githubusercontent.com/eltomato89/synclet/v1.2.3/deploy/compose.yml`).

**With Office on its own subdomain (`compose.office.yml`):** the office container moved into `compose.yml`. Download the new `compose.office.yml` together with the new `compose.yml` (a new `compose.yml` with the old `compose.office.yml` fails with "depends on undefined service office"), or switch to the default `/documentserver` setup; see [Upgrading from the subdomain-only setup](office.md#office-euro-office-editing).

## Backup

Back up these together, in this order:

1. The database: `docker compose exec -T postgres pg_dump -U synclet synclet > synclet.sql`
2. `SYNCLET_META`, including the file `secret.key`
3. Your files: `SYNCLET_DATA`, the team folders and any external storage
4. `compose.yml` and `.env`. The `.env` file contains passwords, so keep it safe.

**A database backup without `secret.key` is not enough:** the server does not start with it (see below).

The secret that signs logins and encrypts share links and the single sign-on client secret is stored in the database only in encrypted form. Its key is the file `secret.key` in `SYNCLET_META` (or `SYNCLET_SECRET_KEY`, if you set it). A database backup alone therefore reveals none of these, but it also cannot be used without the key. If you store backups in different places, keep the key apart from the database dump. Database backups from versions before this change still contain the secret in plain text; keep them safe or delete them.

If the key is lost, the server does not start and says so in its log. To start over without it, empty the stored secret and start the server again:

```bash
docker compose exec postgres psql -U synclet synclet -c 'UPDATE "ServerConfig" SET "jwtSecret" = '"''"
```

Files, accounts, signed-in browsers and devices, and existing share links keep working. The OIDC client secret has to be entered again, and the address of an existing share link can only be shown after it has been renewed. This signs nobody out; to do that, revoke the sessions and devices of each user in the [admin area](admin.md).

## Restore

On a new machine, or on the same one after a loss:

1. Put `compose.yml` and `.env` back into one folder. `SYNCLET_VERSION` must be the version the backup was made with, or a newer one. Check that the folder paths, `PUID` and `PGID` in `.env` are right for this machine.
2. If Synclet is still running there, stop it: `docker compose stop server worker`.
3. Copy your files, the team folders and `SYNCLET_META` back to the paths in `.env`. They must belong to `PUID:PGID`. **Do this before you start the server:** it takes files that are missing at the start for deleted.
4. Start only the database:

   ```bash
   docker compose up -d --wait postgres
   ```

   If it already contains Synclet data, empty it. **This deletes the current database**, so be sure that your backup is good:

   ```bash
   docker compose exec -T postgres dropdb -U synclet synclet
   docker compose exec -T postgres createdb -U synclet synclet
   ```
5. Load the backup, then start everything:

   ```bash
   docker compose exec -T postgres psql -U synclet -d synclet -v ON_ERROR_STOP=1 -1 < synclet.sql
   docker compose up -d
   ```

Accounts, share links and connected devices then work as before. If the server does not start, `docker compose logs server` says why; for a missing key see [Backup](#backup).

**Connected apps follow the restored server.** Files that were added or changed after the backup are missing there, and the apps may remove or replace their local copies when they connect. If a device still has such files, disconnect it from the network before you start the restored server, and copy the files to a folder outside Synclet first.

## Building from source

To build the images yourself from a checkout, add `deploy/compose.build.yml`. It builds both images and tags them locally (`synclet/server:dev`, `synclet/caddy:dev`), so they never overwrite pulled images:

```bash
git clone https://github.com/eltomato89/synclet.git && cd synclet
cp deploy/.env.example deploy/.env
# edit deploy/.env as above (the default SYNCLET_TEAMS=./teams is deploy/teams in the checkout)
docker compose -f deploy/compose.yml -f deploy/compose.build.yml --env-file deploy/.env up -d --build
```

To update a source build, pull the repository (`git pull`) and run the same command again. In a checkout every `docker compose` command below needs these `-f`/`--env-file` options.
