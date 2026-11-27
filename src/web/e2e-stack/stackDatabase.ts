import { join } from 'node:path'
import { existsSync } from 'node:fs'
import { compose } from './stack/compose.ts'
import { stackStateDirectory } from './stackState.ts'
import type { StackState } from './stackState.ts'

/**
 * Runs one SQL statement in the stack's PostgreSQL through `compose exec` and returns the rows as
 * unaligned text. Tests use it to inspect database rows directly or move a capture's expiry into
 * the past to stand in for the days a Stream TTL would otherwise take.
 */
export function runStackSql(stack: StackState, sql: string): string {
  return compose(
    stack.composeEnv,
    [
      'exec',
      '-T',
      'postgres',
      'psql',
      '-U',
      'violet',
      '-d',
      'violet',
      '-v',
      'ON_ERROR_STOP=1',
      '-tAc',
      sql,
    ],
    { capture: true },
  ).trim()
}

/**
 * Whether the content-addressed blob store holds bytes with this SHA-256. The stack mounts the
 * store from the state directory, under `aa/bb/<digest>`.
 */
export function hasStoredBlob(sha256: string): boolean {
  return existsSync(
    join(stackStateDirectory(), 'blobs', sha256.slice(0, 2), sha256.slice(2, 4), sha256),
  )
}
