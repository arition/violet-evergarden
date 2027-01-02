# Design

## Context

See `proposal.md` for motivation and scope.

Several existing architecture constraints in `src/extension` govern how configurable thresholds fit in:
- **Content-script storage isolation**: Firefox does not yet isolate `browser.storage.local` from content scripts (Bugzilla 1724754), so passive content scripts never read extension storage directly. The background owns `violet:passiveCapture` in [passiveCaptureSettings.ts](file:///g:/llm/violet-evergarden-passive-thresholds/src/extension/src/background/passiveCaptureSettings.ts) and pushes decisions to observers via runtime messages.
- **Fail-closed settings parsing**: [readPassiveCaptureSettings](file:///g:/llm/violet-evergarden-passive-thresholds/src/extension/src/lib/passiveCapturePolicy.ts) currently expects `{ paused: boolean, rules: DomainRule[] }` and pauses capture if any field is malformed. Existing installs already hold records without threshold fields.
- **Immutable `IntersectionObserver` threshold**: [ViewportImageSweeper](file:///g:/llm/violet-evergarden-passive-thresholds/src/extension/src/content/viewportImageSweeper.ts) constructs `new IntersectionObserver(..., { threshold: [0, passiveImageVisibleRatio] })`. Changing the ratio requires disconnecting and recreating the `IntersectionObserver`.
- **Polling Settings page**: [useExtensionStatus](file:///g:/llm/violet-evergarden-passive-thresholds/src/extension/src/composables/useExtensionStatus.ts) refreshes status every 5 seconds while Settings is open, so form inputs in [PassiveCapturePanel.vue](file:///g:/llm/violet-evergarden-passive-thresholds/src/extension/src/components/PassiveCapturePanel.vue) must preserve unsaved drafts across polls.

## Goals / Non-Goals

**Goals:**
- Represent all five capture behavior thresholds as exact integers in a shared `PassiveCaptureThresholds` value object with one validation/normalization source of truth.
- Keep upgrades from existing `violet:passiveCapture` records seamless while preserving fail-closed behavior for corrupted stored records.
- Deliver thresholds exclusively from the background via `PassiveSessionReply` and latch them per route in `PassiveObserver` so open routes stay stable while new page loads and SPA route transitions pick up new thresholds.
- Provide an accessible Settings form matching the repository's form patterns (`CaptureSettingsForm.vue` and `PassiveCapturePanel.vue`) with zero new permissions or backend changes.

**Non-Goals:**
- Per-domain threshold overrides (all five thresholds are global).
- Making backend contract limits (`maxPassiveImageBytes`, `maxReadableMarkdownChars`, `maxPageTitleChars`) or DOM/network safety guards (`maxWatchedImages`, `maxReadableElements`, `imageReadTimeoutMs`, `routePollIntervalMs`, `maxRememberedImages`) user-configurable.
- Mid-route live retiming of an already-running page dwell timer or image visibility timer.

## Decisions

### 1. Nested `thresholds` object using exact integer units
Extend `PassiveCaptureSettings` in `src/lib/passiveCapturePolicy.ts` with a nested `thresholds: PassiveCaptureThresholds` object:

```ts
export interface PassiveCaptureThresholds {
  /** Active time on one route before readable content is captured (1,000..300,000 ms, step 1,000). */
  pageDwellMs: number
  /** Continuous time an image must stay in view before capture (500..30,000 ms, step 100). */
  imageVisibleMs: number
  /** Share of an image's area that must be inside the viewport (10..100 percent, step 1). */
  imageVisiblePercent: number
  /** Smallest natural and rendered width and height of a captured image (50..4,096 px, step 1). */
  minImageSidePx: number
  /** Maximum viewport images captured from one route (1..200, step 1). */
  maxImagesPerRoute: number
}
```

- *Rationale*: Storing `imageVisiblePercent` as an integer `10..100` (converting via `imageVisiblePercent / 100` only when passed to `IntersectionObserver`) avoids IEEE 754 float drift during UI round-trips and validation (for example, `0.57 * 100 === 56.99999999999999`). Storing `pageDwellMs` (multiples of `1,000`) and `imageVisibleMs` (multiples of `100`) keeps every stored field a safe integer validated with `Number.isSafeInteger`, min/max bounds, and modulo step checks. Nesting `thresholds` keeps `PassiveCaptureSettings`, `BackgroundRequest`, and `PassiveSessionReply` compact and lets tests pass a single typed object.
- *Alternatives considered*:
  - Flat fields on `PassiveCaptureSettings` (`pageDwellMs`, `imageVisibleMs`, ...): duplicates five fields across settings, message schemas, and replies.
  - Storing `imageVisibleRatio` as a float `0.1..1.0`: requires epsilon comparisons for `0.01` step validation and `Math.round` on every UI conversion.

### 2. Upgrade-safe, fail-closed `readPassiveCaptureSettings`
In `readPassiveCaptureSettings(stored)`:
- When `record.thresholds === undefined`: populate `defaultPassiveCaptureThresholds` and treat `thresholds` as well-formed (does NOT trigger fail-closed pause).
- When `record.thresholds` is present: require a non-null plain object whose five fields all pass `isValidThreshold*` checks. If any field is invalid or missing, mark `isWellFormed = false` (forcing `paused: true`), keep any individually valid field, and substitute defaults for invalid fields.

- *Rationale*: Existing users upgrading the extension have `{ paused: false, rules: [...] }` in `browser.storage.local` and should keep capturing uninterrupted. Corrupted storage continues to fail closed in line with existing privacy policy guarantees.
- *Alternatives considered*:
  - Silently clamping malformed stored numbers without pausing: weakens the existing fail-closed invariant when storage is corrupted.
  - Treating missing `thresholds` as malformed: would silently pause passive capture for every existing user on upgrade.

### 3. Single atomic `passive/set-thresholds` background request
Add `{ type: 'passive/set-thresholds'; thresholds: PassiveCaptureThresholds }` to `BackgroundRequest` and `'invalid-thresholds'` to `BackgroundProblem` in `src/lib/backgroundMessages.ts`.

- *Rationale*: Matches the explicit Save form and Reset to defaults button (Reset sends `defaultPassiveCaptureThresholds` through the same action). Both `isBackgroundRequest` (shape/bounds check) and `BackgroundService.carryOut` validate via a shared `isValidPassiveCaptureThresholds` guard so invalid runtime messages are rejected cleanly. Writing uses `updatePassiveSettings` (which serializes writes through `passiveSettingsQueue`), without needing to send a new command type to running tabs.
- *Alternatives considered*:
  - Five separate `passive/set-*` messages: creates partial-save states if one fails and adds boilerplate.
  - Separate `passive/reset-thresholds` message: unnecessary when the client already shares `defaultPassiveCaptureThresholds`.

### 4. Threshold delivery via `PassiveSessionReply` and route-boundary latching
Include `thresholds: PassiveCaptureThresholds` on the active branch of `PassiveSessionReply`:

```ts
export type PassiveSessionReply =
  | { capture: 'none'; queued: boolean }
  | {
      capture: 'pages' | 'pages-and-images'
      sessionId: string
      queued: boolean
      thresholds: PassiveCaptureThresholds
    }
```

Keep `PassiveBackgroundCommand` (`passive/policy` and `passive/ping`) unchanged.

In `PassiveTabSessions.handleRequest`:
- Read `settings.thresholds` alongside the policy evaluation (by extending `PassiveCaptureGate` or exposing `passiveCaptureConfigFor(tab)` / returning `thresholds` from `evaluatePassiveTab`) so the policy check and thresholds come from the same `loadPassiveCaptureSettings()` read.
- Attach `thresholds` to every non-`'none'` `PassiveSessionReply`.

In `PassiveObserver`:
- Track `private activeThresholds: PassiveCaptureThresholds = defaultPassiveCaptureThresholds` and `private pendingRouteThresholds = true`.
- Set `pendingRouteThresholds = true` in the constructor, inside `idle()`, and inside `changeRoute()`.
- Inside `apply(reply)`:
  - When `reply.capture === 'none'`, call `idle()` (existing behavior; immediately stops paused/blocked tabs).
  - When `reply.capture !== 'none'` and `this.pendingRouteThresholds` is true (initial `passive/hello` after page load or idle, or the `passive/check` following `changeRoute()`), latch `this.activeThresholds = reply.thresholds`, set `this.pendingRouteThresholds = false`, update `this.dwell.setThreshold(activeThresholds.pageDwellMs)`, and apply image thresholds to `this.images.configure(imageConfig)`.
  - On focus/visibility return `passive/check` (same route), `passive/page` / `passive/image` replies, `passive/ping` recovery while a session is already active, or `passive/policy` commands: `pendingRouteThresholds` is `false`, so the current route keeps its latched thresholds.
- Note on `passive/policy` upgrading `'pages'` -> `'pages-and-images'` on the same route: `images.start(isActive)` runs with the route's already-latched `activeThresholds`.
- Note on `BackgroundService.updatePassiveSettings`: changing thresholds alone does not need to stop or interrupt active tabs; calling `refreshAll()` remains safe because `passive/policy` does not carry thresholds or alter `pendingRouteThresholds`, and any tab not yet observed (or newly unpaused) still gets checked.

In `ActiveDwellTimer` and `ViewportImageSweeper`:
- `ActiveDwellTimer.setThreshold(thresholdMs: number)`: updates `this.thresholdMs` (called before restarting/activating a new route).
- `ViewportImageSweeper.configure(config: ImageSweeperConfig)`: stores `visibleMs`, `visibleRatio` (`imageVisiblePercent / 100`), and `minImageSidePx`. If the `IntersectionObserver` is active and `visibleRatio` changed during a route reset, disconnect and recreate the `IntersectionObserver` with `{ threshold: [0, visibleRatio] }` and re-observe watched images in `reset()`.

- *Rationale*: Enforces the route-boundary contract cleanly across both full page loads and SPA route transitions, avoids mutating running timers mid-read, keeps `passive/policy` minimal, and handles `IntersectionObserver`'s immutable threshold cleanly.
- *Alternatives considered*:
  - Sending `thresholds` on `passive/policy`: encourages mid-route mutation and adds complexity to `PassiveBackgroundCommand` validation without matching the chosen route-boundary semantics.
  - Recreating `PassiveObserver` or forcing `passive/hello` on every `changeRoute()`: loses document session continuity unnecessarily when `passive/check` already handles SPA route transitions.

### 5. Settings UI form and draft preservation in `PassiveCapturePanel.vue`
Add a **Capture thresholds** `<form>` inside `PassiveCapturePanel.vue` (between the global pause switch and **Always skipped**, or right below **Always skipped** before **Domain rules**; placing it right below the pause switch groups global passive capture controls together before exclusions and per-domain rules):
- Five numeric inputs (`type="number"` with explicit `inputmode="numeric"` / `inputmode="decimal"`, `min`, `max`, `step`, labels, hints, and `aria-invalid`/`aria-describedby` error messages):
  1. Page dwell time (`seconds`, `1`–`300`, step `1`)
  2. Image visibility wait (`seconds`, `0.5`–`30`, step `0.1`)
  3. Image visible area (`%`, `10`–`100`, step `1`, with a short note that `100%` may skip images taller than the viewport)
  4. Minimum image size (`px`, `50`–`4,096`, step `1`)
  5. Maximum images per route (`1`–`200`, step `1`)
- Track draft strings in local refs plus a `isDirty` flag (or per-field dirty tracking). When `status.passiveCapture.thresholds` changes from the background (e.g. initial load or after a save/reset), sync the form fields only when not dirty (and clear dirty state on successful save or reset). That ensures the 5-second status poll never wipes in-progress edits.
- Validate all five fields on submit using pure helper parsers in `src/lib/passiveCapturePolicy.ts` (or a dedicated formatter/parser helper), display per-field errors, and focus the first invalid input.
- Provide **Save thresholds** (`type="submit"`) and **Reset to defaults** (`type="button"`, disabled while busy or when stored and draft values already equal defaults), plus a `role="status"` confirmation line (`Capture thresholds saved.` / `Capture thresholds reset to defaults.`).
- Update the panel's intro sentence to display the saved page dwell time (singular/plural: `1 second` vs `10 seconds`).

## Architecture Overview

```text
  [PassiveCapturePanel.vue]
   * Capture thresholds form (draft-safe across 5s poll)
   * Save / Reset -> act({ type: 'passive/set-thresholds', thresholds })
              |
              v runtime.sendMessage
  [BackgroundService]
   * validates PassiveCaptureThresholds
   * writes violet:passiveCapture { paused, rules, thresholds }
   * passiveCaptureConfigFor(tab) -> decision + thresholds
              |
              v
  [PassiveTabSessions]
   * passive/hello reply -> { capture, sessionId, queued, thresholds }
   * passive/check reply -> { capture, sessionId, queued, thresholds }
   * passive/policy cmd  -> unchanged (immediate pause/rule enforcement)
              |
              v runtime reply
  [PassiveObserver]
   * latches thresholds on initial hello & SPA changeRoute() only
   +---> ActiveDwellTimer (pageDwellMs)
   +---> ViewportImageSweeper (imageVisibleMs, visibleRatio, minImageSidePx)
   +---> maxImagesPerRoute cap
```

## Risks / Trade-offs

- [100% image visible ratio skips images taller than the viewport or affected by subpixel rounding] -> Allow `100%` per user choice and include a concise hint under the field explaining that images taller than the screen may never reach `100%` visibility.
- [Background service worker restart triggers `passive/ping` -> `passive/hello` on an open tab] -> Because `PassiveObserver` preserves `pendingRouteThresholds = false` when a session was already active (`sessionId !== null`), worker suspension recovery does not unexpectedly alter thresholds mid-route. If the tab was idle (`sessionId === null`), `pendingRouteThresholds` is true and the new session picks up current thresholds.
- [Existing unit tests construct `PassiveCaptureSettings` literals `{ paused: false, rules: [] }` without `thresholds`] -> Update shared test fixtures (`statusFixtures.ts`, `passiveCapturePolicy.test.ts`, etc.) to include `thresholds: defaultPassiveCaptureThresholds` (or use `defaultPassiveCaptureSettings`), and update `FakeIntersectionObserver` in `passivePageHarness.ts` to capture `options?.threshold` so tests can verify `IntersectionObserver` threshold behavior.
- [Numeric input edge cases such as `1e2`, `10.0`, trailing spaces, or browser `type="number"` empty-string behavior] -> Use `novalidate` on the form and strict regex/integer parsing (matching `CaptureSettingsForm.vue`), rejecting scientific notation or extra decimal places with clear inline hints.

## Migration Plan

- No backend deployment, API change, or permission change is needed.
- Existing extension installs storing `{ paused, rules }` in `browser.storage.local["violet:passiveCapture"]` automatically resolve `thresholds` to `defaultPassiveCaptureThresholds` on load and write the full object on the next settings change.
- Rollback simply reverts the extension bundle; older versions ignore unknown keys on `violet:passiveCapture` (`readPassiveCaptureSettings` only checks `paused` and `rules`).
