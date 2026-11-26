import { generateKeyPairSync, randomBytes } from 'node:crypto'
import type { Page } from '@playwright/test'

/** A discoverable credential stored in the virtual authenticator. */
export interface VirtualPasskey {
  /** Credential ID as unpadded base64url, the form WebAuthn JSON uses. */
  id: string
  /** User handle as unpadded base64url. */
  userHandle: string
}

/**
 * Adds a Chromium virtual authenticator that verifies the user without a prompt, so tests can
 * run real WebAuthn ceremonies. Returns a helper that stores a synthetic passkey for `rpId`.
 */
export async function addVirtualAuthenticator(page: Page) {
  const client = await page.context().newCDPSession(page)
  await client.send('WebAuthn.enable')
  const { authenticatorId } = await client.send('WebAuthn.addVirtualAuthenticator', {
    options: {
      protocol: 'ctap2',
      transport: 'internal',
      hasResidentKey: true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  })

  return {
    /** Stores a new resident passkey with a fresh P-256 key for `rpId`. */
    async addPasskey(rpId: string): Promise<VirtualPasskey> {
      const credentialId = randomBytes(16)
      const userHandle = randomBytes(16)
      const { privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' })
      await client.send('WebAuthn.addCredential', {
        authenticatorId,
        credential: {
          credentialId: credentialId.toString('base64'),
          isResidentCredential: true,
          rpId,
          privateKey: privateKey.export({ format: 'der', type: 'pkcs8' }).toString('base64'),
          userHandle: userHandle.toString('base64'),
          signCount: 0,
        },
      })
      return {
        id: credentialId.toString('base64url'),
        userHandle: userHandle.toString('base64url'),
      }
    },
    /** Lists credentials the page registered, as base64url IDs. */
    async credentialIds(): Promise<string[]> {
      const { credentials } = await client.send('WebAuthn.getCredentials', { authenticatorId })
      return credentials.map((credential) =>
        Buffer.from(credential.credentialId, 'base64').toString('base64url'),
      )
    },
  }
}

/** Decodes the `clientDataJSON` field of a WebAuthn JSON response. */
export function readClientData(encoded: string): {
  type: string
  origin: string
  challenge: string
} {
  return JSON.parse(Buffer.from(encoded, 'base64url').toString('utf8'))
}
