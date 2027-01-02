# Proposal

## Why

Mode 1 passive capture currently hardcodes all observation thresholds in the browser extension: 10 seconds of active page dwell, 1.5 seconds of unbroken viewport image visibility, 50% image viewport ratio, 300x300 px minimum image dimensions, and 32 images per route. Owners have different reading speeds, screen sizes, and browsing habits, so these defaults should be configurable in extension Settings without changing code or rebuilding the extension.

## What Changes

- Extend local passive capture settings (`violet:passiveCapture` in `browser.storage.local`) with a global `thresholds` object covering five capture behavior controls:
  - Page dwell time: `1` to `300` seconds (whole seconds, stored as `1,000`–`300,000` ms, default `10` s).
  - Image visibility time: `0.5` to `30` seconds (`0.1` s steps, stored as `500`–`30,000` ms, default `1.5` s).
  - Image visible ratio: `10%` to `100%` (`1%` steps, stored as integer `10`–`100`, default `50%`).
  - Minimum image size (both natural and rendered width and height): `50` to `4,096` px (whole pixels, default `300` px).
  - Maximum images per route: `1` to `200` (whole count, default `32`).
- Keep backend contract caps (`maxPassiveImageBytes`, `maxReadableMarkdownChars`, `maxPageTitleChars`) and internal DOM/runtime safety guards (`maxWatchedImages`, `maxReadableElements`, `imageReadTimeoutMs`, `routePollIntervalMs`, `maxRememberedImages`) fixed.
- Preserve upgrade compatibility and fail-closed storage validation: existing installs without a `thresholds` key default cleanly without pausing capture, while malformed or out-of-range stored threshold fields revert to defaults and fail closed (paused).
- Deliver the configured thresholds from the background service to passive content scripts inside `PassiveSessionReply` (never by reading `browser.storage.local` from content scripts).
- Apply threshold changes on the next page load or SPA route transition rather than mutating an already-running route mid-read; pause and domain-rule updates continue to apply immediately.
- Add a **Capture thresholds** form with inline validation, **Save**, and **Reset to defaults** actions to the extension Settings page, and update the panel's intro copy to reflect the configured page dwell time.

## Capabilities

### New Capabilities

- `browser-extension-passive-thresholds`: Global configuration, fail-closed persistence, background-to-observer delivery, route-boundary application, and Settings UI for Mode 1 passive capture behavior thresholds.

### Modified Capabilities

<!-- None. Existing main specs (`ai-provider-management`, `browser-extension-observability`, `telegram-bot-management`) require no behavioral changes. -->

## Impact

- Affected package: `src/extension` only (Chrome MV3, Edge MV3, Firefox MV2 builds).
- Shared policy, messaging, and copy modules: `src/lib/passiveCapturePolicy.ts`, `src/lib/passiveObservation.ts`, `src/lib/backgroundMessages.ts`, `src/lib/statusText.ts`.
- Background modules: `src/background/backgroundService.ts`, `src/background/passiveTabSessions.ts`, `src/background/passiveCaptureSettings.ts`.
- Content script observer modules: `src/content/passiveObserver.ts`, `src/content/activeDwellTimer.ts`, `src/content/viewportImageSweeper.ts`.
- Extension UI and docs: `src/components/PassiveCapturePanel.vue`, `README.md`, and unit/component tests and test fixtures under `src/`.
- Permissions and backend: No new browser permissions and no backend API or database changes.
