import { afterEach, describe, expect, it } from 'vitest'
import {
  readPairingLinkCode,
  takePairingCodeFromAddressBar,
  takeRememberedApprovalCode,
} from '@/lib/pairingLink'

/** A syntactically valid approval code made of synthetic characters. */
const approvalCode = 'Pq7_x-Lm2Vb9Tz4Nc8Rd1Hs6Kf3Wy5Ga0Je_Qu-Xo2Z'

describe('readPairingLinkCode', () => {
  it('accepts exactly one well-formed code from the fragment or the legacy query', () => {
    expect(readPairingLinkCode('', `#code=${approvalCode}`)).toEqual({
      kind: 'accepted',
      code: approvalCode,
    })
    expect(readPairingLinkCode(`?code=${approvalCode}`, '')).toEqual({
      kind: 'accepted',
      code: approvalCode,
    })
  })

  it('rejects malformed, padded or repeated codes', () => {
    expect(readPairingLinkCode('', '#code=short')).toEqual({ kind: 'rejected' })
    expect(readPairingLinkCode('', `#code=${approvalCode}x`)).toEqual({ kind: 'rejected' })
    expect(readPairingLinkCode('', `#code=%20${approvalCode}`)).toEqual({ kind: 'rejected' })
    expect(readPairingLinkCode(`?code=${approvalCode}`, `#code=${approvalCode}`)).toEqual({
      kind: 'rejected',
    })
  })

  it('reports links without a code', () => {
    expect(readPairingLinkCode('', '')).toEqual({ kind: 'none' })
    expect(readPairingLinkCode('?other=1', '#top')).toEqual({ kind: 'none' })
  })
})

describe('takePairingCodeFromAddressBar', () => {
  afterEach(() => {
    window.history.replaceState(null, '', '/')
    takeRememberedApprovalCode()
  })

  it('removes the code from the address bar and hands it over once', () => {
    window.history.replaceState(null, '', `/pair#code=${approvalCode}`)

    takePairingCodeFromAddressBar(window.location, window.history)

    expect(window.location.href).toBe(`${window.location.origin}/pair`)
    expect(takeRememberedApprovalCode()).toEqual({ code: approvalCode, linkWasRejected: false })
    expect(takeRememberedApprovalCode()).toEqual({ code: null, linkWasRejected: false })
  })

  it('also scrubs a legacy query link and a malformed one', () => {
    window.history.replaceState(null, '', `/pair?code=${approvalCode}`)
    takePairingCodeFromAddressBar(window.location, window.history)
    expect(window.location.href).toBe(`${window.location.origin}/pair`)
    expect(takeRememberedApprovalCode().code).toBe(approvalCode)

    window.history.replaceState(null, '', '/pair?code=oops')
    takePairingCodeFromAddressBar(window.location, window.history)
    expect(window.location.href).toBe(`${window.location.origin}/pair`)
    expect(takeRememberedApprovalCode()).toEqual({ code: null, linkWasRejected: true })
  })

  it('leaves other pages alone', () => {
    window.history.replaceState(null, '', '/login?next=/pair')

    takePairingCodeFromAddressBar(window.location, window.history)

    expect(window.location.pathname + window.location.search).toBe('/login?next=/pair')
  })
})
