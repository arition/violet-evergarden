import { createHmac } from 'node:crypto'

const base32Alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
/** Length of one TOTP time step in milliseconds, as the backend enrolls authenticators. */
export const totpStepMs = 30_000

/** Decodes an unpadded RFC 4648 Base32 string, ignoring case. */
function decodeBase32(text: string): Buffer {
  let bits = 0
  let value = 0
  const bytes: number[] = []
  for (const character of text.toUpperCase().replace(/=+$/, '')) {
    const index = base32Alphabet.indexOf(character)
    if (index < 0) {
      throw new Error('The TOTP secret is not Base32.')
    }
    value = (value << 5) | index
    bits += 5
    if (bits >= 8) {
      bits -= 8
      bytes.push((value >>> bits) & 0xff)
    }
  }
  return Buffer.from(bytes)
}

/**
 * Computes the 6-digit RFC 6238 code (HMAC-SHA1, 30-second steps) for a time, the way an
 * authenticator app would for the secret Violet shows during enrollment.
 */
export function totpCode(secret: string, timeMs: number): string {
  const counter = Buffer.alloc(8)
  counter.writeBigUInt64BE(BigInt(Math.floor(timeMs / totpStepMs)))
  const digest = createHmac('sha1', decodeBase32(secret)).update(counter).digest()
  const offset = digest[digest.length - 1]! & 0x0f
  const number = digest.readUInt32BE(offset) & 0x7fffffff
  return String(number % 1_000_000).padStart(6, '0')
}

/**
 * Waits until the next time step starts and returns its code. The backend refuses a step it
 * already accepted, so each verification in a test needs a fresh one.
 */
export async function nextTotpCode(secret: string): Promise<string> {
  const now = Date.now()
  const nextStep = (Math.floor(now / totpStepMs) + 1) * totpStepMs
  await new Promise((resolve) => setTimeout(resolve, nextStep - now + 500))
  return totpCode(secret, Date.now())
}
