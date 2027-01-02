# telegram-bot-management Specification

## Purpose

Allows the instance owner to configure, pair, monitor, and manage the single-owner Telegram bot from the website Settings page while preserving deployment-managed configurations and providing in-bot and web usage guidance.

## Requirements

### Requirement: Deployment and owner management modes
The system SHALL operate Telegram bot configuration in `Deployment` mode when deployment bot credentials are set, `Owner` mode when those credentials are unset, and `Unavailable` mode when both deployment credentials and the owner key directory are configured simultaneously.

#### Scenario: Deployment credentials lock Settings to read-only mode
- **WHEN** `TelegramBot:Token` or `TelegramBot:OwnerUserId` is configured via deployment environment variables and `TelegramBot:OwnerSettings:KeyDirectory` is unset
- **THEN** the settings endpoint reports `Deployment` management mode and rejects website mutations to bot token or pairing state

#### Scenario: Conflicting deployment and owner configuration blocks management
- **WHEN** `TelegramBot:Token` or `TelegramBot:OwnerUserId` is configured alongside `TelegramBot:OwnerSettings:KeyDirectory`
- **THEN** the settings endpoint reports `Unavailable` management mode with `Blocked` status and refuses to start Telegram polling

#### Scenario: Owner mode without key directory disables token storage
- **WHEN** deployment bot credentials are unset and `TelegramBot:OwnerSettings:KeyDirectory` is not configured or unavailable
- **THEN** the settings endpoint reports `Owner` management mode with token storage unavailable and rejects attempts to save a bot token

### Requirement: Encrypted bot token storage and validation
In `Owner` mode, the system SHALL validate a submitted Telegram bot token against Telegram's `getMe` and `getWebhookInfo` APIs before encrypting it with the operator-configured Data Protection key ring and persisting it in PostgreSQL without ever returning the raw token in API responses or logs.

#### Scenario: Valid token is saved and bot identity is recorded
- **WHEN** the authenticated owner submits a valid Telegram bot token whose bot has no active webhook
- **THEN** the system verifies the token via `getMe`, confirms no webhook is set via `getWebhookInfo`, encrypts and stores the token along with the bot's ID and `@username`, and returns settings showing a token is configured without echoing the token value

#### Scenario: Bot with an active webhook is rejected
- **WHEN** the authenticated owner submits a bot token that currently has a non-empty webhook URL configured in Telegram
- **THEN** the system rejects the save with an error explaining that the bot has an active webhook and does not delete or modify that webhook

#### Scenario: Invalid or rejected token is not persisted
- **WHEN** the authenticated owner submits a malformed token or a token rejected by Telegram with 401/404
- **THEN** the system rejects the save without repeating the submitted token in the error response and leaves stored settings unchanged

### Requirement: Token rotation and bot removal
In `Owner` mode, rotating the token for the same Telegram bot ID SHALL preserve the paired owner account, switching to a different bot ID SHALL clear any existing owner pairing and pending pairing challenge, and removing the bot SHALL clear the token, bot identity, pairing, and pending challenge.

#### Scenario: Rotating token for the same bot preserves pairing
- **WHEN** the owner saves a new valid token whose Telegram bot ID matches the currently stored bot ID while an owner account is paired
- **THEN** the system replaces the encrypted token, keeps the paired owner user ID, and reloads polling with the new token

#### Scenario: Switching to a different bot clears existing pairing
- **WHEN** the owner saves a valid token whose Telegram bot ID differs from the currently stored bot ID
- **THEN** the system replaces the stored bot identity and encrypted token, clears the paired owner account and any active pairing challenge, and transitions status to `Awaiting pairing`

#### Scenario: Removing the bot stops polling and clears state
- **WHEN** the owner removes the configured bot in `Owner` mode
- **THEN** the system clears the stored token, bot identity, paired account, and pending pairing challenge, stops Telegram polling, and reports `Off` status

### Requirement: One-time deep-link owner pairing
In `Owner` mode with a saved bot token, the system SHALL allow the owner to start a 5-minute single-use cryptographic pairing challenge and bind their Telegram account only when the bot receives `/start <code>` matching the active challenge from a private non-bot chat.

#### Scenario: Starting pairing returns a deep link and fallback command
- **WHEN** the authenticated owner starts pairing while a bot token is saved
- **THEN** the system generates a fresh high-entropy base64url code, stores only its cryptographic hash and 5-minute expiration in PostgreSQL (replacing any previous challenge), and returns the code, expiration timestamp, and `https://t.me/<bot_username>?start=<code>` deep link

#### Scenario: Owner completes pairing via private chat `/start <code>`
- **WHEN** the bot receives `/start <code>` in a private chat from a non-bot Telegram user while a matching unexpired pairing challenge is active
- **THEN** the system verifies the code in constant time, saves the sender's numeric Telegram user ID and display label, consumes the challenge, replies in Telegram confirming pairing with a brief usage summary, and activates normal owner allowlist dispatch

#### Scenario: Unpaired bot ignores non-matching or non-private messages
- **WHEN** the bot has no paired owner and receives a message that is not a private-chat `/start <code>` matching an active unexpired challenge (including group messages, bots, expired codes, or wrong codes)
- **THEN** the system silently ignores the message without replying and does not bind an owner

#### Scenario: Cancelling pairing or unpairing revokes access
- **WHEN** the authenticated owner cancels an active pairing challenge or unpairs a connected Telegram account
- **THEN** the system clears the active challenge or paired owner user ID so subsequent Telegram messages are ignored until a new pairing succeeds

### Requirement: Dynamic polling worker lifecycle and status reporting
The Telegram polling worker SHALL react dynamically to configuration and pairing changes without requiring a process restart and SHALL expose live runtime status (`Off`, `Awaiting pairing`, `Running`, `Auth error`, or `Blocked`) to the Settings API.

#### Scenario: Saving a token hot-starts polling without container restart
- **WHEN** the owner saves a valid bot token in `Owner` mode while polling was idle
- **THEN** the polling worker loads the new configuration, begins polling Telegram updates to listen for pairing, and reports `Awaiting pairing` status

#### Scenario: Revoked bot credentials surface Auth error status
- **WHEN** Telegram rejects polling requests with HTTP 401 or 404
- **THEN** the worker pauses polling for that token revision and reports `Auth error` status in Settings until the owner replaces the token

#### Scenario: Custom Bot API base URL remains deployment-only
- **WHEN** `TelegramBot:ApiBaseUrl` is configured by the operator
- **THEN** both token validation and long-polling use that configured origin, and no website API accepts or overrides the Bot API base URL

### Requirement: Website Settings UI and usage instructions
The website `/settings` page SHALL include a Telegram bot section displaying live status, setup and pairing controls in `Owner` mode, read-only status in `Deployment` mode, and a usage guide covering capture, search, and inline actions.

#### Scenario: Owner completes setup and pairing from Settings
- **WHEN** the owner opens `/settings` in `Owner` mode with key storage available
- **THEN** the page displays BotFather setup steps, a token entry form, and after saving a token provides a pairing action that displays the clickable `t.me` deep link, copyable `/start <code>` fallback, countdown timer, and automatically updates to `Running` once pairing completes

#### Scenario: Settings displays usage instructions and signed-link hint
- **WHEN** the owner views the Telegram bot section in either `Deployment` or `Owner` mode
- **THEN** the page displays concise instructions for Vault capture (URLs, photos, uncompressed image files, forwards), search commands (`/search`, `/similar`), and inline result buttons, and notes when `SignedLinks:SigningKey` is not configured for snapshot and image links

### Requirement: In-bot help and command menu registration
When paired, the Telegram bot SHALL reply to `/help` and `/start` from the owner's private chat with a concise plain-text usage guide, and SHALL perform best-effort registration of `/search`, `/similar`, and `/help` via `setMyCommands` when polling starts.

#### Scenario: Paired owner sends `/help` or `/start`
- **WHEN** the paired owner sends `/help` or `/start` in their private chat with the bot
- **THEN** the bot replies with a plain-text guide listing supported capture inputs and the `/search`, `/similar`, and `/help` commands

#### Scenario: Polling startup registers bot command menu
- **WHEN** the polling worker starts polling with a valid bot token
- **THEN** it issues a best-effort `setMyCommands` request registering `/search`, `/similar`, and `/help`, and continues polling normally even if `setMyCommands` fails
