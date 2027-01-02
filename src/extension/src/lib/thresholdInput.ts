import {
  isValidPassiveCaptureThreshold,
  passiveCaptureThresholdBounds,
  passiveCaptureThresholdFields,
} from './passiveCapturePolicy'
import type { PassiveCaptureThresholdField, PassiveCaptureThresholds } from './passiveCapturePolicy'

/**
 * Parsing, formatting and copy for the Capture thresholds form in Settings. The form shows each
 * threshold in the unit the owner thinks in (seconds, percent, pixels or a count) while storage
 * keeps the integers from `PassiveCaptureThresholds`.
 */

/** Metadata and bounds for rendering and validating one threshold input in Settings. */
export interface ThresholdInputSpec {
  field: PassiveCaptureThresholdField
  /** Element `id` and `name` of the input. */
  id: string
  /** Visible label, including the unit. */
  label: string
  /** Persistent help text under the label, with the accepted range. */
  hint: string
  /** Validation message shown when the typed value cannot be used. */
  error: string
  /** `decimal` for fields that accept tenths, otherwise `numeric`. */
  inputMode: 'numeric' | 'decimal'
  /** Display-unit `min`, `max` and `step` attributes for the `<input>`. */
  min: number
  max: number
  step: number
}

/** Display scaling, decimal precision and copy builders for one threshold field. */
interface ThresholdFieldDefinition {
  id: string
  label: string
  /** Stored units per display unit: 1,000 for seconds stored as milliseconds, 1 otherwise. */
  scale: number
  /** Maximum decimal places accepted in the input. */
  decimals: 0 | 1
  /** Builds the hint from the formatted range, such as `1 to 300`. */
  hint: (range: string) => string
  /** Builds the error message from the formatted range. */
  error: (range: string) => string
}

/** Formats English numbers in Settings copy with up to one decimal place. */
const numberFormat = new Intl.NumberFormat('en-US', { maximumFractionDigits: 1 })

const thresholdFieldDefinitions: Record<PassiveCaptureThresholdField, ThresholdFieldDefinition> = {
  pageDwellMs: {
    id: 'threshold-page-dwell',
    label: 'Page dwell time (seconds)',
    scale: 1_000,
    decimals: 0,
    hint: (range) => `How long you actively read a page before Violet saves it. ${range} seconds.`,
    error: (range) => `Enter a whole number of seconds from ${range}.`,
  },
  imageVisibleMs: {
    id: 'threshold-image-wait',
    label: 'Image visibility wait (seconds)',
    scale: 1_000,
    decimals: 1,
    hint: (range) =>
      `How long an image has to stay in view without a break. ${range} seconds, in steps of 0.1.`,
    error: (range) => `Enter a number of seconds from ${range}, with at most one decimal place.`,
  },
  imageVisiblePercent: {
    id: 'threshold-image-area',
    label: 'Image visible area (%)',
    scale: 1,
    decimals: 0,
    hint: (range) =>
      `How much of an image has to be on screen. ${range} percent. At 100%, images taller than the window may never be saved.`,
    error: (range) => `Enter a whole percentage from ${range}.`,
  },
  minImageSidePx: {
    id: 'threshold-image-size',
    label: 'Minimum image size (pixels)',
    scale: 1,
    decimals: 0,
    hint: (range) =>
      `Images with a width or height below this, in the file or on the page, are skipped. ${range} pixels.`,
    error: (range) => `Enter a whole number of pixels from ${range}.`,
  },
  maxImagesPerRoute: {
    id: 'threshold-max-images',
    label: 'Maximum images per route',
    scale: 1,
    decimals: 0,
    hint: (range) =>
      `The most images saved from one page address. Moving to a new address in the same tab starts a new count. ${range}.`,
    error: (range) => `Enter a whole number from ${range}.`,
  },
}

/** Builds the form field spec for one threshold from its stored bounds and display definition. */
function buildThresholdInputSpec(field: PassiveCaptureThresholdField): ThresholdInputSpec {
  const definition = thresholdFieldDefinitions[field]
  const { min, max, step } = passiveCaptureThresholdBounds[field]
  const displayMin = min / definition.scale
  const displayMax = max / definition.scale
  const range = `${numberFormat.format(displayMin)} to ${numberFormat.format(displayMax)}`
  return {
    field,
    id: definition.id,
    label: definition.label,
    hint: definition.hint(range),
    error: definition.error(range),
    inputMode: definition.decimals === 0 ? 'numeric' : 'decimal',
    min: displayMin,
    max: displayMax,
    step: step / definition.scale,
  }
}

/** Threshold field specs in the order the Settings form displays them. */
export const thresholdInputSpecs: readonly ThresholdInputSpec[] =
  passiveCaptureThresholdFields.map(buildThresholdInputSpec)

/** Current input text for each threshold field. */
export type ThresholdDrafts = Record<PassiveCaptureThresholdField, string>

/** Validation messages keyed by invalid threshold field. */
export type ThresholdFieldErrors = Partial<Record<PassiveCaptureThresholdField, string>>

/** Formats every stored threshold in its display unit for the form inputs. */
export function formatThresholdDrafts(
  thresholds: Readonly<PassiveCaptureThresholds>,
): ThresholdDrafts {
  return Object.fromEntries(
    passiveCaptureThresholdFields.map((field) => [
      field,
      String(thresholds[field] / thresholdFieldDefinitions[field].scale),
    ]),
  ) as ThresholdDrafts
}

/**
 * Parses the text typed into a threshold field and returns the stored integer, or `null` when
 * the text is empty, includes a sign or exponent, uses more decimal places than allowed, or
 * falls outside the field's bounds. Surrounding whitespace is ignored.
 */
export function parseThresholdInput(
  field: PassiveCaptureThresholdField,
  input: string,
): number | null {
  const { scale, decimals } = thresholdFieldDefinitions[field]
  const trimmed = input.trim()
  // Plain digits only: `Number()` also accepts `1e2`, `0x10` and `+5`.
  const pattern = decimals === 0 ? /^\d+$/ : /^(?:\d+(?:\.\d)?|\.\d)$/
  if (!pattern.test(trimmed)) {
    return null
  }
  // Multiplying tenths by 1,000 in binary floating point can land slightly off an integer.
  const stored = Math.round(Number(trimmed) * scale)
  return isValidPassiveCaptureThreshold(field, stored) ? stored : null
}

/** Result of validating all five threshold draft fields on submit. */
export type ThresholdDraftsResult =
  | { ok: true; thresholds: PassiveCaptureThresholds }
  | { ok: false; errors: ThresholdFieldErrors }

/** Parses all five draft fields, collecting an error message for every invalid field. */
export function parseThresholdDrafts(drafts: Readonly<ThresholdDrafts>): ThresholdDraftsResult {
  const thresholds: Partial<PassiveCaptureThresholds> = {}
  const errors: ThresholdFieldErrors = {}
  let hasErrors = false
  for (const spec of thresholdInputSpecs) {
    const stored = parseThresholdInput(spec.field, drafts[spec.field])
    if (stored === null) {
      errors[spec.field] = spec.error
      hasErrors = true
    } else {
      thresholds[spec.field] = stored
    }
  }
  return hasErrors
    ? { ok: false, errors }
    : { ok: true, thresholds: thresholds as PassiveCaptureThresholds }
}

/** Checks whether two threshold objects hold the same value in every field. */
export function areThresholdsEqual(
  first: Readonly<PassiveCaptureThresholds>,
  second: Readonly<PassiveCaptureThresholds>,
): boolean {
  return passiveCaptureThresholdFields.every((field) => first[field] === second[field])
}

/** Formats a whole number of seconds for prose, such as `1 second` or `10 seconds`. */
export function formatSecondCount(seconds: number): string {
  return seconds === 1 ? '1 second' : `${numberFormat.format(seconds)} seconds`
}
