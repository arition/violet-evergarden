/** A passkey credential encoded for the backend's verify routes. */
export type PasskeyCredentialJson = RegistrationResponseJSON | AuthenticationResponseJSON

/** Reports whether this browser exposes WebAuthn, which also requires a secure context. */
export function isPasskeySupported(): boolean {
  return (
    window.isSecureContext &&
    typeof window.PublicKeyCredential === 'function' &&
    typeof navigator.credentials?.get === 'function'
  )
}

/**
 * Runs a discoverable passkey sign-in with the backend's request options and returns the
 * assertion in the JSON form the verify route expects.
 */
export async function getPasskeyAssertion(
  options: PublicKeyCredentialRequestOptionsJSON,
): Promise<PasskeyCredentialJson> {
  const credential = await navigator.credentials.get({ publicKey: parseRequestOptions(options) })
  return serializeCredential(asPublicKeyCredential(credential))
}

/**
 * Registers a new passkey with the backend's creation options and returns the attestation in
 * the JSON form the verify route expects.
 */
export async function createPasskey(
  options: PublicKeyCredentialCreationOptionsJSON,
): Promise<PasskeyCredentialJson> {
  const credential = await navigator.credentials.create({
    publicKey: parseCreationOptions(options),
  })
  return serializeCredential(asPublicKeyCredential(credential))
}

/** Explains why the browser's passkey prompt failed, for sign-in or for adding a passkey. */
export function describePasskeyPromptError(error: unknown): string {
  const name = error instanceof DOMException ? error.name : null
  if (name === 'NotAllowedError' || name === 'AbortError') {
    return 'The passkey request was cancelled or timed out.'
  }
  if (name === 'InvalidStateError') {
    return 'This authenticator already holds a passkey for Violet.'
  }
  if (name === 'SecurityError') {
    return 'This address doesn’t match the one Violet uses for passkeys. Open Violet at its configured address.'
  }
  return 'Your browser couldn’t use a passkey here.'
}

/** Rejects a missing or non-WebAuthn credential from `navigator.credentials`. */
function asPublicKeyCredential(credential: Credential | null): PublicKeyCredential {
  if (!(credential instanceof PublicKeyCredential)) {
    throw new DOMException('No passkey was returned.', 'NotAllowedError')
  }
  return credential
}

// Browsers released before the JSON helpers (Chrome 129, Firefox 119, Safari 18.4) still
// support WebAuthn. The fallbacks below decode only the binary fields the backend sends.

/** Decodes request options, preferring the browser's own JSON parser. */
function parseRequestOptions(
  options: PublicKeyCredentialRequestOptionsJSON,
): PublicKeyCredentialRequestOptions {
  if (typeof PublicKeyCredential.parseRequestOptionsFromJSON === 'function') {
    return PublicKeyCredential.parseRequestOptionsFromJSON(options)
  }
  return {
    ...(options as Omit<PublicKeyCredentialRequestOptionsJSON, 'challenge' | 'allowCredentials'>),
    challenge: decodeBase64Url(options.challenge),
    allowCredentials: options.allowCredentials?.map(decodeDescriptor),
  } as PublicKeyCredentialRequestOptions
}

/** Decodes creation options, preferring the browser's own JSON parser. */
function parseCreationOptions(
  options: PublicKeyCredentialCreationOptionsJSON,
): PublicKeyCredentialCreationOptions {
  if (typeof PublicKeyCredential.parseCreationOptionsFromJSON === 'function') {
    return PublicKeyCredential.parseCreationOptionsFromJSON(options)
  }
  return {
    ...(options as Omit<
      PublicKeyCredentialCreationOptionsJSON,
      'challenge' | 'user' | 'excludeCredentials'
    >),
    challenge: decodeBase64Url(options.challenge),
    user: { ...options.user, id: decodeBase64Url(options.user.id) },
    excludeCredentials: options.excludeCredentials?.map(decodeDescriptor),
  } as PublicKeyCredentialCreationOptions
}

/** Decodes the ID of an allowed or excluded credential. */
function decodeDescriptor(
  descriptor: PublicKeyCredentialDescriptorJSON,
): PublicKeyCredentialDescriptor {
  return { ...descriptor, id: decodeBase64Url(descriptor.id) } as PublicKeyCredentialDescriptor
}

/** Encodes a credential, preferring the browser's own `toJSON()`. */
function serializeCredential(credential: PublicKeyCredential): PasskeyCredentialJson {
  if (typeof credential.toJSON === 'function') {
    return credential.toJSON()
  }
  const response = credential.response
  const encodedResponse: Record<string, unknown> = {
    clientDataJSON: encodeBase64Url(response.clientDataJSON),
  }
  if (response instanceof AuthenticatorAttestationResponse) {
    encodedResponse.attestationObject = encodeBase64Url(response.attestationObject)
    encodedResponse.transports = response.getTransports?.() ?? []
  } else if (response instanceof AuthenticatorAssertionResponse) {
    encodedResponse.authenticatorData = encodeBase64Url(response.authenticatorData)
    encodedResponse.signature = encodeBase64Url(response.signature)
    if (response.userHandle) {
      encodedResponse.userHandle = encodeBase64Url(response.userHandle)
    }
  }
  return {
    id: credential.id,
    rawId: encodeBase64Url(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment,
    response: encodedResponse,
    clientExtensionResults: credential.getClientExtensionResults(),
  } as unknown as PasskeyCredentialJson
}

/** Decodes unpadded base64url text into bytes. */
function decodeBase64Url(value: string): ArrayBuffer {
  const base64 = value.replace(/-/g, '+').replace(/_/g, '/')
  const binary = atob(base64.padEnd(Math.ceil(base64.length / 4) * 4, '='))
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index++) {
    bytes[index] = binary.charCodeAt(index)
  }
  return bytes.buffer
}

/** Encodes bytes as unpadded base64url text. */
function encodeBase64Url(value: ArrayBuffer): string {
  let binary = ''
  for (const byte of new Uint8Array(value)) {
    binary += String.fromCharCode(byte)
  }
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}
