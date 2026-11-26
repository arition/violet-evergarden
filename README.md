# Violet Evergarden

Violet Evergarden is a self-hosted web and image archive for a single owner. See the [backend README](src/backend/README.md) for local .NET build, migration, and test commands. The [web README](src/web/README.md) covers the owner web app's commands, its sign-in, setup, and pairing screens, and the library workspace. The [extension README](src/extension/README.md) covers the browser extension's builds, pairing, permissions, and offline outbox.

## NAS setup

Use Docker with the [Compose plugin](https://docs.docker.com/compose/install/). `deploy/docker-compose.yml` defines the `app` service and PostgreSQL 17 (`pgvector/pgvector:pg17`). The database image ships with `pgvector`; the initial EF Core migration enables it in the Violet database. `deploy/docker-compose.renderer.yml` adds an optional Playwright `renderer` sidecar for server-side URL snapshots. This repository does not build the `app` or `renderer` images yet, so you can validate both Compose configurations now and start PostgreSQL on its own.

### Configuration

From the repository root, create `deploy/.env` with placeholder values for validation:

```dotenv
VIOLET_POSTGRES_PASSWORD='validation-only'
VIOLET_APP_IMAGE=example.invalid/violet/app:local
VIOLET_RENDERER_IMAGE=example.invalid/violet/renderer:local
```

- `VIOLET_POSTGRES_PASSWORD` is required. Replace the example with a strong password before starting PostgreSQL, and keep the gitignored `deploy/.env` file private (local Docker users can still inspect container environment variables). The password applies only when initializing a new database volume; editing `deploy/.env` later does not update an existing database.
- `VIOLET_APP_IMAGE` is required even for config validation and PostgreSQL-only startup. `VIOLET_RENDERER_IMAGE` is required only when loading the renderer overlay. Replace both placeholders with real image references before starting those services.
- `VIOLET_BLOBS_DIR` defaults to `deploy/data/blobs` (resolved relative to `deploy/`). On a NAS, set it to an absolute path on mounted storage such as `/volume1/violet/blobs`, then create that directory and make it writable by the `app` container before starting the app. Compose mounts it at `/data/blobs` with `create_host_path: false`, so starting `app` fails if the host path is missing instead of creating a directory on the wrong filesystem.
- `VIOLET_HTTP_PORT` defaults to `8080`. Only `app` publishes a host port, bound to `127.0.0.1`. Put an HTTPS reverse proxy in front of it on the NAS for remote access once the app is packaged.

PostgreSQL stores its data in the Docker-managed `postgres-data` volume (`violet-evergarden_postgres-data` unless overridden with `-p` or `COMPOSE_PROJECT_NAME`), separate from `VIOLET_BLOBS_DIR`. Back up both locations for a complete restore. `postgres` attaches only to the internal `database` network shared with `app`. With the overlay enabled, `renderer` joins the default network alongside `app` so it can serve internal render requests and fetch external pages without exposing a host port or reaching `postgres`.

### Validate or start PostgreSQL

Run both checks from the repository root. `--quiet` validates without printing the resolved password and does not require a running Docker daemon.

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml config --quiet
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.renderer.yml config --quiet
```

With a running Docker daemon and a real password, start just the database:

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up -d postgres
```

### Start the app when images are available

The `app` image must listen on port `8080` and write blobs to `/data/blobs`. Compose supplies `ConnectionStrings__Violet` for the database address and `PGPASSWORD` for Npgsql. A Release build for packaging requires a valid ImageSharp license key, as described in the [backend README](src/backend/README.md).

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml up -d
```

To add server-side browser rendering, supply a `renderer` image listening on `0.0.0.0:3000` and pass both files in this order. The overlay sets `Renderer__BaseUrl` on `app`; baseline URL extraction without `renderer` is planned separately.

```sh
docker compose --env-file deploy/.env -f deploy/docker-compose.yml -f deploy/docker-compose.renderer.yml up -d
```
