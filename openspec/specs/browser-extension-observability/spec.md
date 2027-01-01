# browser-extension-observability Specification

## Purpose

Provides local visibility into browser extension capture status, toolbar health indicators, interactive popup diagnostics and quick controls, capture and delivery metrics, and a privacy-redacted recent activity log without adding backend endpoints or browser permissions.

## Requirements

### Requirement: Local capture and delivery metrics tracking
The browser extension SHALL locally persist today (local calendar day) and all-time capture and delivery counters across restarts in extension-origin storage inaccessible to web-page content scripts. Tracked metrics SHALL cover queued and delivered Stream and Vault webpages and images, preflight deduplication hits, bytes uploaded, bytes saved by deduplication, transient retries, server refusals, local drops, and window, last-captured, and last-delivered timestamps.

#### Scenario: Delivered webpage and deduplicated image update counters and byte totals
- **WHEN** the extension queues and delivers a `Stream` webpage capture and a `Stream` image capture whose binary bytes are skipped after a preflight hash hit
- **THEN** both today and all-time counters increment delivered `Stream` webpages by 1, delivered `Stream` images by 1, preflight deduplication hits by 1, bytes uploaded by the transmitted payload sizes, bytes saved by the skipped image byte payload, and the last captured and last delivered timestamps are recorded

#### Scenario: Today counters roll over at local midnight while all-time counters continue
- **WHEN** captures are recorded on one local calendar day and another capture is recorded on the next local calendar day
- **THEN** the today counters reflect only captures from the new local calendar day while all-time counters retain the cumulative totals

#### Scenario: Local drops and delivery failures are counted accurately
- **WHEN** a capture is refused locally because the outbox is full or exceeds size limits, or a delivery attempt fails transiently or is quarantined by the server
- **THEN** the extension increments the corresponding dropped, retry, or quarantined counters for both today and all-time windows

### Requirement: Privacy-redacted recent activity log
The browser extension SHALL maintain a 20-entry newest-first ring buffer of recent capture events in extension-origin storage inaccessible to web-page content scripts. Each entry SHALL store only sanitized hostname, truncated title (up to 120 characters), tier, kind, lifecycle outcome (`queued`, `delivered`, `deduped`, `quarantined`, or `dropped`), refusal or drop reason, byte sizes, and timestamps, never raw URLs, credentials, payloads, server errors, or private-window events.

#### Scenario: Activity entry transitions from queued to delivered in place
- **WHEN** a capture is queued into the outbox and later accepted by the server
- **THEN** the activity log first records the entry with outcome `queued` and later updates that same entry in place to `delivered` (or `deduped` when image bytes were skipped by preflight) if it is still within the 20-entry ring buffer

#### Scenario: Activity log bounds size and strips sensitive URL parts
- **WHEN** more than 20 captures occur, including a page whose URL contained query tokens and fragments
- **THEN** the activity log retains only the 20 newest entries and stores only the hostname without query parameters, credentials, or fragments

#### Scenario: Private window activity is never logged
- **WHEN** the owner browses in a private or incognito window or attempts an explicit save there
- **THEN** no entry is added to the recent activity log

### Requirement: Live sync state and current-tab passive capture status
The browser extension SHALL report whether outbox delivery is currently in flight (`syncing`) and evaluate the active tab on demand to return its passive capture decision, exact skip reason (including missing website access), canonical host, matching effective and exact-host domain rules, and current-route capture phase (`observing` or `captured`) with captured viewport image count.

#### Scenario: Active observed tab reports phase and captured image count
- **WHEN** the owner opens the popup on an allowed webpage after the passive dwell capture has completed and 2 viewport images have been captured on that route
- **THEN** the status reports the tab as captured for the current route with 2 images captured

#### Scenario: Skipped tab reports the exact exclusion reason
- **WHEN** the owner opens the popup on a banking page, a blocked domain, or while website access is not granted
- **THEN** the status reports passive capture as inactive along with the specific reason so the UI can explain why the page is not captured

### Requirement: Quiet-when-healthy toolbar badge and tooltip
The browser extension SHALL manage its global toolbar badge and tooltip across Chromium MV3 and Firefox WebExtensions without overwriting per-tab image-save badges (`✓` or `!`). Global badge priority SHALL be red `!` for attention states (rejected token, delivery error, quarantined items, full outbox, or missing website access while unpaused), violet pending count (`1` through `99+`), gray `||` when paused, and empty when healthy and idle, with a tooltip summarizing status and today's count.

#### Scenario: Healthy idle browsing shows no toolbar badge
- **WHEN** the extension is paired, website access is granted, passive capture is running, no captures are pending or quarantined, and delivery is healthy
- **THEN** the global toolbar badge text is empty and the tooltip summarizes the healthy state and today's capture total

#### Scenario: Delivery error or quarantined capture shows attention badge
- **WHEN** outbox delivery fails or a capture is quarantined by the server
- **THEN** the global toolbar badge displays `!` in red and the tooltip names the problem

#### Scenario: Pending offline captures show queue count badge
- **WHEN** captures are queued in the outbox without an active error state, or once error state clears while captures remain pending
- **THEN** the global toolbar badge displays the pending count (capped at `99+`) in violet

#### Scenario: Paused passive capture shows paused badge
- **WHEN** the owner pauses passive capture while the outbox is empty and healthy
- **THEN** the global toolbar badge displays `||` in neutral gray

### Requirement: Interactive popup status HUD and quick controls
The extension popup SHALL show an interactive status overview above Save to Vault containing a sync health pill, a quick global pause switch when paired, a current-page passive status card with quick domain rule controls for eligible hosts, a conditional alert banner with an inline action (`Send now`, `Allow access`, or `Open settings`), a compact today metrics summary, an expandable list of up to 5 recent activity entries, and the last synced timestamp.

#### Scenario: Owner pauses passive capture and blocks the current site from the popup
- **WHEN** the owner toggles the pause control or changes the current site's domain rule in the popup
- **THEN** the background updates passive capture settings immediately, refreshes active tab observers, updates the popup status card, and updates the toolbar badge

#### Scenario: Popup surfaces delivery errors and allows immediate retry
- **WHEN** queued captures are waiting after a transient delivery failure and the owner opens the popup
- **THEN** the popup displays the delivery alert banner with a `Send now` button that triggers immediate delivery

#### Scenario: Popup shows compact today totals and expandable recent activity
- **WHEN** captures have occurred today and the owner opens the popup and expands recent activity
- **THEN** the popup displays today's page, image, and pending counts and lists up to the 5 most recent redacted activity items with their tier, kind, host or title, and outcome

### Requirement: Settings metrics dashboard, activity log, and reset
The extension Settings page SHALL display Today and All-time capture breakdowns across Stream and Vault webpages and images, delivery and preflight deduplication totals, pending Stream and Vault outbox counts, last captured and last delivered timestamps, the full 20-entry recent activity log, and a confirmed Reset metrics control. Metrics and activity SHALL persist across disconnects and reconnects until the owner confirms a reset.

#### Scenario: Settings displays today and all-time metrics and full recent activity
- **WHEN** the owner opens Settings after passive and Vault captures have been queued, delivered, deduplicated, or quarantined
- **THEN** Settings displays accurate Today and All-time counters, deduplication savings, delivery timestamps, and up to 20 recent activity entries

#### Scenario: Confirmed reset clears metrics and recent activity
- **WHEN** the owner clicks Reset metrics in Settings and confirms the dialog
- **THEN** all today and all-time counters reset to zero, the recent activity log empties, and the all-time start timestamp updates to the current time
