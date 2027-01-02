import { formatComparableHost, isHostWithin, isIpLiteral } from './hostAddress'
import { findSensitiveCategory } from './sensitiveSites'
import type { SensitiveSiteCategory } from './sensitiveSites'

/**
 * Mode 1 passive capture policy: decides whether a tab may be observed for `Stream` captures.
 * It applies to passive capture only. Explicit `Vault` saves follow their own rules.
 *
 * Everything here is a pure function of the tab, the pairing and the owner's settings. It does
 * no network lookups and keeps no record of the pages it was asked about.
 */

/**
 * Modes the owner can choose for a domain and its subdomains:
 * - `always-stream` (Always Stream): pages and viewport images.
 * - `pages-only` (Pages Only): readable pages, no viewport images.
 * - `block` (Block Domain): nothing.
 */
export const domainRuleModes = ['always-stream', 'pages-only', 'block'] as const

/** One of the owner's passive capture modes for a domain. */
export type DomainRuleMode = (typeof domainRuleModes)[number]

/** An owner rule for one canonical domain, as `parseRuleDomain` returns it. */
export interface DomainRule {
  domain: string
  mode: DomainRuleMode
}

/**
 * Global limits for passive page and image observation. Every field is stored as an integer so
 * storage and form round trips avoid floating-point rounding.
 */
export interface PassiveCaptureThresholds {
  /** Active time on one route before its readable content is captured (1,000 to 300,000 ms, step 1,000). */
  pageDwellMs: number
  /** Time an image must stay in view without a break before it is captured (500 to 30,000 ms, step 100). */
  imageVisibleMs: number
  /** Share of an image's area that must be inside the viewport (10 to 100 percent, step 1). */
  imageVisiblePercent: number
  /** Smallest natural and rendered width and height of a captured image (50 to 4,096 px, step 1). */
  minImageSidePx: number
  /** Maximum viewport images captured on one route (1 to 200, step 1). */
  maxImagesPerRoute: number
}

/** One field of `PassiveCaptureThresholds`. */
export type PassiveCaptureThresholdField = keyof PassiveCaptureThresholds

/** Inclusive range and step for one threshold field, in the field's stored unit. */
export interface PassiveCaptureThresholdBounds {
  min: number
  max: number
  /** Every valid value is a whole multiple of this. */
  step: number
}

/** Accepted range and step for each threshold field, ordered as shown in Settings. */
export const passiveCaptureThresholdBounds = {
  pageDwellMs: { min: 1_000, max: 300_000, step: 1_000 },
  imageVisibleMs: { min: 500, max: 30_000, step: 100 },
  imageVisiblePercent: { min: 10, max: 100, step: 1 },
  minImageSidePx: { min: 50, max: 4_096, step: 1 },
  maxImagesPerRoute: { min: 1, max: 200, step: 1 },
} as const satisfies Record<PassiveCaptureThresholdField, PassiveCaptureThresholdBounds>

/** Threshold fields in the order the Settings form displays them. */
export const passiveCaptureThresholdFields = Object.keys(
  passiveCaptureThresholdBounds,
) as readonly PassiveCaptureThresholdField[]

/** Thresholds for a fresh install: 10 s dwell, 1.5 s image wait, 50% in view, 300 px, 32 images. */
export const defaultPassiveCaptureThresholds = {
  pageDwellMs: 10_000,
  imageVisibleMs: 1_500,
  imageVisiblePercent: 50,
  minImageSidePx: 300,
  maxImagesPerRoute: 32,
} as const satisfies PassiveCaptureThresholds

/** Checks one threshold value: a safe integer inside the field's range and on its step. */
export function isValidPassiveCaptureThreshold(
  field: PassiveCaptureThresholdField,
  value: unknown,
): value is number {
  const { min, max, step } = passiveCaptureThresholdBounds[field]
  return (
    typeof value === 'number' &&
    Number.isSafeInteger(value) &&
    value >= min &&
    value <= max &&
    value % step === 0
  )
}

/**
 * Checks a whole thresholds object, such as one sent in a runtime message. Every field must be
 * present and valid; extra keys are ignored.
 */
export function isValidPassiveCaptureThresholds(value: unknown): value is PassiveCaptureThresholds {
  return (
    isPlainObject(value) &&
    passiveCaptureThresholdFields.every((field) =>
      isValidPassiveCaptureThreshold(field, value[field]),
    )
  )
}

/** The owner's passive capture settings, stored by the background. */
export interface PassiveCaptureSettings {
  /** Global pause. While true, nothing is passively captured anywhere. */
  paused: boolean
  /** At most one rule per domain, sorted by domain. */
  rules: DomainRule[]
  /** Global observation limits shared across every domain. */
  thresholds: PassiveCaptureThresholds
}

/** Settings for a fresh install: passive capture on, no domain rules, default thresholds. */
export const defaultPassiveCaptureSettings: PassiveCaptureSettings = {
  paused: false,
  rules: [],
  thresholds: { ...defaultPassiveCaptureThresholds },
}

/** The most domain rules the owner can keep. */
export const maxDomainRules = 500

/**
 * What the policy knows about a tab. Build it from the browser's own `tabs.Tab` record, never
 * from anything a page sends, so a page cannot claim to be in a normal window.
 */
export interface PassiveTabContext {
  url: string | undefined
  /** True when the tab is in a private or incognito window. Anything other than `false` counts as private. */
  isIncognito: boolean
}

/** The pairing and settings the policy is evaluated against. */
export interface PassiveCaptureState {
  /** Origin of the paired Violet server, or null when this browser is not paired. */
  pairedServerOrigin: string | null
  settings: PassiveCaptureSettings
}

/**
 * Why passive capture is off for a tab:
 * - `not-paired`: the browser has no Device Token, so passive capture has not started.
 * - `private-tab`: the tab is in a private or incognito window.
 * - `unsupported-url`: the tab has no URL, or one that is not plain `http:` or `https:`.
 * - `paused`: the owner paused passive capture.
 * - a `SensitiveSiteCategory`: a built-in exclusion matched.
 * - `blocked-domain`: an owner `Block Domain` rule matched.
 * - `settings-unavailable`: the settings could not be read, so the background stays off.
 */
export type PassiveCaptureOffReason =
  | 'not-paired'
  | 'private-tab'
  | 'unsupported-url'
  | 'paused'
  | SensitiveSiteCategory
  | 'blocked-domain'
  | 'settings-unavailable'

/**
 * The policy's answer. `pages` allows readable page capture only; `pages-and-images` also
 * allows viewport image capture. `rule` is the owner rule that decided it, if any.
 */
export type PassiveCaptureDecision =
  | { capture: 'none'; reason: PassiveCaptureOffReason }
  | { capture: 'pages' | 'pages-and-images'; rule: DomainRule | null }

/**
 * Decides what passive capture may do in a tab. The checks run in this order and the first
 * one that applies wins: pairing, private window, URL scheme, global pause, built-in sensitive
 * sites, `Block Domain` rules at any level, then the most specific remaining owner rule.
 * Hard exclusions therefore always beat `Always Stream` and `Pages Only`.
 */
export function evaluatePassiveCapture(
  tab: PassiveTabContext,
  state: PassiveCaptureState,
): PassiveCaptureDecision {
  const serverHost = parseOriginHost(state.pairedServerOrigin)
  if (serverHost === null) {
    return { capture: 'none', reason: 'not-paired' }
  }
  if (tab.isIncognito !== false) {
    return { capture: 'none', reason: 'private-tab' }
  }
  const url = parsePageUrl(tab.url)
  if (url === null) {
    return { capture: 'none', reason: 'unsupported-url' }
  }
  if (state.settings.paused) {
    return { capture: 'none', reason: 'paused' }
  }
  const category = findSensitiveCategory(url, serverHost)
  if (category !== null) {
    return { capture: 'none', reason: category }
  }
  const rule = findEffectiveRule(formatComparableHost(url), state.settings.rules)
  if (rule?.mode === 'block') {
    return { capture: 'none', reason: 'blocked-domain' }
  }
  if (rule?.mode === 'pages-only') {
    return { capture: 'pages', rule }
  }
  return { capture: 'pages-and-images', rule }
}

/** The owner rules that apply to a tab's host, for showing and changing them in the popup. */
export interface TabDomainRules {
  /** Canonical host of the page, or null when the URL is missing, invalid or not `http(s)`. */
  host: string | null
  /**
   * The rule `evaluatePassiveCapture` applies to the host, possibly set on a parent domain.
   * Global pause and built-in exclusions are checked separately and can still skip the page.
   */
  effectiveRule: DomainRule | null
  /** The rule set on exactly this host, if there is one. */
  exactHostRule: DomainRule | null
}

/**
 * Finds the canonical host of a tab URL and the owner rules that match it. The effective rule
 * follows the same precedence as `evaluatePassiveCapture`, so a parent `Block Domain` rule
 * wins even when the host has its own `Always Stream` rule.
 */
export function inspectTabDomainRules(
  url: string | undefined,
  settings: { readonly rules: readonly DomainRule[]; readonly paused?: boolean },
): TabDomainRules {
  const pageUrl = parsePageUrl(url)
  if (pageUrl === null) {
    return { host: null, effectiveRule: null, exactHostRule: null }
  }
  const host = formatComparableHost(pageUrl)
  return {
    host,
    effectiveRule: findEffectiveRule(host, settings.rules),
    exactHostRule: settings.rules.find((rule) => rule.domain === host) ?? null,
  }
}

/**
 * Picks the owner rule that decides a host. A `Block Domain` rule at any level wins, so a
 * blocked parent domain cannot be reopened by a subdomain rule. Otherwise the most specific
 * matching rule applies.
 */
function findEffectiveRule(host: string, rules: readonly DomainRule[]): DomainRule | null {
  const matchingRules = rules.filter((rule) => isHostWithin(host, rule.domain))
  const blockRules = matchingRules.filter((rule) => rule.mode === 'block')
  return pickMostSpecificRule(blockRules.length > 0 ? blockRules : matchingRules)
}

/**
 * Reads a domain the owner typed for a rule into its canonical form, or null when it is not a
 * usable domain. Accepts a bare host or a whole URL; drops a leading `*.`, the port, path and
 * trailing dots; lowercases and converts international names to punycode. `www.` is kept as
 * typed. Names with a single label, such as `com`, are refused; IP addresses are accepted and
 * match only themselves.
 */
export function parseRuleDomain(input: string): string | null {
  const trimmed = input.trim().replace(/^\*\./, '')
  if (trimmed === '' || /\s/.test(trimmed)) {
    return null
  }
  const hasScheme = /^[a-z][a-z0-9+.-]*:/i.test(trimmed) && trimmed.includes('//')
  let url: URL
  try {
    url = new URL(hasScheme ? trimmed : `http://${trimmed}`)
  } catch {
    return null
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    return null
  }
  const domain = formatComparableHost(url)
  if (domain === '' || domain.length > 253) {
    return null
  }
  if (
    !isIpLiteral(domain) &&
    (!domain.includes('.') || domain.startsWith('.') || domain.includes('..'))
  ) {
    return null
  }
  return domain
}

/**
 * Reads stored settings. Nothing stored means a fresh install. Anything malformed fails
 * closed: passive capture is paused, valid rules and threshold fields are kept, and invalid
 * threshold fields fall back to defaults so the owner sees the pause and decides whether to
 * resume. Records saved before thresholds existed omit `thresholds`, so they get the defaults
 * and keep their pause state.
 */
export function readPassiveCaptureSettings(stored: unknown): PassiveCaptureSettings {
  if (stored === undefined) {
    return defaultPassiveCaptureSettings
  }
  if (!isPlainObject(stored)) {
    return { paused: true, rules: [], thresholds: { ...defaultPassiveCaptureThresholds } }
  }
  const { rules, isWellFormed: areRulesWellFormed } = readStoredRules(stored.rules)
  const { thresholds, isWellFormed: areThresholdsWellFormed } = readStoredThresholds(
    stored.thresholds,
  )
  return {
    paused:
      typeof stored.paused === 'boolean' && areRulesWellFormed && areThresholdsWellFormed
        ? stored.paused
        : true,
    rules,
    thresholds,
  }
}

/**
 * Reads the `rules` list from a stored settings record. Invalid entries are dropped, duplicate
 * domains keep the more restrictive mode, and `isWellFormed` is false when `storedRules` is
 * not an array or any entry was dropped or merged.
 */
function readStoredRules(storedRules: unknown): {
  rules: DomainRule[]
  isWellFormed: boolean
} {
  if (!Array.isArray(storedRules)) {
    return { rules: [], isWellFormed: false }
  }
  const rulesByDomain = new Map<string, DomainRule>()
  for (const rule of storedRules) {
    if (!isDomainRule(rule)) {
      continue
    }
    const existing = rulesByDomain.get(rule.domain)
    if (existing === undefined || restrictiveness[rule.mode] > restrictiveness[existing.mode]) {
      rulesByDomain.set(rule.domain, { domain: rule.domain, mode: rule.mode })
    }
  }
  return {
    rules: sortRules([...rulesByDomain.values()]),
    isWellFormed: rulesByDomain.size === storedRules.length,
  }
}

/**
 * Reads the `thresholds` object from a stored settings record. Valid fields are kept, missing
 * or invalid fields fall back to defaults, and `isWellFormed` is false whenever a fallback was
 * needed. An omitted `thresholds` value (`undefined`) counts as well formed for older records.
 */
function readStoredThresholds(storedThresholds: unknown): {
  thresholds: PassiveCaptureThresholds
  isWellFormed: boolean
} {
  if (storedThresholds === undefined) {
    return { thresholds: { ...defaultPassiveCaptureThresholds }, isWellFormed: true }
  }
  if (!isPlainObject(storedThresholds)) {
    return { thresholds: { ...defaultPassiveCaptureThresholds }, isWellFormed: false }
  }
  const thresholds: PassiveCaptureThresholds = { ...defaultPassiveCaptureThresholds }
  let isWellFormed = true
  for (const field of passiveCaptureThresholdFields) {
    const value = storedThresholds[field]
    if (isValidPassiveCaptureThreshold(field, value)) {
      thresholds[field] = value
    } else {
      isWellFormed = false
    }
  }
  return { thresholds, isWellFormed }
}

/** How much each mode holds back, for resolving duplicates in stored settings. */
const restrictiveness: Record<DomainRuleMode, number> = {
  'always-stream': 0,
  'pages-only': 1,
  block: 2,
}

/** Adds a rule, or changes the mode of the existing rule for the same domain. */
export function withDomainRule(
  settings: PassiveCaptureSettings,
  rule: DomainRule,
): PassiveCaptureSettings {
  const others = settings.rules.filter((existing) => existing.domain !== rule.domain)
  return { ...settings, rules: sortRules([...others, rule]) }
}

/** Removes the rule for a domain, if there is one. */
export function withoutDomainRule(
  settings: PassiveCaptureSettings,
  domain: string,
): PassiveCaptureSettings {
  return { ...settings, rules: settings.rules.filter((rule) => rule.domain !== domain) }
}

/**
 * Picks the rule for the longest matching domain. Stored settings hold one rule per domain,
 * but if two ever tie, `Pages Only` wins over `Always Stream` as the more cautious choice.
 */
function pickMostSpecificRule(rules: readonly DomainRule[]): DomainRule | null {
  let best: DomainRule | null = null
  for (const rule of rules) {
    if (
      best === null ||
      rule.domain.length > best.domain.length ||
      (rule.domain.length === best.domain.length &&
        restrictiveness[rule.mode] > restrictiveness[best.mode])
    ) {
      best = rule
    }
  }
  return best
}

/** Parses a tab URL, keeping only `http:` and `https:` pages. */
function parsePageUrl(value: string | undefined): URL | null {
  if (typeof value !== 'string') {
    return null
  }
  try {
    const url = new URL(value)
    return url.protocol === 'http:' || url.protocol === 'https:' ? url : null
  } catch {
    return null
  }
}

/** Parses the host name of the paired server's origin, or null when there is no usable pairing. */
function parseOriginHost(origin: string | null): string | null {
  if (origin === null) {
    return null
  }
  try {
    return formatComparableHost(new URL(origin))
  } catch {
    return null
  }
}

/** True for a non-null, non-array object whose properties can be inspected by key. */
function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

/** Checks one stored rule, including that its domain is already in canonical form. */
function isDomainRule(value: unknown): value is DomainRule {
  return (
    isPlainObject(value) &&
    typeof value.domain === 'string' &&
    parseRuleDomain(value.domain) === value.domain &&
    domainRuleModes.includes(value.mode as DomainRuleMode)
  )
}

/** Sorts rules by domain so settings list them in a stable order. */
function sortRules(rules: DomainRule[]): DomainRule[] {
  return rules.toSorted((a, b) => (a.domain < b.domain ? -1 : a.domain > b.domain ? 1 : 0))
}
