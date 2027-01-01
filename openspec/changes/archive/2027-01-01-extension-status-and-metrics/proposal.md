# Proposal

## Why

The browser extension gives almost no feedback while browsing or after captures run. The toolbar icon stays silent except after a right-click image save, the popup only lists basic connection text and a pending count, and settings expose no historical capture counts, deduplication savings, or recent activity. Owners cannot tell at a glance whether the current page is being observed, why a page was skipped, or whether passive and explicit captures are reaching the server.

## What Changes

- Add a local extension metrics and recent activity store in extension-origin IndexedDB. It records today (local calendar day) and all-time counters across Stream and Vault tiers and webpage and image kinds, preflight deduplication hits and saved bytes, bytes uploaded, retries, server refusals, local drops, timestamps for last capture and last delivery, and a bounded ring buffer of the 20 most recent captures or refusals.
- Add live sync state (`syncing`) and current-tab passive capture status (observing, pages-only, captured with captured image count, or skipped with the exact policy reason and matching domain rule) to the background service.
- Add an ambient toolbar badge and tooltip controller that stays quiet when healthy and highlights errors, pending outbox counts, or paused capture without clobbering the per-tab image save toast.
- Upgrade the popup into an interactive status HUD above Save to Vault, with a sync health indicator, quick pause toggle, current-page passive status with quick domain rule control, conditional delivery/outbox alert banner, compact today counters, and an expandable list of the 5 most recent activity items.
- Add a metrics and recent activity panel to the Settings page showing today vs. all-time breakdowns, delivery and deduplication stats, the full 20-item recent activity log, and a confirmed action to reset metrics and clear activity.
- Keep all status and metrics local to the extension with zero backend API changes.

## Capabilities

### New Capabilities

- `browser-extension-observability`: Local extension status reporting, quiet-when-healthy toolbar badge and tooltip feedback, interactive popup page status and quick controls, IndexedDB-backed capture and delivery metrics, and a privacy-redacted recent activity log.

### Modified Capabilities

<!-- None. Existing specs remain in the unarchived initial-platform-blueprint change and their requirements are unchanged. -->

## Impact

- Affected package: `src/extension` only (Chrome MV3, Edge MV3, Firefox MV2 builds).
- Background modules: `backgroundService.ts`, `outboxCourier.ts`, `captureOutbox.ts`, `passiveTabSessions.ts`, `vaultCapture.ts`, `entrypoints/background.ts`, plus new background modules for the IndexedDB metrics store and toolbar badge controller.
- Shared types and messaging: `lib/extensionStatus.ts`, `lib/backgroundMessages.ts`, `lib/statusText.ts`, plus new metrics and tab-status helpers.
- Extension UI: `entrypoints/popup/PopupApp.vue`, `entrypoints/options/OptionsApp.vue`, `composables/useExtensionStatus.ts`, and new Vue components for popup status/activity and settings metrics/activity.
- Permissions and backend: No new browser permissions and no backend API or database changes.
