# Tasks

## 1. Shared Contracts and Formatting Helpers

- [x] 1.1 Define shared status, metrics, activity, and current-tab status types in `src/extension/src/lib/extensionStatus.ts` (adding `syncing`, `metrics`, `pendingByTier` on `OutboxSummary`, `ExtensionMetrics`, `CaptureCounters`, `RecentActivityItem`, and `CurrentTabStatus`), update `src/extension/src/lib/backgroundMessages.ts` with `tab/status` and `metrics/reset` requests and validators, and verify with unit tests covering message validation and default zeroed counters.
- [x] 1.2 Add domain rule inspection helpers in `src/extension/src/lib/passiveCapturePolicy.ts` (returning canonical host, matching effective rule, and exact-host rule) and plain-language descriptions/formatters in `src/extension/src/lib/statusText.ts` (passive skip reasons, sync health labels, activity outcomes, byte sizes, and relative/clock timestamps), and verify with unit tests in `passiveCapturePolicy.test.ts` and `statusText.test.ts`.

## 2. IndexedDB Metrics and Activity Store

- [x] 2.1 Implement `ExtensionMetricsStore` in `src/extension/src/background/extensionMetrics.ts` backed by extension-origin IndexedDB (`violet-metrics`) to persist local-day `today` and `allTime` counters, timestamps (`startedAt`, `lastCapturedAt`, `lastDeliveredAt`), and a 20-entry redacted recent activity ring buffer with hostname extraction, 120-character title truncation, in-place outcome updates by `activityId`, local-midnight rollover, and full reset.
- [x] 2.2 Add unit tests in `src/extension/src/background/extensionMetrics.test.ts` using `fake-indexeddb` and a controlled clock verifying counter increments across Stream/Vault and webpage/image captures, preflight dedup saved-byte accounting, local midnight rollover, 20-entry ring buffer eviction, sensitive URL stripping, in-place queued-to-delivered updates, restart persistence, and reset; verify `pnpm --filter extension test -- extensionMetrics` passes.

## 3. Outbox, Courier, and Passive Tab Instrumentation

- [x] 3.1 Extend `CaptureOutbox` in `src/extension/src/background/captureOutbox.ts` to attach optional `tier`, `activityId`, `host`, and `title` metadata on newly enqueued entries, report `pendingByTier` (`stream`, `vault`) in `OutboxSummary` with backward-compatible fallback for older rows, and update `src/extension/src/background/captureOutbox.test.ts` to verify pending tier counts and legacy row handling.
- [x] 3.2 Update `OutboxCourier` in `src/extension/src/background/outboxCourier.ts` to expose `isDelivering`, compute wire bytes sent and preflight deduplication bytes saved, and emit delivery, dedup, retry, quarantine, and credentials-rejected lifecycle hooks; verify with unit tests in `src/extension/src/background/imagePreflight.test.ts` and `backgroundService.test.ts`.
- [x] 3.3 Extend `PassiveTabSessions` in `src/extension/src/background/passiveTabSessions.ts` to track per-route phase (`observing` vs. `captured`) and captured viewport image counts per active route, and wire `ExtensionMetricsStore`, `tab/status`, and `metrics/reset` into `src/extension/src/background/backgroundService.ts`, `src/extension/src/entrypoints/background.ts`, and `src/extension/src/test/backgroundHarness.ts`. Verify background metrics persistence across disconnects/restarts and per-tab status evaluation via `pnpm --filter extension test -- backgroundService passiveCapture`.

## 4. Quiet-When-Healthy Toolbar Badge and Tooltip

- [x] 4.1 Implement `ToolbarBadge` in `src/extension/src/background/toolbarBadge.ts` targeting `browser.action ?? browser.browserAction` to render the global badge and tooltip in strict priority order (red `!` for attention states, violet `1`..`99+` for pending outbox, neutral gray `||` when paused, empty text when healthy and idle) without touching per-tab badges set by `showImageSaveResult`.
- [x] 4.2 Wire `ToolbarBadge` updates into `BackgroundService` lifecycle hooks and `src/extension/src/entrypoints/background.ts` (startup, request handling, capture enqueue, delivery completion/failure, and permission changes), and add unit tests in `src/extension/src/background/toolbarBadge.test.ts` verifying priority transitions, tooltip copy, `99+` capping, and preservation of per-tab image-save badges; verify `pnpm --filter extension test -- toolbarBadge` passes.

## 5. Interactive Popup Status HUD and Quick Controls

- [ ] 5.1 Build reusable UI components (`src/extension/src/components/RecentActivityList.vue` and `src/extension/src/components/PopupStatusPanel.vue`) and update `src/extension/src/composables/useExtensionStatus.ts` and `src/extension/src/entrypoints/popup/PopupApp.vue` to show the sync health pill, quick pause switch, current-page status card with quick domain rule selector, conditional delivery/quarantine/full/website-access alert banner with inline action, compact today counters, expandable 5-item recent activity list, and last synced timestamp above `Save to Vault`.
- [ ] 5.2 Update and expand `src/extension/src/entrypoints/popup/PopupApp.test.ts` to verify sync pills, current-tab observing/captured/skipped states, pausing and setting/removing a domain rule from the popup, inline delivery retry and website-access actions, compact today counts, and expanding the 5-item recent activity list; verify `pnpm --filter extension test -- PopupApp` passes.

## 6. Settings Metrics Dashboard and Activity Log

- [ ] 6.1 Create `src/extension/src/components/MetricsPanel.vue` showing Today vs. All-time Stream/Vault and webpage/image breakdowns, delivery and preflight deduplication stats, last captured and last delivered timestamps, the full 20-entry `RecentActivityList`, and a confirmed `Reset metrics` dialog, update `src/extension/src/components/OutboxPanel.vue` to display pending counts broken down by Stream and Vault, and mount `MetricsPanel` in `src/extension/src/entrypoints/options/OptionsApp.vue`.
- [ ] 6.2 Update and expand `src/extension/src/entrypoints/options/OptionsApp.test.ts` to verify Today and All-time counters, deduplication savings, Stream/Vault pending breakdown, 20-item recent activity rendering, persistence across disconnect, and confirmed reset behavior; verify `pnpm --filter extension test -- OptionsApp` passes.

## 7. Cross-Target Verification

- [ ] 7.1 Run formatting, linting, typechecking, the full extension test suite, and all three browser builds (`pnpm --filter extension format:check`, `pnpm --filter extension lint`, `pnpm --filter extension typecheck`, `pnpm --filter extension test`, `pnpm --filter extension build`, `pnpm --filter extension build:edge`, `pnpm --filter extension build:firefox`) and verify every check succeeds cleanly.
