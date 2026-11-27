import { spawnSync } from 'node:child_process'
import { resolve } from 'node:path'

/** Root of the repository, where the Compose file paths below start. */
export const repositoryRoot = resolve(import.meta.dirname, '../../../..')
const composeProject = 'violet-e2e'
const composeFiles = [
  'deploy/docker-compose.yml',
  'deploy/docker-compose.renderer.yml',
  'src/web/e2e-stack/stack/compose.e2e.yml',
]

/**
 * Runs Compose with the stack test project, files and environment, failing on a non-zero exit.
 * `VIOLET_E2E_COMPOSE` selects the command, such as `podman compose`; the default is
 * `docker compose`. With `capture`, the output is returned instead of printed.
 */
export function compose(
  env: Record<string, string>,
  args: string[],
  options: { capture?: boolean } = {},
): string {
  const [command, ...prefix] = (process.env.VIOLET_E2E_COMPOSE ?? 'docker compose').split(' ')
  const fileArgs = composeFiles.flatMap((file) => ['-f', file])
  const result = spawnSync(command!, [...prefix, '-p', composeProject, ...fileArgs, ...args], {
    cwd: repositoryRoot,
    env: { ...process.env, ...env },
    stdio: options.capture ? ['ignore', 'pipe', 'pipe'] : 'inherit',
    encoding: 'utf8',
  })
  if (result.status !== 0) {
    throw new Error(
      `Compose ${args[0]} failed with exit code ${result.status ?? 'unknown'}.${options.capture ? ` ${result.stderr}` : ''}`,
    )
  }
  return result.stdout ?? ''
}
