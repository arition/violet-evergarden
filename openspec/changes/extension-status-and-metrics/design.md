# Design

## Context

See `proposal.md` for motivation and scope.

Several constraints in the current `src/extension` codebase shape how status and metrics fit in:
- `CaptureOutbox` ([captureOutbox.ts](file:///g:/llm/violet-evergarden/src/extension/src/background/captureOutbox.ts)) stores queued entries and serialized bodies in extension-origin IndexedDB (`violet-outbox`, v1). Metadata rows currently hold `seq`, `serverOrigin`, `pairingId`, `kind`, `byteSize`, and `quarantine`, without `tier` or display metadata.
- `deviceConnection.ts` notes that Firefox does not yet isolate `browser.storage.local` from content scripts (Bugzilla 1724754). Keeping recent hosts and titles out of `storage.local` avoids exposing browsing history to page content scripts.
- `wxt.config.ts` intentionally omits the `tabs` permission, relying on `activeTab` and optional website access (`http://*/*`, `https://*/*`). When the owner clicks the toolbar icon to open the popup, `activeTab` lets both the popup and background read the active tab's URL and title even if optional website access is off.
- `OutboxCourier` ([outboxCourier.ts](file:///g:/llm/violet-evergarden/src/extension/src/background/outboxCourier.ts)) already runs preflight deduplication, uploads captures, handles retries/backoff, and tracks an in-flight drain promise (`this.running`), though it does not expose that state or report outcomes to any metrics store.
- `PassiveTabSessions` ([passiveTabSessions.ts](file:///g:/llm/violet-evergarden/src/extension/src/background/passiveTabSessions.ts)) manages in-memory sessions per tab and already knows when `passive/page` or `passive/image` captures are queued.
- `showImageSaveResult` in [vaultCapture.ts](file:///g:/llm/violet-evergarden/src/extension/src/background/vaultCapture.ts) already writes per-tab badge text and tooltip via `browser.action ?? browser.browserAction` for right-click Vault image saves.

## Goals / Non-Goals

**Goals:**
- Provide accurate, persistent local counters (today and all-time) and a 20-entry redacted activity log isolated in extension-origin IndexedDB.
- Expose live sync state and accurate per-tab passive capture status (including exact skip reasons and per-route capture phase) with zero new manifest permissions.
- Keep the toolbar badge quiet when healthy, highlight actionable states clearly, and preserve per-tab image-save toasts across Chrome MV3, Edge MV3, and Firefox MV2.
- Reuse existing background mutation routes for popup quick controls so popup and settings share one source of truth.
- Keep every unit and UI test deterministic with injectable clocks and `fake-indexeddb`.

**Non-Goals:**
- Adding any new backend API endpoints or widening Device Token scopes beyond `/api/ingest/*`.
- Storing raw URLs with query strings, capture payloads, raw server error bodies, or incognito tab events in metrics or activity logs.
- Displaying a live second-by-second dwell countdown in the popup (phase-based status is sufficient and avoids polling content scripts).

## Decisions

### 1. Dedicated IndexedDB store (`violet-metrics`) for counters and recent activity
Store metrics counters and the 20-item recent activity ring buffer in a new extension-origin IndexedDB database (`violet-metrics`, version 1) managed by a new `ExtensionMetricsStore` background module, rather than storing them in `browser.storage.local` or folding them into `violet-outbox`.

- *Rationale*: IndexedDB in the background worker is scoped to the extension origin (`chrome-extension://` / `moz-extension://`), so web-page content scripts cannot read it on Chromium or Firefox. Separating `violet-metrics` from `violet-outbox` keeps the FIFO delivery queue independent from telemetry and lets `ExtensionMetricsStore` own its own schema and tests via `fake-indexeddb`.
- *Alternatives considered*:
  - Storing counters in `browser.storage.local` and activity in IndexedDB: splits atomic updates across two storage engines.
  - Adding stores to `violet-outbox` (schema v2): couples delivery queue lifecycle with telemetry resets and complicates outbox-only unit tests.

### 2. Optional metadata fields on `OutboxEntry` for tier breakdown and in-place activity updates
Add optional fields (`tier?: CaptureTier`, `activityId?: string`, `host?: string | null`, `title?: string | null`) to `OutboxEntry` in `captureOutbox.ts` when queueing new captures.

- *Rationale*: IndexedDB object stores accept additional non-indexed fields without a schema version bump or data migration. This gives `OutboxSummary` cheap `pendingByTier` (`stream`, `vault`) counts without reading `bodyStore`, and lets `OutboxCourier` pass `tier`, `activityId`, `host`, `title`, and `byteSize` to `ExtensionMetricsStore` when a delivery succeeds, deduplicates, or quarantines. Legacy entries created before this upgrade gracefully infer `tier` from the JSON body during delivery (or default to `Stream` in summaries if absent).
- *Alternatives considered*: Parsing every serialized body in `bodyStore` during `summarize()` would read megabytes of HTML snapshots or Base64 images on every 5-second status poll.

### 3. Redacted activity entries and in-place lifecycle transitions
When a capture is attempted:
- Extract `host` using `new URL(sanitizedUrl).hostname` (never storing path, query string, credentials, or fragment) and truncate `title` to 120 characters (stripping null bytes and collapsing whitespace).
- Assign a generated `activityId` (`crypto.randomUUID()`).
- Record an activity entry with outcome `queued` on successful enqueue, or `dropped` (with reason `outbox-full` or `too-large`) on local refusal.
- When `OutboxCourier` finishes an entry, update the matching `activityId` in the ring buffer in place to `delivered`, `deduped` (with `savedBytes`), or `quarantined` (with `QuarantineReason`). If the entry aged past the 20-item buffer before delivery completed, append a fresh entry at the head and trim to 20 so recent deliveries stay visible.
- Calculate `savedBytes` on a preflight hit as `Buffer/UTF-8 byteLength(fullBody) - byteLength(referenceBody)` so byte accounting reflects actual wire savings.
- Track today buckets by local calendar date string (`YYYY-MM-DD` derived from the injected `now()` clock). When reading or mutating metrics on a new local day, zero the `today` bucket while preserving `allTime`.

### 4. On-demand current-tab status query and route phase tracking
Add a new `BackgroundRequest` variant `{ type: 'tab/status'; tabId: number }` returning a `CurrentTabStatus` snapshot (either alongside `ExtensionStatus` or in a dedicated typed response helper).

- *Rationale*: In the popup, the UI queries the active tab via `browser.tabs.query({ active: true, currentWindow: true })` (already done in `VaultSavePanel.vue`) and sends its `tabId` to the background. Because the popup opened from a user action, `activeTab` lets the background call `browser.tabs.get(tabId)` and evaluate `passiveCaptureFor(tab)` plus `hasWebsiteAccess()` against the browser's authoritative tab record.
- Extend `PassiveSession` in `passiveTabSessions.ts` to track per-route progress (`routeUrl`, `pageCaptured: boolean`, `imagesCaptured: number`), resetting on `passive/hello` or when `passive/check` reports a new URL, and incrementing when `passive/page` or `passive/image` is queued. This gives the popup `observing` vs. `captured (+ N images)` with zero extra content-script IPC.
- Also compute `host`, `effectiveRule`, and `exactHostRule` in `passiveCapturePolicy.ts` so the popup's quick domain rule dropdown knows whether a rule is set directly on the current host, inherited from a parent domain (e.g. a parent block that still applies), or overridden by a built-in sensitive exclusion.

### 5. Quiet-when-healthy global toolbar badge controller
Create a `ToolbarBadge` controller in `src/background/toolbarBadge.ts` using `browser.action ?? browser.browserAction`.

- *Rationale*: Global badge calls (`setBadgeText({ text })` without `tabId`) never overwrite per-tab overrides created by `showImageSaveResult(tabId, reply)`. That means right-click image-save feedback (`✓` / `!`) naturally wins on that tab until navigation clears it, while the global badge reflects extension-wide state everywhere else:
  1. Attention (`!` on `#b91c1c`): `issue !== null` OR `delivery !== null` OR quarantined count > 0 OR outbox is full OR (`connection !== null && !passiveCapture.paused && !websiteAccess`).
  2. Pending (`String(pending)` or `'99+'` on `#6d28d9`): `connection !== null && outbox.pending > 0`.
  3. Paused (`'||'` on `#525252`): `connection !== null && passiveCapture.paused`.
  4. Quiet (`''`): all other states (healthy idle or fresh unpaired install).
- Update the global badge and tooltip (`setTitle({ title })`) whenever `BackgroundService` finishes a request, enqueues a capture, finishes or fails a delivery attempt, changes connection/pairing state, or handles permission changes and worker startup.

### 6. Reusing background mutations for interactive popup controls
- Reuse existing `passive/set-paused`, `passive/set-rule`, `passive/remove-rule`, and `outbox/deliver` requests from the popup via `useExtensionStatus()`.
- Add `{ type: 'metrics/reset' }` to `BackgroundRequest` for the confirmed reset action in Settings.
- Allow the popup's `Allow access` button (when website access is missing) to call `browser.permissions.request({ origins: websiteAccessOrigins })` directly inside the click handler (before any `await`, preserving Firefox's user-gesture requirement as already done in `PassiveCapturePanel.vue`).
- Widen the popup slightly from `w-80` to `w-96` (384px) if needed so the status card, quick domain rule control, metrics strip, and Save to Vault fit comfortably without awkward wrapping.

## Architecture Overview

```text
  [PopupApp.vue]                 [OptionsApp.vue]
   * PopupStatusPanel.vue         * MetricsPanel.vue (Today/All-time + 20 log + Reset)
   * RecentActivityList.vue (5)   * Existing Connection / Passive / Outbox panels
   * VaultSavePanel.vue
          |                               |
          +---------------+---------------+
                          | runtime.sendMessage
                          v
                 [BackgroundService]
                  * status() -> ExtensionStatus (+ syncing, metrics, outbox.pendingByTier)
                  * tabStatus(tabId) -> CurrentTabStatus
                  * handleRequest('metrics/reset' | existing actions)
          +-------+-------+-------+--------+
          |               |                |
          v               v                v
  [PassiveTabSessions] [OutboxCourier]  [ToolbarBadge]
   * route phase &      * syncing flag   * global badge & tooltip
     image counts       * dedup/bytes    * preserves per-tab Vault
                          hooks            image toast
          |               |
          +-------+-------+
                  |
                  v
         [ExtensionMetricsStore]  <-- IndexedDB ("violet-metrics")
          * today + allTime counters
          * 20-item redacted activity ring buffer
```

## Risks / Trade-offs

- [MV3 service worker suspension resets in-memory `PassiveTabSessions` route progress] -> Acceptable: persisted counters and the recent activity log live in IndexedDB and survive restarts; when a suspended worker wakes and re-pings an observer, the tab seamlessly resumes as `observing` and recent captures remain visible in the activity log.
- [Popup `w-96` height with both interactive status and Save to Vault] -> Keep recent activity collapsed by default behind a disclosure toggle (`Recent activity (N)`) and render the alert banner only when an actionable problem exists, keeping Save to Vault immediately reachable without scrolling.
- [Firefox `browser.permissions.request` loses user gesture across async boundaries] -> Any "Allow website access" or "Allow server access" click in the popup calls `browser.permissions.request` synchronously before awaiting background refresh, matching `PassiveCapturePanel.vue` and `OutboxPanel.vue`.
- [Existing outbox rows created before this change lack `tier` and `activityId`] -> Treat the new `OutboxEntry` fields as optional; fall back cleanly during `summarize()` and delivery metrics recording so upgrades require no destructive reset.
- [Clock changes or timezone travel shifting local midnight] -> Key the `today` bucket by formatted local `YYYY-MM-DD`; if the date string differs from the stored key, rotate `today` cleanly without corrupting `allTime`.

## Migration Plan

- No server deployment or database migration is required.
- Upgrading the extension creates the new `violet-metrics` IndexedDB database on first open with zeroed counters and `startedAt = now()`.
- Existing `violet-outbox` entries continue to deliver normally; newly queued entries carry `tier`, `activityId`, `host`, and `title`.
- Rollback simply reverts the extension bundle; `violet-outbox` remains v1 and backward compatible.
