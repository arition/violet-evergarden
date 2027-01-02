import { describe, expect, it } from 'vitest'
import {
  defaultPassiveCaptureSettings,
  defaultPassiveCaptureThresholds,
  evaluatePassiveCapture,
  inspectTabDomainRules,
  isValidPassiveCaptureThresholds,
  parseRuleDomain,
  readPassiveCaptureSettings,
  withDomainRule,
  withoutDomainRule,
} from './passiveCapturePolicy'
import type {
  DomainRule,
  PassiveCaptureDecision,
  PassiveCaptureSettings,
  PassiveCaptureThresholdField,
  PassiveCaptureThresholds,
  PassiveTabContext,
} from './passiveCapturePolicy'

const pairedServerOrigin = 'https://violet.example.test'

/** Evaluates a URL in a normal window of a paired browser, with optional rules and pause. */
function decide(
  url: string | undefined,
  settings: Partial<PassiveCaptureSettings> = {},
  tab: Partial<PassiveTabContext> = {},
): PassiveCaptureDecision {
  return evaluatePassiveCapture(
    { url, isIncognito: false, ...tab },
    { pairedServerOrigin, settings: { ...defaultPassiveCaptureSettings, ...settings } },
  )
}

/** Shorthand for the reason a URL is skipped, or the capture it gets. */
function outcome(url: string | undefined, rules: DomainRule[] = []): string {
  const decision = decide(url, { rules })
  return decision.capture === 'none' ? decision.reason : decision.capture
}

describe('evaluatePassiveCapture order of checks', () => {
  it('captures pages and images on an ordinary page with no rules', () => {
    expect(decide('https://news.example.com/article')).toEqual({
      capture: 'pages-and-images',
      rule: null,
    })
  })

  it('stays off until the browser is paired', () => {
    const settings = defaultPassiveCaptureSettings
    const tab = { url: 'https://news.example.com/', isIncognito: false }

    expect(evaluatePassiveCapture(tab, { pairedServerOrigin: null, settings })).toEqual({
      capture: 'none',
      reason: 'not-paired',
    })
    expect(evaluatePassiveCapture(tab, { pairedServerOrigin: 'not an origin', settings })).toEqual({
      capture: 'none',
      reason: 'not-paired',
    })
  })

  it('skips private windows even when a rule asks for everything', () => {
    const rules: DomainRule[] = [{ domain: 'example.com', mode: 'always-stream' }]

    expect(decide('https://example.com/', { rules }, { isIncognito: true })).toEqual({
      capture: 'none',
      reason: 'private-tab',
    })
  })

  it('treats a tab whose private state is unknown as private', () => {
    const unknown = { isIncognito: undefined as unknown as boolean }

    expect(decide('https://example.com/', {}, unknown)).toEqual({
      capture: 'none',
      reason: 'private-tab',
    })
  })

  it.each([
    undefined,
    '',
    'not a url',
    'about:blank',
    'chrome://settings/',
    'edge://settings/',
    'about:preferences',
    'chrome-extension://abcdefghijklmnop/options.html',
    'moz-extension://0d1e5c6a/options.html',
    'file:///home/owner/notes.html',
    'data:text/html,<p>hi</p>',
    'blob:https://example.com/2b7c1a4e',
    'view-source:https://example.com/',
    'javascript:alert(1)',
    'ftp://files.example.com/',
  ])('skips the non-web URL %s', (url) => {
    expect(outcome(url)).toBe('unsupported-url')
  })

  it('skips everything while paused, whatever the rules say', () => {
    const rules: DomainRule[] = [{ domain: 'example.com', mode: 'always-stream' }]

    expect(decide('https://example.com/', { paused: true, rules })).toEqual({
      capture: 'none',
      reason: 'paused',
    })
  })

  it('reports a private window before the pause', () => {
    expect(decide('https://example.com/', { paused: true }, { isIncognito: true })).toEqual({
      capture: 'none',
      reason: 'private-tab',
    })
  })
})

describe('built-in local network exclusion', () => {
  it.each([
    'http://localhost:5173/',
    'http://LOCALHOST./',
    'http://%6c%6fcalhost/',
    'http://app.localhost/',
    'http://nas/',
    'http://printer.local/',
    'http://router.lan/',
    'http://hub.home.arpa/',
    'http://grafana.svc.internal/',
    'http://box.localdomain/',
    'http://127.0.0.1/',
    'http://127.255.255.254/',
    'http://127.1/',
    'http://0x7f.1/',
    'http://2130706433/',
    'http://0.0.0.0:8080/',
    'http://10.0.0.1/',
    'http://10.255.255.255/',
    'http://172.16.0.1/',
    'http://172.31.255.255/',
    'http://192.168.0.1/',
    'http://192.168.255.255/',
    'http://169.254.169.254/',
    'http://100.64.0.1/',
    'http://100.127.255.255/',
    'http://[::1]/',
    'http://[::]/',
    'http://[fc00::1]/',
    'http://[fd12:3456:789a::1]/',
    'http://[fe80::1]/',
    'http://[febf::1]/',
    'http://[fec0::1]/',
    'http://[::ffff:127.0.0.1]/',
    'http://[::ffff:192.168.1.1]/',
    'http://[0:0:0:0:0:ffff:a00:1]/',
    'http://[::10.0.0.1]/',
    'http://[::ffff:0:172.16.0.1]/',
    'http://[64:ff9b::192.168.0.1]/',
  ])('skips %s', (url) => {
    expect(outcome(url)).toBe('local-network')
  })

  it.each([
    'http://11.0.0.1/',
    'http://172.15.255.255/',
    'http://172.32.0.1/',
    'http://192.167.255.255/',
    'http://192.169.0.1/',
    'http://169.253.0.1/',
    'http://169.255.0.1/',
    'http://100.63.255.255/',
    'http://100.128.0.1/',
    'http://128.0.0.1/',
    'http://8.8.8.8/',
    'http://[2001:db8::1]/',
    'http://[fe00::1]/',
    'http://[ff02::1]/',
    'http://[::ffff:8.8.8.8]/',
    'http://[64:ff9b::808:808]/',
    'https://localhost.example.com/',
    'https://notlocalhost.com/',
    'https://example.local.com/',
    'https://my.lan.example/',
  ])('allows the public address %s', (url) => {
    expect(outcome(url)).toBe('pages-and-images')
  })
})

describe('built-in Violet server exclusion', () => {
  it('skips the paired server on any port and path', () => {
    expect(outcome('https://violet.example.test/items/1')).toBe('violet-server')
    expect(outcome('http://VIOLET.example.test.:8443/')).toBe('violet-server')
  })

  it('does not extend to other hosts under the same domain', () => {
    expect(outcome('https://blog.example.test/')).toBe('pages-and-images')
  })
})

describe('built-in sign-in exclusion', () => {
  it.each([
    'https://owner:secret@example.com/',
    'https://owner@example.com/',
    'https://accounts.google.com/v3/signin',
    'https://login.microsoftonline.com/common/oauth2',
    'https://company.okta.com/app',
    'https://okta.com/',
    'https://tenant.eu.auth0.com/u/login',
    'https://id.atlassian.com/',
    'https://appleid.apple.com/',
    'https://secure.example.com/',
    'https://example.com/login',
    'https://example.com/LOGIN',
    'https://example.com/users/sign_in',
    'https://example.com/account/sign-up?ref=home',
    'https://example.com/wp-login.php',
    'https://example.com/wp-admin/',
    'https://example.com/settings/password/',
    'https://example.com/oauth2/authorize?client_id=1',
    'https://example.com/auth/callback',
    'https://example.com/login;jsessionid=abc',
    'https://example.com/%6Cogin',
    'https://example.com/%256Cogin',
    'https://example.com/a%2Flogin',
    'https://example.com/a%5Csignin',
    'https://example.com/#/login',
    'https://example.com/#!/signin',
    'https://example.com/2fa',
  ])('skips %s', (url) => {
    expect(outcome(url)).toBe('sign-in')
  })

  it.each([
    'https://example.com/blog/login-tips',
    'https://example.com/logins',
    'https://example.com/catalog',
    'https://loginexample.com/',
    'https://example.com/?next=/login',
    'https://example.com/#login-form',
    'https://example.com/%E0%A4%A',
    'https://notokta.com/',
    'https://okta.com.attacker.example/',
  ])('allows %s', (url) => {
    expect(outcome(url)).toBe('pages-and-images')
  })
})

describe('built-in webmail exclusion', () => {
  it.each([
    'https://mail.google.com/mail/u/0/',
    'https://mail.yahoo.com/',
    'https://outlook.office.com/mail/',
    'https://outlook.live.com/',
    'https://app.fastmail.com/',
    'https://mail.proton.me/u/0/inbox',
    'https://www.icloud.com/mail',
    'https://webmail.example.org/',
    'https://example.edu/owa/',
    'https://example.com/Webmail/',
    'https://example.com/roundcube/?_task=mail',
  ])('skips %s', (url) => {
    expect(outcome(url)).toBe('webmail')
  })

  it.each([
    'https://mailchimp.com/',
    'https://blog.example.com/mailing-list',
    'https://fastmail.com.attacker.example/',
    'https://notfastmail.com/',
  ])('allows %s', (url) => {
    expect(outcome(url)).toBe('pages-and-images')
  })
})

describe('built-in banking exclusion', () => {
  it.each([
    'https://www.bankofamerica.com/',
    'https://www.usbank.com/',
    'https://onlinebanking.example.de/',
    'https://www.chase.com/',
    'https://www.paypal.com/myaccount/summary',
    'https://dashboard.stripe.com/payments',
    'https://www.wellsfargo.com/',
    'https://example.com/en/personal-banking/',
  ])('skips %s', (url) => {
    expect(outcome(url)).toBe('banking')
  })

  it.each([
    'https://stripe.com/docs',
    'https://notchase.com/',
    'https://paypal.com.attacker.example/',
    'https://example.com/chase',
  ])('allows %s', (url) => {
    expect(outcome(url)).toBe('pages-and-images')
  })
})

describe('owner domain rules', () => {
  const block: DomainRule = { domain: 'example.com', mode: 'block' }

  it.each([
    'https://example.com/',
    'https://www.example.com/news',
    'https://a.b.example.com/',
    'https://EXAMPLE.com./',
    'http://example.com:8080/',
  ])('blocks %s under a Block Domain rule for example.com', (url) => {
    expect(outcome(url, [block])).toBe('blocked-domain')
  })

  it.each(['https://badexample.com/', 'https://example.com.attacker.test/', 'https://example.co/'])(
    'stops a rule for example.com at the label boundary for %s',
    (url) => {
      expect(outcome(url, [block])).toBe('pages-and-images')
    },
  )

  it('keeps viewport images out under Pages Only', () => {
    const rule: DomainRule = { domain: 'gallery.example', mode: 'pages-only' }

    expect(decide('https://art.gallery.example/post/1', { rules: [rule] })).toEqual({
      capture: 'pages',
      rule,
    })
  })

  it('lets the more specific rule decide between Always Stream and Pages Only', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'pages-only' },
      { domain: 'art.example.com', mode: 'always-stream' },
      { domain: 'text.art.example.com', mode: 'pages-only' },
    ]

    expect(outcome('https://example.com/', rules)).toBe('pages')
    expect(outcome('https://art.example.com/', rules)).toBe('pages-and-images')
    expect(outcome('https://text.art.example.com/', rules)).toBe('pages')
    expect(decide('https://art.example.com/', { rules })).toEqual({
      capture: 'pages-and-images',
      rule: rules[1],
    })
  })

  it('applies a parent Block Domain rule over a more specific Always Stream rule', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'block' },
      { domain: 'art.example.com', mode: 'always-stream' },
    ]

    expect(outcome('https://art.example.com/', rules)).toBe('blocked-domain')
  })

  it('never lets Always Stream override a built-in exclusion', () => {
    const rules: DomainRule[] = [
      { domain: 'mybank.example', mode: 'always-stream' },
      { domain: '192.168.1.10', mode: 'always-stream' },
      { domain: 'example.org', mode: 'always-stream' },
      { domain: 'violet.example.test', mode: 'always-stream' },
    ]

    expect(outcome('https://mybank.example/', rules)).toBe('banking')
    expect(outcome('http://192.168.1.10/', rules)).toBe('local-network')
    expect(outcome('https://example.org/login', rules)).toBe('sign-in')
    expect(outcome('https://violet.example.test/', rules)).toBe('violet-server')
  })

  it('matches international domain names in either spelling', () => {
    const rule: DomainRule = { domain: parseRuleDomain('bücher.de') ?? '', mode: 'block' }

    expect(rule.domain).toBe('xn--bcher-kva.de')
    expect(outcome('https://www.BÜCHER.de/', [rule])).toBe('blocked-domain')
    expect(outcome('https://www.xn--bcher-kva.de/', [rule])).toBe('blocked-domain')
    expect(outcome('https://bucher.de/', [rule])).toBe('pages-and-images')
  })

  it('matches IP address rules exactly', () => {
    const rules: DomainRule[] = [
      { domain: '203.0.113.5', mode: 'block' },
      { domain: '[2001:db8::1]', mode: 'block' },
    ]

    expect(outcome('http://203.0.113.5:8080/', rules)).toBe('blocked-domain')
    expect(outcome('http://203.0.113.50/', rules)).toBe('pages-and-images')
    expect(outcome('http://15.203.0.113.5.example/', rules)).toBe('pages-and-images')
    expect(outcome('http://[2001:DB8:0::1]/', rules)).toBe('blocked-domain')
    expect(outcome('http://[2001:db8::2]/', rules)).toBe('pages-and-images')
  })

  it('picks the more restrictive mode when one domain has two rules', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'always-stream' },
      { domain: 'example.com', mode: 'pages-only' },
    ]

    expect(outcome('https://example.com/', rules)).toBe('pages')
  })
})

describe('parseRuleDomain', () => {
  it.each([
    ['example.com', 'example.com'],
    ['  Example.COM  ', 'example.com'],
    ['https://www.example.com/path?q=1#top', 'www.example.com'],
    ['*.example.com', 'example.com'],
    ['example.com:8443', 'example.com'],
    ['example.com.', 'example.com'],
    ['http://owner:secret@example.com/', 'example.com'],
    ['bücher.de', 'xn--bcher-kva.de'],
    ['xn--bcher-kva.de', 'xn--bcher-kva.de'],
    ['203.0.113.5', '203.0.113.5'],
    ['[2001:DB8::1]', '[2001:db8::1]'],
  ])('reads %j as %j', (input, expected) => {
    expect(parseRuleDomain(input)).toBe(expected)
  })

  it.each([
    '',
    '   ',
    'com',
    'localhost',
    'exa mple.com',
    'ftp://example.com',
    'chrome://settings',
    '.example.com',
    'a..b.com',
    'http://',
    'javascript:alert(1)',
    `${Array(4).fill('a'.repeat(63)).join('.')}.com`,
  ])('refuses %j', (input) => {
    expect(parseRuleDomain(input)).toBeNull()
  })
})

const customThresholds: PassiveCaptureThresholds = {
  pageDwellMs: 25_000,
  imageVisibleMs: 2_500,
  imageVisiblePercent: 75,
  minImageSidePx: 400,
  maxImagesPerRoute: 10,
}

const minThresholds: PassiveCaptureThresholds = {
  pageDwellMs: 1_000,
  imageVisibleMs: 500,
  imageVisiblePercent: 10,
  minImageSidePx: 50,
  maxImagesPerRoute: 1,
}

const maxThresholds: PassiveCaptureThresholds = {
  pageDwellMs: 300_000,
  imageVisibleMs: 30_000,
  imageVisiblePercent: 100,
  minImageSidePx: 4_096,
  maxImagesPerRoute: 200,
}

describe('readPassiveCaptureSettings', () => {
  it('starts with capture on, no rules, and default thresholds on a fresh install', () => {
    expect(readPassiveCaptureSettings(undefined)).toEqual({
      paused: false,
      rules: [],
      thresholds: {
        pageDwellMs: 10_000,
        imageVisibleMs: 1_500,
        imageVisiblePercent: 50,
        minImageSidePx: 300,
        maxImagesPerRoute: 32,
      },
    })
  })

  it('reads well-formed settings and sorts rules by domain', () => {
    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: [
          { domain: 'zeta.example', mode: 'block' },
          { domain: 'alpha.example', mode: 'pages-only' },
        ],
      }),
    ).toEqual({
      paused: false,
      rules: [
        { domain: 'alpha.example', mode: 'pages-only' },
        { domain: 'zeta.example', mode: 'block' },
      ],
      thresholds: defaultPassiveCaptureThresholds,
    })
  })

  it.each([null, 'paused', 42, []])('pauses capture for the unreadable record %j', (stored) => {
    expect(readPassiveCaptureSettings(stored)).toEqual({
      paused: true,
      rules: [],
      thresholds: defaultPassiveCaptureThresholds,
    })
  })

  it('pauses capture and keeps valid rules when part of the record is malformed', () => {
    const block: DomainRule = { domain: 'example.com', mode: 'block' }

    expect(readPassiveCaptureSettings({ paused: 'no', rules: [block] })).toEqual({
      paused: true,
      rules: [block],
      thresholds: defaultPassiveCaptureThresholds,
    })
    expect(readPassiveCaptureSettings({ paused: false, rules: 'example.com' })).toEqual({
      paused: true,
      rules: [],
      thresholds: defaultPassiveCaptureThresholds,
    })
    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: [
          block,
          { domain: 'other.example', mode: 'allow' },
          { domain: 'EXAMPLE.org', mode: 'block' },
          { domain: 42, mode: 'block' },
          null,
        ],
      }),
    ).toEqual({ paused: true, rules: [block], thresholds: defaultPassiveCaptureThresholds })
  })

  it('reads valid custom thresholds and keeps capture running', () => {
    expect(
      readPassiveCaptureSettings({ paused: false, rules: [], thresholds: customThresholds }),
    ).toEqual({
      paused: false,
      rules: [],
      thresholds: customThresholds,
    })
  })

  it.each([minThresholds, maxThresholds])(
    'reads boundary thresholds %o without pausing',
    (thresholds) => {
      expect(readPassiveCaptureSettings({ paused: false, rules: [], thresholds })).toEqual({
        paused: false,
        rules: [],
        thresholds,
      })
    },
  )

  it('applies default thresholds and keeps pause state when thresholds are omitted', () => {
    const block: DomainRule = { domain: 'example.com', mode: 'block' }

    expect(readPassiveCaptureSettings({ paused: false, rules: [block] })).toEqual({
      paused: false,
      rules: [block],
      thresholds: defaultPassiveCaptureThresholds,
    })
    expect(readPassiveCaptureSettings({ paused: true, rules: [] })).toEqual({
      paused: true,
      rules: [],
      thresholds: defaultPassiveCaptureThresholds,
    })
  })

  it.each<readonly [PassiveCaptureThresholdField, unknown]>([
    ['pageDwellMs', 999],
    ['pageDwellMs', 301_000],
    ['pageDwellMs', 10_500],
    ['imageVisibleMs', 400],
    ['imageVisibleMs', 30_100],
    ['imageVisibleMs', 1_550],
    ['imageVisiblePercent', 9],
    ['imageVisiblePercent', 101],
    ['imageVisiblePercent', 50.5],
    ['minImageSidePx', 49],
    ['minImageSidePx', 4_097],
    ['maxImagesPerRoute', 0],
    ['maxImagesPerRoute', 201],
    ['maxImagesPerRoute', '10'],
    ['imageVisibleMs', Number.NaN],
    ['minImageSidePx', Number.POSITIVE_INFINITY],
    ['minImageSidePx', null],
  ])('pauses capture and resets only %s when stored as %o', (field, invalidValue) => {
    const block: DomainRule = { domain: 'example.com', mode: 'block' }

    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: [block],
        thresholds: { ...customThresholds, [field]: invalidValue },
      }),
    ).toEqual({
      paused: true,
      rules: [block],
      thresholds: { ...customThresholds, [field]: defaultPassiveCaptureThresholds[field] },
    })
  })

  it('pauses capture and fills in defaults for missing threshold fields', () => {
    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: [],
        thresholds: { pageDwellMs: 30_000, maxImagesPerRoute: 5 },
      }),
    ).toEqual({
      paused: true,
      rules: [],
      thresholds: { ...defaultPassiveCaptureThresholds, pageDwellMs: 30_000, maxImagesPerRoute: 5 },
    })
  })

  it.each([null, 42, 'fast', [], {}])(
    'pauses capture with default thresholds when stored thresholds are %o',
    (thresholds) => {
      const rule: DomainRule = { domain: 'example.com', mode: 'pages-only' }

      expect(readPassiveCaptureSettings({ paused: false, rules: [rule], thresholds })).toEqual({
        paused: true,
        rules: [rule],
        thresholds: defaultPassiveCaptureThresholds,
      })
    },
  )

  it('keeps valid thresholds when paused state or rules are malformed', () => {
    expect(
      readPassiveCaptureSettings({ paused: 'no', rules: [], thresholds: customThresholds }),
    ).toEqual({
      paused: true,
      rules: [],
      thresholds: customThresholds,
    })
    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: ['not-a-rule'],
        thresholds: customThresholds,
      }),
    ).toEqual({
      paused: true,
      rules: [],
      thresholds: customThresholds,
    })
  })

  it('keeps the more restrictive rule when a domain is stored twice', () => {
    expect(
      readPassiveCaptureSettings({
        paused: false,
        rules: [
          { domain: 'example.com', mode: 'block' },
          { domain: 'example.com', mode: 'always-stream' },
        ],
      }),
    ).toEqual({
      paused: true,
      rules: [{ domain: 'example.com', mode: 'block' }],
      thresholds: defaultPassiveCaptureThresholds,
    })
  })
})

describe('isValidPassiveCaptureThresholds', () => {
  /** Default thresholds with some fields replaced, possibly by values of the wrong type. */
  function withFields(fields: Record<string, unknown>): unknown {
    return { ...defaultPassiveCaptureThresholds, ...fields }
  }

  it('accepts the defaults and custom values inside every range', () => {
    expect(isValidPassiveCaptureThresholds(defaultPassiveCaptureThresholds)).toBe(true)
    expect(isValidPassiveCaptureThresholds(customThresholds)).toBe(true)
    expect(isValidPassiveCaptureThresholds({ ...customThresholds, extra: true })).toBe(true)
  })

  it('accepts the smallest and largest value of each range', () => {
    expect(isValidPassiveCaptureThresholds(minThresholds)).toBe(true)
    expect(isValidPassiveCaptureThresholds(maxThresholds)).toBe(true)
  })

  it.each([
    { pageDwellMs: 0 },
    { pageDwellMs: 10_500 },
    { pageDwellMs: 301_000 },
    { imageVisibleMs: 200 },
    { imageVisibleMs: 1_250 },
    { imageVisibleMs: 30_100 },
    { imageVisiblePercent: 5 },
    { imageVisiblePercent: 105 },
    { imageVisiblePercent: 50.5 },
    { minImageSidePx: 49 },
    { minImageSidePx: 4_097 },
    { maxImagesPerRoute: 0 },
    { maxImagesPerRoute: 201 },
  ])('rejects the out-of-range or off-step value %j', (fields) => {
    expect(isValidPassiveCaptureThresholds(withFields(fields))).toBe(false)
  })

  it.each([
    { pageDwellMs: '10000' },
    { imageVisibleMs: Number.NaN },
    { minImageSidePx: Number.POSITIVE_INFINITY },
    { maxImagesPerRoute: null },
    { imageVisiblePercent: undefined },
  ])('rejects the non-numeric value %j', (fields) => {
    expect(isValidPassiveCaptureThresholds(withFields(fields))).toBe(false)
  })

  it.each([
    undefined,
    null,
    42,
    'thresholds',
    [],
    {},
    { pageDwellMs: 10_000, imageVisibleMs: 1_500, imageVisiblePercent: 50, minImageSidePx: 300 },
  ])('rejects the value %j that is not a full thresholds object', (value) => {
    expect(isValidPassiveCaptureThresholds(value)).toBe(false)
  })
})

describe('inspectTabDomainRules', () => {
  /** Inspects a URL against the given domain rules. */
  function inspect(url: string | undefined, rules: DomainRule[] = []) {
    return inspectTabDomainRules(url, { rules })
  }

  it('reports the canonical host and no rules on an ordinary page', () => {
    expect(inspect('https://WWW.Example.com.:8443/path?q=1#top')).toEqual({
      host: 'www.example.com',
      effectiveRule: null,
      exactHostRule: null,
    })
  })

  it('converts international and IP hosts to the form rules use', () => {
    expect(inspect('https://www.BÜCHER.de/').host).toBe('www.xn--bcher-kva.de')
    expect(inspect('http://203.0.113.5:8080/').host).toBe('203.0.113.5')
    expect(inspect('http://[2001:DB8:0::1]/').host).toBe('[2001:db8::1]')
  })

  it.each([undefined, '', 'not a url', 'chrome://settings/', 'file:///notes.html'])(
    'has no host for the non-web URL %j',
    (url) => {
      expect(inspect(url, [{ domain: 'example.com', mode: 'block' }])).toEqual({
        host: null,
        effectiveRule: null,
        exactHostRule: null,
      })
    },
  )

  it('reports a rule set on exactly this host as both effective and exact', () => {
    const rule: DomainRule = { domain: 'news.example.com', mode: 'pages-only' }

    expect(inspect('https://news.example.com/', [rule])).toEqual({
      host: 'news.example.com',
      effectiveRule: rule,
      exactHostRule: rule,
    })
  })

  it('reports a parent domain rule as effective without an exact rule', () => {
    const rule: DomainRule = { domain: 'example.com', mode: 'always-stream' }

    expect(inspect('https://a.b.example.com/', [rule])).toEqual({
      host: 'a.b.example.com',
      effectiveRule: rule,
      exactHostRule: null,
    })
  })

  it('picks the most specific rule when several domains match', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'pages-only' },
      { domain: 'art.example.com', mode: 'always-stream' },
    ]

    expect(inspect('https://cdn.art.example.com/', rules).effectiveRule).toEqual(rules[1])
  })

  it('lets a parent Block Domain rule win over a rule on the host itself', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'block' },
      { domain: 'art.example.com', mode: 'always-stream' },
    ]

    expect(inspect('https://art.example.com/', rules)).toEqual({
      host: 'art.example.com',
      effectiveRule: rules[0],
      exactHostRule: rules[1],
    })
  })

  it('ignores rules that only share a suffix without a label boundary', () => {
    expect(inspect('https://badexample.com/', [{ domain: 'example.com', mode: 'block' }])).toEqual({
      host: 'badexample.com',
      effectiveRule: null,
      exactHostRule: null,
    })
  })

  it('still reports rules when paused or when a built-in exclusion keeps the page out', () => {
    const rule: DomainRule = { domain: 'mybank.example', mode: 'always-stream' }

    expect(outcome('https://mybank.example/', [rule])).toBe('banking')
    expect(inspect('https://mybank.example/', [rule]).effectiveRule).toEqual(rule)
    expect(
      inspectTabDomainRules('https://mybank.example/', { paused: true, rules: [rule] }),
    ).toEqual({
      host: 'mybank.example',
      effectiveRule: rule,
      exactHostRule: rule,
    })
  })

  it('agrees with evaluatePassiveCapture about the rule that decides', () => {
    const rules: DomainRule[] = [
      { domain: 'example.com', mode: 'pages-only' },
      { domain: 'art.example.com', mode: 'always-stream' },
      { domain: 'text.art.example.com', mode: 'pages-only' },
    ]

    for (const url of [
      'https://example.com/',
      'https://art.example.com/',
      'https://text.art.example.com/',
    ]) {
      const decision = decide(url, { rules })
      const decidingRule = decision.capture === 'none' ? null : decision.rule
      expect(inspect(url, rules).effectiveRule).toEqual(decidingRule)
    }
  })
})

describe('withDomainRule and withoutDomainRule', () => {
  it('adds, replaces and removes rules by domain', () => {
    let settings = withDomainRule(defaultPassiveCaptureSettings, {
      domain: 'b.example',
      mode: 'block',
    })
    settings = withDomainRule(settings, { domain: 'a.example', mode: 'pages-only' })
    settings = withDomainRule(settings, { domain: 'b.example', mode: 'always-stream' })

    expect(settings.rules).toEqual([
      { domain: 'a.example', mode: 'pages-only' },
      { domain: 'b.example', mode: 'always-stream' },
    ])
    expect(withoutDomainRule(settings, 'a.example').rules).toEqual([
      { domain: 'b.example', mode: 'always-stream' },
    ])
    expect(defaultPassiveCaptureSettings.rules).toEqual([])
  })
})
