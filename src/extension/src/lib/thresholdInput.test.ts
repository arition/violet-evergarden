import { describe, expect, it } from 'vitest'
import { defaultPassiveCaptureThresholds } from './passiveCapturePolicy'
import {
  areThresholdsEqual,
  formatSecondCount,
  formatThresholdDrafts,
  parseThresholdDrafts,
  parseThresholdInput,
} from './thresholdInput'

describe('parseThresholdInput', () => {
  it('converts shown units to stored integers', () => {
    expect(parseThresholdInput('pageDwellMs', ' 25 ')).toBe(25_000)
    expect(parseThresholdInput('imageVisibleMs', '0.7')).toBe(700)
    expect(parseThresholdInput('imageVisibleMs', '.5')).toBe(500)
    expect(parseThresholdInput('imageVisibleMs', '30')).toBe(30_000)
    expect(parseThresholdInput('imageVisiblePercent', '100')).toBe(100)
    expect(parseThresholdInput('minImageSidePx', '4096')).toBe(4_096)
    expect(parseThresholdInput('maxImagesPerRoute', '1')).toBe(1)
  })

  it.each([
    ['pageDwellMs', ''],
    ['pageDwellMs', '   '],
    ['pageDwellMs', '0'],
    ['pageDwellMs', '301'],
    ['pageDwellMs', '10.5'],
    ['pageDwellMs', '10.0'],
    ['pageDwellMs', '1e2'],
    ['pageDwellMs', '+5'],
    ['imageVisibleMs', '0.4'],
    ['imageVisibleMs', '1.25'],
    ['imageVisibleMs', '30.1'],
    ['imageVisibleMs', '-1'],
    ['imageVisiblePercent', '9'],
    ['imageVisiblePercent', '50.5'],
    ['minImageSidePx', '49'],
    ['minImageSidePx', '4,096'],
    ['maxImagesPerRoute', '201'],
    ['maxImagesPerRoute', '0x10'],
  ] as const)('refuses %s = %j', (field, input) => {
    expect(parseThresholdInput(field, input)).toBeNull()
  })
})

describe('parseThresholdDrafts', () => {
  it('reads formatted defaults back to the same thresholds', () => {
    expect(parseThresholdDrafts(formatThresholdDrafts(defaultPassiveCaptureThresholds))).toEqual({
      ok: true,
      thresholds: defaultPassiveCaptureThresholds,
    })
  })

  it('names every field that needs fixing', () => {
    const result = parseThresholdDrafts({
      ...formatThresholdDrafts(defaultPassiveCaptureThresholds),
      pageDwellMs: '0',
      maxImagesPerRoute: '',
    })
    expect(result.ok).toBe(false)
    expect(result.ok ? [] : Object.keys(result.errors)).toEqual([
      'pageDwellMs',
      'maxImagesPerRoute',
    ])
  })
})

describe('areThresholdsEqual', () => {
  it('matches only when all five fields hold the same values', () => {
    expect(
      areThresholdsEqual(defaultPassiveCaptureThresholds, { ...defaultPassiveCaptureThresholds }),
    ).toBe(true)
    expect(
      areThresholdsEqual(defaultPassiveCaptureThresholds, {
        ...defaultPassiveCaptureThresholds,
        maxImagesPerRoute: 10,
      }),
    ).toBe(false)
  })
})

describe('formatSecondCount', () => {
  it('uses the singular only for one second', () => {
    expect(formatSecondCount(1)).toBe('1 second')
    expect(formatSecondCount(10)).toBe('10 seconds')
  })
})
