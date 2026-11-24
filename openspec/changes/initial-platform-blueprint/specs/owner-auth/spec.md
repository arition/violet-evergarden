# Spec Delta

## Purpose

Defines single-owner authentication, device pairing, signed media access, and identity verification across the web workspace, browser extensions, and Telegram bot.

## ADDED Requirements

### Requirement: Single-owner bootstrap initialization
The system SHALL initialize exactly one owner account via environment configuration or an interactive first-run setup flow, and MUST permanently disable unauthenticated registration once the owner account exists.

#### Scenario: First-run owner setup succeeds
- **WHEN** no owner account exists and a user submits a valid initial password during first-run setup
- **THEN** the system creates the single owner account, establishes an authenticated session, and disables the first-run setup endpoint

#### Scenario: Repeated setup attempt is rejected
- **WHEN** an owner account already exists and a client requests the first-run setup endpoint
- **THEN** the system rejects the request with a forbidden status and leaves existing credentials unchanged

### Requirement: Password, Passkey, and optional TOTP web login
The system SHALL authenticate the owner in the web workspace using password credentials (with TOTP verification when enabled) or registered WebAuthn Passkeys, and MUST enforce rate limiting against repeated failed login attempts.

#### Scenario: Passkey login succeeds
- **WHEN** the owner completes a valid WebAuthn assertion ceremony from a registered Passkey
- **THEN** the system authenticates the owner without requiring a password or TOTP code

#### Scenario: Password login with TOTP enabled
- **WHEN** TOTP is enabled on the owner account and the owner submits a valid password
- **THEN** the system prompts for a valid TOTP code before establishing an authenticated web session

#### Scenario: Brute-force login attempts are throttled
- **WHEN** a client exceeds the configured failed authentication threshold from an IP address
- **THEN** the system rejects subsequent login attempts temporarily with a rate-limit error

### Requirement: HttpOnly session cookies for web requests
The system SHALL issue `HttpOnly`, `SameSite=Lax` (and `Secure` over HTTPS) session cookies for authenticated web workspace sessions so API requests and same-origin image tags authenticate without exposing credentials to page scripts.

#### Scenario: Authenticated session cookie authorizes API and image requests
- **WHEN** an authenticated browser sends a valid session cookie on an API call or same-origin thumbnail image request
- **THEN** the system authorizes the request and returns the requested resource

#### Scenario: Expired or revoked session is rejected
- **WHEN** a client presents an expired or explicitly logged-out session cookie
- **THEN** the system returns an unauthorized status and clears the session cookie

### Requirement: Browser extension device pairing and revocable tokens
The system SHALL issue named, scoped, long-lived Device Tokens (`Bearer`) to browser extension instances via an owner-approved browser pairing ceremony or manual token generation, and MUST allow revoking individual Device Tokens without invalidating other devices or web sessions.

#### Scenario: Interactive extension pairing approval
- **WHEN** an unauthenticated browser extension initiates a pairing request and the logged-in owner approves the device in the web workspace
- **THEN** the extension receives a unique scoped Device Token and appears in the owner's paired devices list

#### Scenario: Revoked device token is denied immediately
- **WHEN** the owner revokes a specific Device Token and the corresponding browser extension attempts an API request
- **THEN** the system rejects the request with an unauthorized status while other paired devices remain active

### Requirement: Short-lived HMAC-signed resource URLs
The system SHALL generate short-lived, resource-scoped HMAC-signed URLs for sandboxed HTML snapshots and external Telegram links so opaque-origin `<iframe>` frames and temporary browser links can read authorized assets without cookies or bearer headers.

#### Scenario: Sandboxed HTML snapshot loads via valid signed URL
- **WHEN** a sandboxed iframe without `allow-same-origin` requests a snapshot raw endpoint with an unexpired, valid HMAC signature matching that snapshot ID
- **THEN** the system serves the archived HTML content with restrictive content security headers

#### Scenario: Expired or tampered signed URL is rejected
- **WHEN** a client requests a signed snapshot or blob URL after its expiration timestamp or with a modified resource ID
- **THEN** the system rejects the request with an unauthorized or forbidden status

### Requirement: Telegram UserId allowlist enforcement
The system SHALL verify the numeric Telegram `UserId` on every incoming Telegram bot message, command, and callback query against the configured owner `UserId`, ignoring or rejecting all unapproved senders.

#### Scenario: Authorized owner interacts with Telegram bot
- **WHEN** an incoming Telegram update originates from the configured owner `UserId`
- **THEN** the system processes the capture or search command normally

#### Scenario: Unauthorized Telegram user messages the bot
- **WHEN** an incoming Telegram update originates from a `UserId` not matching the configured owner `UserId`
- **THEN** the system refuses to execute any ingestion or search operation and reveals no stored vault data
