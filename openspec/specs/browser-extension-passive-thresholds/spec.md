# browser-extension-passive-thresholds Specification

## Purpose

Allows the owner to configure global Mode 1 passive capture behavior thresholds in the browser extension—page dwell time, image visibility wait time, image viewport visibility ratio, minimum image dimensions, and maximum images per route—with strict bounds validation, fail-closed persistence, and route-boundary application.

## Requirements

### Requirement: Configurable global passive capture thresholds and bounds
The extension SHALL support five global passive capture thresholds with inclusive bounds and steps: page dwell (`1`–`300` s, step `1` s, default `10` s), image visibility (`0.5`–`30` s, step `0.1` s, default `1.5` s), image visible area (`10%`–`100%`, step `1%`, default `50%`), minimum natural and rendered image side (`50`–`4,096` px, step `1` px, default `300` px), and max images per route (`1`–`200`, step `1`, default `32`). Invalid updates SHALL be rejected unchanged.

#### Scenario: Fresh install uses default passive capture thresholds
- **WHEN** the extension runs with no stored passive capture settings
- **THEN** passive capture uses a `10`-second page dwell time, `1.5`-second image visibility wait, `50%` image visible ratio, `300`-pixel minimum natural and rendered image dimensions, and `32` maximum images per route

#### Scenario: Valid custom thresholds are accepted and persisted
- **WHEN** the owner saves thresholds of `25` seconds page dwell, `2.5` seconds image visibility wait, `75%` visible ratio, `400` pixels minimum image size, and `10` maximum images per route
- **THEN** the background persists the new thresholds and returns them in extension status

#### Scenario: Out-of-range or invalid-granularity thresholds are rejected
- **WHEN** an update submits a page dwell time of `0` seconds or `10.5` seconds, an image visibility wait of `0.2` seconds or `1.25` seconds, a visible ratio of `5%` or `105%`, a minimum image size of `49` pixels, or a maximum image count of `0` or `201`
- **THEN** the background rejects the update with a validation error and leaves previously saved thresholds unchanged

### Requirement: Upgrade-safe and fail-closed persistence of passive capture thresholds
The browser extension SHALL persist passive capture thresholds in background-owned local storage. Stored settings predating configurable thresholds (omitting thresholds) SHALL load with default thresholds without pausing capture. Stored settings with malformed or out-of-range threshold data SHALL fail closed by pausing capture, replacing invalid threshold fields with defaults, and retaining valid fields and valid domain rules.

#### Scenario: Upgrading from settings without thresholds preserves active capture
- **WHEN** stored passive capture settings contain `{ paused: false, rules: [...] }` with no thresholds field
- **THEN** the extension keeps passive capture unpaused, preserves all valid domain rules, and uses the default values for all five thresholds

#### Scenario: Malformed stored thresholds fail closed
- **WHEN** stored passive capture settings contain a non-object thresholds value or a threshold field that is out of bounds or not a valid number
- **THEN** the extension treats passive capture as paused until the owner resumes it, replaces invalid threshold fields with their defaults, and keeps valid fields and valid domain rules

### Requirement: Route-boundary application of passive capture thresholds
The browser extension SHALL deliver the configured thresholds from the background to active-tab observers when a session starts and when a route is checked, without content scripts reading extension storage directly. Newly saved thresholds SHALL take effect on the next page load or single-page-application route transition; routes already being observed SHALL finish using the thresholds they started with, while pause and domain-rule changes continue to take effect immediately.

#### Scenario: Custom thresholds govern newly loaded pages and viewport images
- **WHEN** the owner saves a `4`-second page dwell time, `0.6`-second image visibility wait, `80%` visible ratio, `200`-pixel minimum image size, and `2` maximum images per route, and then opens a qualifying webpage
- **THEN** the page is passively captured after `4` seconds of active viewing, only images at least `200x200` pixels (natural and rendered) that remain at least `80%` in view for `0.6` seconds are captured, and at most `2` images are captured on that route

#### Scenario: Open tab keeps its active route thresholds until navigation or SPA route change
- **WHEN** a qualifying webpage is already being observed under a `10`-second page dwell time and `50%` image visible ratio, and the owner changes thresholds to `3` seconds and `80%` in Settings without pausing capture
- **THEN** returning to the same route continues using the `10`-second dwell time and `50%` ratio for that route, and navigating to a new SPA route or loading a new page applies the `3`-second dwell time and `80%` ratio

#### Scenario: Pausing or blocking still stops an active route immediately
- **WHEN** a qualifying webpage is being observed and the owner pauses passive capture or adds a `Block Domain` rule for that site
- **THEN** observation on that active route stops immediately without waiting for navigation

### Requirement: Extension Settings UI for passive capture thresholds
The extension Settings page SHALL display a Capture thresholds form under Passive capture showing the five configurable thresholds in human-friendly units (seconds, percentage, pixels, and count), inline field validation errors, a Save action, and a Reset to defaults action. The Passive capture section description SHALL reflect the currently saved page dwell time, and background status polling SHALL NOT overwrite unsaved edits while the owner is typing.

#### Scenario: Owner updates thresholds from Settings with validation feedback
- **WHEN** the owner enters an invalid value in the Capture thresholds form and submits
- **THEN** Settings displays an inline error for the invalid field, focuses the first invalid field, and does not send an invalid update; once corrected and saved, Settings persists the values, announces confirmation, and updates the Passive capture description to show the new dwell time

#### Scenario: Owner resets custom thresholds back to defaults
- **WHEN** custom thresholds are active and the owner activates Reset to defaults in Settings
- **THEN** Settings saves the default thresholds (`10` s, `1.5` s, `50%`, `300` px, `32` images), updates the form fields to match, and announces confirmation

#### Scenario: Periodic status refresh preserves unsaved form edits
- **WHEN** the owner edits a threshold field in Settings without saving yet and the periodic status refresh runs
- **THEN** the typed value remains intact in the input field until the owner saves or resets
