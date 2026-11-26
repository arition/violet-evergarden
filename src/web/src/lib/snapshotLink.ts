import { callAuthApi } from '@/lib/authApi'
import type { AuthApiResponse } from '@/lib/authApi'

/** A checked signed snapshot URL and when the backend stops accepting it. */
export interface SnapshotLink {
  /** Origin-relative path and query, ready for an iframe `src`. */
  src: string
  /** Epoch milliseconds from the link's `exp` parameter. */
  expiresAt: number
}

/** What issuing a snapshot link produced: a checked link, or the failed response. */
export type SnapshotLinkResult =
  | { link: SnapshotLink; response: null }
  | { link: null; response: AuthApiResponse<{ url?: unknown }> }

/**
 * Asks the backend to sign a short-lived URL for a Vault webpage's archived HTML. The reply is
 * accepted only if `readSnapshotLink` confirms it names this item's snapshot route on this origin.
 * A `200` with any other URL comes back as a failed response so nothing else is framed.
 */
export async function issueSnapshotLink(itemId: string): Promise<SnapshotLinkResult> {
  const response = await callAuthApi<{ url?: unknown }>(
    `/api/auth/signed-links/snapshot/${encodeURIComponent(itemId)}`,
  )
  const link = response.status === 200 ? readSnapshotLink(response.body?.url, itemId) : null
  return link === null ? { link: null, response } : { link, response: null }
}

/**
 * Checks a signed URL before it becomes an iframe `src`. It must resolve to this page's origin,
 * have exactly the path `/api/snapshots/{itemId}/raw` for the expected item, and carry only an
 * `exp` Unix timestamp and a 64-digit lowercase hex `sig`, with no credentials or fragment.
 * Returns `null` for anything else.
 */
export function readSnapshotLink(url: unknown, itemId: string): SnapshotLink | null {
  if (typeof url !== 'string' || !/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(itemId)) {
    return null
  }
  let parsed: URL
  try {
    parsed = new URL(url, window.location.origin)
  } catch {
    return null
  }
  if (
    parsed.origin !== window.location.origin ||
    parsed.username !== '' ||
    parsed.password !== '' ||
    parsed.hash !== '' ||
    parsed.pathname !== `/api/snapshots/${itemId.toLowerCase()}/raw`
  ) {
    return null
  }
  const keys = [...parsed.searchParams.keys()]
  const exp = parsed.searchParams.get('exp') ?? ''
  const sig = parsed.searchParams.get('sig') ?? ''
  if (
    keys.length !== 2 ||
    !keys.includes('exp') ||
    !keys.includes('sig') ||
    !/^[1-9]\d{0,11}$/.test(exp) ||
    !/^[0-9a-f]{64}$/.test(sig)
  ) {
    return null
  }
  return { src: parsed.pathname + parsed.search, expiresAt: Number(exp) * 1000 }
}
