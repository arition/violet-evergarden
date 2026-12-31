/**
 * JSON bodies of the backend's device capture routes. Field names and meanings follow
 * `WebpageCaptureRequest`, `ImageCaptureRequest` and `PageImageInput` in
 * `src/backend/Violet.Infrastructure/Ingestion/CaptureRequests.cs`.
 */

/** Retention tier of a capture: `Stream` expires after the server TTL, `Vault` is permanent. */
export type CaptureTier = 'Stream' | 'Vault'

/** How an image relates to the webpage it was captured with. */
export type PageImageRole = 'Primary' | 'Embedded' | 'Viewport'

/** One image occurrence on a webpage. Send `bytes` (Base64) for an image the server lacks. */
export interface PageImageInput {
  sha256?: string | null
  bytes?: string | null
  role: PageImageRole
  sourceUrl?: string | null
}

/** The outbox stamps both fields on new requests. Older queued bodies may lack them. */
interface CaptureRequest {
  tier: CaptureTier
  captureId?: string
  capturedAt?: string
}

/** Body of `POST /api/ingest/webpage`. */
export interface WebpageCaptureRequest extends CaptureRequest {
  url: string
  canonicalUrl?: string | null
  referrerUrl?: string | null
  title?: string | null
  readableMarkdown?: string | null
  images?: PageImageInput[] | null
  /** Complete single-file HTML document. Only Vault saves may carry one. */
  htmlSnapshot?: string | null
  /** Base64 PNG or WebP screenshot. Only Vault saves may carry one. */
  visualSnapshot?: string | null
  /** Manual tags the owner typed. Only Vault saves may carry them; none are removed. */
  tags?: string[] | null
  /** Notes the owner typed. Only Vault saves may carry them; they replace earlier notes. */
  notes?: string | null
}

/** Body of `POST /api/ingest/image`. Send `sha256`, `bytes` (Base64) or both. */
export interface ImageCaptureRequest extends CaptureRequest {
  sha256?: string | null
  bytes?: string | null
  url?: string | null
  canonicalUrl?: string | null
  sourcePageUrl?: string | null
  referrerUrl?: string | null
  title?: string | null
}

/** A capture waiting in the outbox, tagged with the route that accepts it. */
export type QueuedCapture =
  | { kind: 'webpage'; request: WebpageCaptureRequest }
  | { kind: 'image'; request: ImageCaptureRequest }

/** Kind of capture route. */
export type CaptureKind = QueuedCapture['kind']

/** Backend route for each capture kind. */
export const captureRoutes = {
  webpage: '/api/ingest/webpage',
  image: '/api/ingest/image',
} as const satisfies Record<CaptureKind, `/api/${string}`>

/** Route that reports which image hashes and canonical URLs the server already stores. */
export const preflightRoute = '/api/ingest/preflight'

/** Body of `POST /api/ingest/preflight`. The backend accepts up to 64 hashes and 64 URLs. */
export interface PreflightRequest {
  sha256Hashes?: string[] | null
  canonicalUrls?: string[] | null
}

/** Answer of `POST /api/ingest/preflight`, following `PreflightResult` in `CaptureRequests.cs`. */
export interface PreflightResult {
  images: Array<{ sha256: string; present: boolean }>
  urls: Array<{ canonicalUrl: string; present: boolean }>
  visualSnapshotsEnabled: boolean
}
