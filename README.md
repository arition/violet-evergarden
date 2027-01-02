# Violet Evergarden

Violet Evergarden is a self-hosted web and image archive for a single owner. See the [backend README](src/backend/README.md) for local .NET build, migration, and test commands. The [web README](src/web/README.md) covers the owner web app's commands, its sign-in, setup, and pairing screens, and the library workspace. The [extension README](src/extension/README.md) covers the browser extension's builds, pairing, permissions, and offline outbox.

## Packages

[Browser extension releases](https://github.com/arition/violet-evergarden/releases).

## Setup

Use Docker with the [Compose plugin](https://docs.docker.com/compose/install/). `deploy/docker-compose.yml` defines the `app` service, a one-off `migrate` job, and PostgreSQL 17 (`pgvector/pgvector:pg17`). The database image ships with `pgvector`; the initial EF Core migration enables it in the Violet database. `deploy/docker-compose.renderer.yml` adds an optional Playwright `renderer` sidecar for server-side URL snapshots. Compose builds both images from this repository with `deploy/app.Dockerfile` and `deploy/renderer.Dockerfile`.

### Configuration

From the repository root, create `deploy/.env`:

```dotenv
VIOLET_POSTGRES_PASSWORD='replace-with-a-strong-password'
VIOLET_APP_IMAGE=ghcr.io/arition/violet-evergarden/app:version
VIOLET_RENDERER_IMAGE=ghcr.io/arition/violet-evergarden/renderer:version
VIOLET_BLOBS_DIR=/volume1/violet/blobs
```

- `VIOLET_POSTGRES_PASSWORD` is required. Use a strong password and keep the gitignored `deploy/.env` file private (local Docker users can still inspect container environment variables). The password applies only when initializing a new database volume; editing `deploy/.env` later does not update an existing database.
- `VIOLET_APP_IMAGE` is required even for config validation and PostgreSQL-only startup. `VIOLET_RENDERER_IMAGE` is required only when loading the renderer overlay. Compose tags the images it builds with these names. To deploy prebuilt images instead, set the references to your registry.
- `VIOLET_BLOBS_DIR` defaults to `deploy/data/blobs` (resolved relative to `deploy/`). On a NAS, set it to an absolute path on mounted storage. Create the directory before starting the app and give the app's user write access: the image runs as UID `1654` (for example, `chown 1654:1654 /volume1/violet/blobs`). Compose mounts it at `/data/blobs` with `create_host_path: false`, so starting `app` fails if the host path is missing instead of creating a directory on the wrong filesystem.
- `VIOLET_HTTP_PORT` defaults to `8080`. Only `app` publishes a host port, bound to `127.0.0.1`. Put an HTTPS reverse proxy in front of it for remote access.

PostgreSQL stores its data in the Docker-managed `postgres-data` volume (`violet-evergarden_postgres-data` unless overridden with `-p` or `COMPOSE_PROJECT_NAME`), separate from `VIOLET_BLOBS_DIR`.

With the default Compose setup, you can configure AI providers and enter API keys in `/settings` without editing `deploy/.env`. ASP.NET Core Data Protection encrypts those keys before Violet saves them in PostgreSQL, storing its key ring in the `data-protection-keys` volume mounted at `/data/keys`.

Back up PostgreSQL, the blob directory, and `data-protection-keys` at the same point in time, and keep the key backup private and separate from the database dump. Also back up `OwnerAuth__TotpKeyDirectory` for TOTP and `TelegramBot__OwnerSettings__KeyDirectory` for a Telegram bot token saved in `/settings`. Restore the key rings with restricted access before starting the API; without them, the API cannot verify existing TOTP enrollments or decrypt stored credentials.

`postgres` attaches only to the internal `database` network shared with `app` and `migrate`. With the overlay enabled, `renderer` joins the default network alongside `app` so it can serve internal render requests and fetch external pages without exposing a host port or reaching `postgres`.

### Validate the configuration

Run both checks from the repository root. `--quiet` validates without printing the resolved password and does not require a running Docker daemon.

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml config --quiet
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.renderer.yml config --quiet
```

### Build the images

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml build
```

The build downloads the .NET, Node.js, and Python base images, NuGet packages, npm packages from the pnpm lockfile, and the local inference models. The model stage installs hash-pinned Python packages, downloads RapidOCR 1.4.4 from PyPI and the SigLIP graph and tokenizer from Hugging Face at fixed revisions, checks each download's SHA-256, and quantizes and splits them with `prepare_models.py`. The build fails unless all five output files match `deploy/local-models.sha256`, and the API checks the same hashes before opening the models. Inference runs offline without downloading models at runtime. All bundled models use Apache-2.0; their sources and modifications are recorded in `/app/models/NOTICE.txt`.

The app image builds the API in Release and uses [NetVips](https://github.com/kleisauke/net-vips) with the libvips binaries from `NetVips.Native`, which need glibc on x86-64 or ARM64 Linux. libvips is LGPL-3.0-or-later and dynamically linked; `/app/licenses/libvips-THIRD-PARTY-NOTICES.md` lists the bundled libraries and their licenses. The runtime is the Ubuntu chiseled ASP.NET Core image with no shell or package manager. The API, built web workspace (`/app/wwwroot`), and migration bundle (`/app/efbundle`) run as the non-root `app` user. Compose runs `app` and `migrate` with a read-only root filesystem, a `/tmp` tmpfs, all capabilities dropped, and `no-new-privileges`.

### Apply migrations

The API does not migrate the database at startup. Start PostgreSQL, back up the database volume if it already holds data, then run the migration job before starting or upgrading the app:

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up -d --wait postgres
docker compose --env-file deploy/.env -f deploy/docker-compose.yml run --rm migrate
```

`migrate` runs the EF Core migration bundle from the same app image, so the schema always matches the app version. It applies only missing migrations under EF Core's migration lock, prints `No migrations were applied` when the database is current, and exits. It reaches only the internal `database` network. Run it again after building a new image and before restarting `app`.

### Start the app

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up -d
```

Open `http://127.0.0.1:8080/` to check the web workspace and `http://127.0.0.1:8080/api/health` for an HTTP `200` with `Healthy`. This is a liveness check; it does not check the database or inference models.

The API serves the web workspace and `/api` from one origin, so the session cookie stays same-origin and no CORS is needed. Client routes such as `/items/{id}` return the app shell; unknown `/api` paths return `404`. Files under `/assets` are fingerprinted and cached for a year; other files, including the app shell, are revalidated on every load. Configure owner sign-in, the HTTPS origin, and the reverse proxy as described in the [backend README](src/backend/README.md#owner-browser-sessions). Pass other settings from that README, such as `OwnerAuth__Origin` or `TelegramBot__Token`, to the `app` service environment with a Compose override file or your secret manager. Do not add them to the committed Compose files.

To [set up the Telegram bot](src/backend/README.md#set-up-the-telegram-bot) from `/settings`, leave `TelegramBot__Token` and `TelegramBot__OwnerUserId` unset. In a Compose override, bind-mount a dedicated, persistent directory writable by UID `1654` and set `TelegramBot__OwnerSettings__KeyDirectory` to its absolute path inside the container. Save the bot token on `/settings`, select `Start Pairing`, then open the one-time link in Telegram and tap `Start` within five minutes.

To add server-side browser rendering, pass both files in this order. The overlay sets `Renderer__BaseUrl` on `app`.

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.renderer.yml build
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.renderer.yml up -d
```

The renderer image installs the headless Chromium build matching the pinned Playwright release and runs it as the unprivileged `renderer` user with Chromium's sandbox enabled. The sandbox creates user namespaces and calls `chroot` inside them, so the overlay keeps only the `SYS_CHROOT` capability alongside a read-only root filesystem, a `/tmp` tmpfs, and `no-new-privileges`. The host kernel must allow unprivileged user namespaces. Docker Engine's default seccomp profile blocks namespace creation without `CAP_SYS_ADMIN`; if Chromium fails to start with a sandbox error under Docker, add a `security_opt` seccomp profile that also allows `clone`, `unshare`, and `setns` for the renderer. Do not grant `SYS_ADMIN` or turn the sandbox off. See the [renderer README](src/renderer/README.md) for its limits.

## License

Violet Evergarden is licensed under the [GNU Affero General Public License, version 3 only](LICENSE) (`AGPL-3.0-only`). Third-party components retain their respective licenses.
