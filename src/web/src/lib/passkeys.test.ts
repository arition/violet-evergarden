import { afterEach, describe, expect, it, vi } from 'vitest'
import { createPasskey, getPasskeyAssertion } from '@/lib/passkeys'
import { restoreCredentials, stubCredentials } from '@/test/authApp'

/** Bytes as a fresh `ArrayBuffer`. */
function bytes(...values: number[]): ArrayBuffer {
  return new Uint8Array(values).buffer
}

/** Stand-ins for browsers that have WebAuthn but not its JSON helpers. */
class FakeAssertionResponse {
  clientDataJSON = bytes(123, 125)
  authenticatorData = bytes(0xfb, 0xff)
  signature = bytes(1, 2, 3)
  userHandle = bytes(9)
}
class FakeAttestationResponse {
  clientDataJSON = bytes(123, 125)
  attestationObject = bytes(0xa0)
  getTransports() {
    return ['internal']
  }
}
class FakeCredential {
  id = '-_8'
  rawId = bytes(0xfb, 0xff)
  type = 'public-key'
  authenticatorAttachment = 'platform'
  response: FakeAssertionResponse | FakeAttestationResponse
  constructor(response: FakeAssertionResponse | FakeAttestationResponse) {
    this.response = response
  }
  getClientExtensionResults() {
    return {}
  }
}

describe('passkeys without the WebAuthn JSON helpers', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    restoreCredentials()
  })

  it('decodes request options and encodes the assertion as base64url', async () => {
    vi.stubGlobal('PublicKeyCredential', FakeCredential)
    vi.stubGlobal('AuthenticatorAssertionResponse', FakeAssertionResponse)
    vi.stubGlobal('AuthenticatorAttestationResponse', FakeAttestationResponse)
    const get = vi.fn<(options: CredentialRequestOptions) => Promise<FakeCredential>>(
      async () => new FakeCredential(new FakeAssertionResponse()),
    )
    stubCredentials({ get })

    const json = await getPasskeyAssertion({
      challenge: '-_8',
      rpId: 'localhost',
      allowCredentials: [],
      userVerification: 'required',
    })

    const publicKey = get.mock.calls[0]![0].publicKey!
    expect([...new Uint8Array(publicKey.challenge as ArrayBuffer)]).toEqual([0xfb, 0xff])
    expect(publicKey.rpId).toBe('localhost')
    expect(json).toEqual({
      id: '-_8',
      rawId: '-_8',
      type: 'public-key',
      authenticatorAttachment: 'platform',
      response: {
        clientDataJSON: 'e30',
        authenticatorData: '-_8',
        signature: 'AQID',
        userHandle: 'CQ',
      },
      clientExtensionResults: {},
    })
  })

  it('decodes the user handle and excluded credentials for registration', async () => {
    vi.stubGlobal('PublicKeyCredential', FakeCredential)
    vi.stubGlobal('AuthenticatorAssertionResponse', FakeAssertionResponse)
    vi.stubGlobal('AuthenticatorAttestationResponse', FakeAttestationResponse)
    const create = vi.fn<(options: CredentialCreationOptions) => Promise<FakeCredential>>(
      async () => new FakeCredential(new FakeAttestationResponse()),
    )
    stubCredentials({ create })

    const json = await createPasskey({
      rp: { id: 'localhost', name: 'Violet Evergarden' },
      user: { id: 'CQ', name: 'owner', displayName: 'Violet Owner' },
      challenge: 'AQID',
      pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
      excludeCredentials: [{ type: 'public-key', id: '-_8' }],
    })

    const publicKey = create.mock.calls[0]![0].publicKey!
    expect([...new Uint8Array(publicKey.user.id as ArrayBuffer)]).toEqual([9])
    expect([...new Uint8Array(publicKey.excludeCredentials![0]!.id as ArrayBuffer)]).toEqual([
      0xfb, 0xff,
    ])
    expect(json.response).toEqual({
      clientDataJSON: 'e30',
      attestationObject: 'oA',
      transports: ['internal'],
    })
  })
})
