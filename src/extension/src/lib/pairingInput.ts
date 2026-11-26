/** The backend limits device names to 128 UTF-16 code units. */
export const maxDeviceNameLength = 128

/** Device Tokens are `ve_pat_` followed by 32 random bytes in unpadded base64url. */
const deviceTokenPattern = /^ve_pat_[A-Za-z0-9_-]{43}$/

/**
 * Trims a device name and checks it against the backend's rules: non-empty, at most 128
 * characters and no control characters (`char.IsControl` in .NET, Unicode category Cc).
 * Returns null for a name the server would refuse.
 */
export function readDeviceName(value: string): string | null {
  const name = value.trim()
  return name.length > 0 && name.length <= maxDeviceNameLength && !/\p{Cc}/u.test(name)
    ? name
    : null
}

/** Checks the exact Device Token shape the backend issues, with no surrounding text. */
export function isDeviceToken(value: string): boolean {
  return deviceTokenPattern.test(value)
}

/** Suggested device name, from the browser this build targets rather than the user agent. */
export function defaultDeviceName(browserName: string = import.meta.env.BROWSER): string {
  const label = { chrome: 'Chrome', edge: 'Edge', firefox: 'Firefox' }[browserName] ?? 'Browser'
  return `${label} extension`
}
