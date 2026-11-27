import { readFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

/**
 * Everything the stack tests need to reach and sign in to the stack that `stack/run.ts up`
 * started. The file holds generated secrets, so it lives in a private temporary directory and
 * `run.ts down` deletes it.
 */
export interface StackState {
  /** Browser origin of the app, which is also `OwnerAuth__Origin`. */
  origin: string
  /** Base URL of the fake services' control API. */
  controlUrl: string
  /** Owner password the setup test creates the owner with. */
  ownerPassword: string
  /** Value of `OwnerBootstrap__SetupToken`. */
  setupToken: string
  /** Hex HMAC key from `SignedLinks__SigningKey`, used to forge expired links. */
  signingKey: string
  /** Bot token the app polls the fake Bot API with. */
  telegramToken: string
  /** Telegram user ID the app accepts as the owner. */
  telegramOwnerId: number
  /** Another Telegram user ID, which the app must ignore. */
  telegramIntruderId: number
  /** Base64 SHA-256 of the TLS certificate's public key, for Chromium's SPKI allowlist. */
  tlsSpkiHash: string
  /** PEM certificate the app serves, so Node clients can trust it. */
  tlsCertificatePath: string
  /** Where the setup test stores the owner's signed-in browser state. */
  ownerStorageStatePath: string
  /** Compose environment reused by `run.ts down` and `run.ts logs`. */
  composeEnv: Record<string, string>
}

/** Directory of the state file. `VIOLET_E2E_STATE_DIR` overrides the default. */
export function stackStateDirectory(): string {
  return process.env.VIOLET_E2E_STATE_DIR ?? join(tmpdir(), 'violet-e2e-stack')
}

/** Path of the state file inside the state directory. */
export function stackStatePath(): string {
  return join(stackStateDirectory(), 'state.json')
}

/**
 * Reads the state of the running stack. `VIOLET_E2E_BASE_URL` overrides the stored origin, for a
 * stack reached through a different address with the same secrets.
 */
export function readStackState(): StackState {
  let state: StackState
  try {
    state = JSON.parse(readFileSync(stackStatePath(), 'utf8')) as StackState
  } catch {
    throw new Error(
      `No running stack found at ${stackStatePath()}. Start one with "pnpm stack:up" first.`,
    )
  }
  const baseUrl = process.env.VIOLET_E2E_BASE_URL
  return baseUrl === undefined ? state : { ...state, origin: new URL(baseUrl).origin }
}
