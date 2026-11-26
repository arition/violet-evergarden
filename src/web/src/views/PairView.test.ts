import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  mountAppAt,
  sessionActive,
  sessionMissing,
  stubAuthApi,
  stubSecureContext,
} from '@/test/authApp'

/** A syntactically valid approval code made of synthetic characters. */
const approvalCode = 'Pq7_x-Lm2Vb9Tz4Nc8Rd1Hs6Kf3Wy5Ga0Je_Qu-Xo2Z'

describe('PairView', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('keeps a pairing link code through sign-in and approves it', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': { status: 204 },
      'POST /api/auth/devices/pair-approve': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt(`/pair#code=${approvalCode}`)

    expect(router.currentRoute.value.fullPath).toBe('/login?next=/pair')
    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/pair'))

    const codeInput = wrapper.get<HTMLInputElement>('input#approval-code')
    expect(codeInput.element.value).toBe(approvalCode)
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Extension approved'))

    const approval = requests.find((request) => request.path === '/api/auth/devices/pair-approve')!
    expect(approval.body).toEqual({ approvalCode })
    for (const request of requests) {
      expect(request.url).not.toContain(approvalCode)
      expect(request.referrerPolicy).toBe('no-referrer')
    }
    expect(router.currentRoute.value.fullPath).not.toContain(approvalCode)
  })

  it('reads the legacy query link without keeping the code in the address', async () => {
    const { requests } = stubAuthApi({ 'GET /api/auth/session': sessionActive })
    const { wrapper, router } = await mountAppAt(`/pair?code=${approvalCode}`)

    expect(router.currentRoute.value.fullPath).toBe('/pair')
    expect(wrapper.get<HTMLInputElement>('input#approval-code').element.value).toBe(approvalCode)
    expect(requests.every((request) => !request.url.includes(approvalCode))).toBe(true)
  })

  it('asks for the code when the link is malformed', async () => {
    stubAuthApi({ 'GET /api/auth/session': sessionActive })
    const { wrapper, router } = await mountAppAt('/pair#code=not-a-code')

    expect(router.currentRoute.value.fullPath).toBe('/pair')
    expect(wrapper.get<HTMLInputElement>('input#approval-code').element.value).toBe('')
    expect(wrapper.get('[role="alert"]').text()).toContain('didn’t contain a valid code')
  })

  it('approves a pasted code and explains an expired one', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/devices/pair-approve': { status: 404 },
    })
    const { wrapper } = await mountAppAt('/pair')

    await wrapper.get('input#approval-code').setValue(`  ${approvalCode}  `)
    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(requests.at(-1)?.body).toEqual({ approvalCode })
    expect(wrapper.get('[role="alert"]').text()).toContain('has expired, was already approved')
  })

  it('does not send a code with the wrong shape', async () => {
    const { requests } = stubAuthApi({ 'GET /api/auth/session': sessionActive })
    const { wrapper } = await mountAppAt('/pair')

    await wrapper.get('input#approval-code').setValue('too-short')
    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(requests.some((request) => request.path.endsWith('/pair-approve'))).toBe(false)
    expect(wrapper.get('[role="alert"]').text()).toContain('43-character code')
  })

  it('holds the code in memory when the session ends before approval', async () => {
    stubAuthApi({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      'POST /api/auth/devices/pair-approve': [{ status: 401 }, { status: 204 }],
      'POST /api/auth/login': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/pair')

    await wrapper.get('input#approval-code').setValue(approvalCode)
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/login?next=/pair'))

    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/pair'))
    expect(wrapper.get<HTMLInputElement>('input#approval-code').element.value).toBe(approvalCode)
  })
})
