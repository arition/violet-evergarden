/**
 * Starts and stops the composed stack for the stack end-to-end tests:
 *
 *   node e2e-stack/stack/run.ts up     build images, start PostgreSQL, migrate, start everything
 *   node e2e-stack/stack/run.ts logs   print the app and fake service logs
 *   node e2e-stack/stack/run.ts down   remove the containers and volumes and delete the secrets
 *   node e2e-stack/stack/run.ts test   up, run playwright.stack.config.ts, then down even on failure
 *
 * Arguments after `test` go to `playwright test`, for example `--grep Telegram`.
 *
 * Every secret (database password, owner password, setup token, signing key, bot token) is
 * generated per run and kept only in the process environment of Compose and in a private state
 * file under the temporary directory. `VIOLET_E2E_COMPOSE` selects the Compose command, for
 * example `podman compose`; it defaults to `docker compose`.
 */
import { execFileSync, spawnSync } from 'node:child_process'
import { createHash, randomBytes, randomInt, X509Certificate } from 'node:crypto'
import { createRequire } from 'node:module'
import { chmodSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { request } from 'node:https'
import { join, resolve } from 'node:path'
import type { StackState } from '../stackState.ts'
import { readStackState, stackStateDirectory, stackStatePath } from '../stackState.ts'
import { compose, repositoryRoot } from './compose.ts'

/** Host ports. The defaults avoid the 8080 used by a normal deployment. */
const ports = {
  https: process.env.VIOLET_E2E_HTTPS_PORT ?? '18443',
  http: process.env.VIOLET_E2E_HTTP_PORT ?? '18081',
  fakes: process.env.VIOLET_E2E_FAKES_PORT ?? '18099',
}

/** Paths in the form Compose expects on every platform, with forward slashes. */
function composePath(path: string): string {
  return path.replaceAll('\\', '/')
}

/**
 * OpenSSL settings for the certificate. Passing a complete config keeps the result independent
 * of the defaults in the local OpenSSL installation.
 */
const certificateConfig = `[req]
distinguished_name = subject
prompt = no
x509_extensions = server
[subject]
CN = localhost
[server]
subjectAltName = DNS:localhost
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature
extendedKeyUsage = serverAuth
`

/** Creates a self-signed certificate for `localhost` with OpenSSL and returns its SPKI hash. */
function createCertificate(directory: string): string {
  mkdirSync(directory, { recursive: true })
  const configPath = join(directory, 'openssl.cnf')
  writeFileSync(configPath, certificateConfig)
  execFileSync(
    'openssl',
    [
      'req',
      '-x509',
      '-config',
      configPath,
      '-newkey',
      'ec',
      '-pkeyopt',
      'ec_paramgen_curve:prime256v1',
      '-nodes',
      '-keyout',
      join(directory, 'tls.key'),
      '-out',
      join(directory, 'tls.crt'),
      '-days',
      '2',
    ],
    { stdio: 'ignore' },
  )
  // The app runs as UID 1654 inside the container, so a Linux host must let it read the key.
  // This key protects only a disposable loopback test server.
  chmodSync(join(directory, 'tls.key'), 0o644)
  const certificate = new X509Certificate(readFileSync(join(directory, 'tls.crt')))
  const spki = certificate.publicKey.export({ type: 'spki', format: 'der' })
  // Chromium's --ignore-certificate-errors-spki-list takes base64 SHA-256 digests of the SPKI.
  return createHash('sha256').update(spki).digest('base64')
}

/** Polls the health route over HTTPS, trusting only the generated certificate. */
async function waitForHealth(state: StackState) {
  const ca = readFileSync(state.tlsCertificatePath)
  const deadline = Date.now() + 180_000
  while (Date.now() < deadline) {
    const status = await new Promise<number>((done) => {
      const call = request(`${state.origin}/api/health`, { ca, timeout: 5_000 }, (response) => {
        response.resume()
        done(response.statusCode ?? 0)
      })
      call.on('error', () => done(0))
      call.on('timeout', () => call.destroy())
      call.end()
    })
    if (status === 200) {
      return
    }
    await new Promise((wait) => setTimeout(wait, 2_000))
  }
  throw new Error('The app did not report healthy within three minutes.')
}

/** Starts the composed stack, generates per-run secrets, and waits until `/api/health` answers 200. */
async function up() {
  const directory = stackStateDirectory()
  if (existsSync(stackStatePath())) {
    throw new Error(`A stack state already exists at ${directory}. Run "down" first.`)
  }
  mkdirSync(directory, { recursive: true, mode: 0o700 })
  const tlsDirectory = join(directory, 'tls')
  const blobsDirectory = join(directory, 'blobs')
  mkdirSync(blobsDirectory, { recursive: true })
  // The container's app user must write captures here on a Linux host.
  chmodSync(blobsDirectory, 0o777)
  const tlsSpkiHash = createCertificate(tlsDirectory)

  const origin = `https://localhost:${ports.https}`
  const botId = randomInt(100_000_000, 999_999_999)
  const state: StackState = {
    origin,
    controlUrl: `http://127.0.0.1:${ports.fakes}`,
    ownerPassword: `e2e-owner-${randomBytes(18).toString('base64url')}`,
    setupToken: randomBytes(32).toString('hex'),
    signingKey: randomBytes(32).toString('hex'),
    telegramToken: `${botId}:${randomBytes(27).toString('base64url')}`,
    telegramOwnerId: randomInt(1_000_000, 9_999_999),
    telegramIntruderId: randomInt(10_000_000, 99_999_999),
    tlsSpkiHash,
    tlsCertificatePath: join(tlsDirectory, 'tls.crt'),
    ownerStorageStatePath: join(directory, 'owner-storage-state.json'),
    composeEnv: {},
  }
  state.composeEnv = {
    VIOLET_POSTGRES_PASSWORD: randomBytes(24).toString('hex'),
    VIOLET_APP_IMAGE: process.env.VIOLET_E2E_APP_IMAGE ?? 'localhost/violet-e2e/app:local',
    VIOLET_RENDERER_IMAGE:
      process.env.VIOLET_E2E_RENDERER_IMAGE ?? 'localhost/violet-e2e/renderer:local',
    VIOLET_BLOBS_DIR: composePath(blobsDirectory),
    VIOLET_HTTP_PORT: ports.http,
    VIOLET_E2E_ORIGIN: origin,
    VIOLET_E2E_HTTPS_PORT: ports.https,
    VIOLET_E2E_FAKES_PORT: ports.fakes,
    VIOLET_E2E_TLS_DIR: composePath(tlsDirectory),
    VIOLET_E2E_SETUP_TOKEN: state.setupToken,
    VIOLET_E2E_SIGNING_KEY: state.signingKey,
    VIOLET_E2E_TELEGRAM_TOKEN: state.telegramToken,
    VIOLET_E2E_TELEGRAM_OWNER_ID: String(state.telegramOwnerId),
  }
  writeFileSync(stackStatePath(), JSON.stringify(state, null, 2), { mode: 0o600 })

  if (process.env.VIOLET_E2E_SKIP_BUILD !== '1') {
    compose(state.composeEnv, ['build'])
  }
  compose(state.composeEnv, ['up', '-d', '--wait', 'postgres'])
  compose(state.composeEnv, ['run', '--rm', 'migrate'])
  compose(state.composeEnv, ['up', '-d'])
  await waitForHealth(state)
  console.log(
    `Stack is up at ${origin}. Run "pnpm exec playwright test -c playwright.stack.config.ts", then "pnpm stack:down".`,
  )
}

/** Tears down the composed stack, its volumes, and the generated state directory. */
function down() {
  if (!existsSync(stackStatePath())) {
    console.log('No stack state found; nothing to stop.')
    return
  }
  compose(readStackState().composeEnv, ['down', '-v', '--remove-orphans'])
  rmSync(stackStateDirectory(), { recursive: true, force: true })
}

/** Prints the logs of the app, stand-in services, and renderer containers. */
function logs() {
  compose(readStackState().composeEnv, ['logs', '--no-color', 'app', 'fakes', 'renderer'])
}

/**
 * Builds the Chrome and Edge extensions the stack tests install. Uses pnpm's `npm_execpath` when
 * invoked through pnpm, or falls back to `pnpm` on `PATH` when invoked through `npm run` or `node`.
 */
function buildExtensions() {
  const execPath = process.env.npm_execpath
  const pnpm =
    execPath !== undefined && /(?:^|[\\/])pnpm(?:\.[cm]?js|\.cmd|\.exe)?$/i.test(execPath)
      ? execPath
      : 'pnpm'
  const isJsScript = /\.[cm]?js$/i.test(pnpm)
  for (const script of ['build', 'build:edge']) {
    const pnpmArgs = ['--filter', 'extension', script]
    let result = spawnSync(
      isJsScript ? process.execPath : pnpm,
      isJsScript ? [pnpm, ...pnpmArgs] : pnpmArgs,
      { cwd: repositoryRoot, stdio: 'inherit' },
    )
    if (result.error && 'code' in result.error && result.error.code === 'EINVAL') {
      // On Windows, a `.cmd` shim on PATH requires cmd.exe rather than direct CreateProcess.
      result = spawnSync(process.env.ComSpec ?? 'cmd.exe', ['/d', '/s', '/c', pnpm, ...pnpmArgs], {
        cwd: repositoryRoot,
        stdio: 'inherit',
      })
    }
    if (result.status !== 0) {
      throw new Error(`Extension ${script} failed with exit code ${result.status ?? 'unknown'}.`)
    }
  }
}

/**
 * Builds the extensions, boots a fresh stack, runs the stack suite against it and always tears it
 * down. On failure the app and fake service logs are printed first, because `down` deletes them.
 */
async function test(playwrightArgs: string[]) {
  buildExtensions()
  await up()
  let status: number | null = 1
  try {
    // Runs the Playwright CLI with this Node binary, which avoids a shell on Windows.
    const cli = createRequire(import.meta.url).resolve('@playwright/test/cli')
    const result = spawnSync(
      process.execPath,
      [cli, 'test', '--config', 'playwright.stack.config.ts', ...playwrightArgs],
      { cwd: resolve(import.meta.dirname, '../..'), stdio: 'inherit' },
    )
    status = result.status
    if (status !== 0) {
      logs()
    }
  } finally {
    down()
  }
  process.exitCode = status ?? 1
}

const command = process.argv[2]
if (command === 'up') {
  await up()
} else if (command === 'down') {
  down()
} else if (command === 'logs') {
  logs()
} else if (command === 'test') {
  await test(process.argv.slice(3))
} else {
  console.error('Usage: node e2e-stack/stack/run.ts up|down|logs|test [playwright arguments]')
  process.exitCode = 2
}
