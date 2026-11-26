import { expect, test } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'

/** A syntactically valid approval code made of synthetic characters. */
const approvalCode = 'Pq7_x-Lm2Vb9Tz4Nc8Rd1Hs6Kf3Wy5Ga0Je_Qu-Xo2Z'

test.describe('extension pairing approval', () => {
  test('approves a pairing link after sign-in without exposing the code', async ({ page }) => {
    const visitedUrls: string[] = []
    page.on('framenavigated', (frame) => {
      if (frame === page.mainFrame()) {
        visitedUrls.push(frame.url())
      }
    })
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 401 },
      'POST /api/auth/login': { status: 204 },
      'POST /api/auth/devices/pair-approve': { status: 204 },
    })

    await page.goto(`/pair#code=${approvalCode}`)
    await expect(page).toHaveURL('/login?next=/pair')

    await page.getByLabel('Password', { exact: true }).fill('fixture password for e2e only')
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()

    await expect(page).toHaveURL('/pair')
    await expect(page).toHaveTitle('Approve extension · Violet Evergarden')
    await expect(page.getByLabel('Pairing code')).toHaveValue(approvalCode)
    await page.getByRole('button', { name: 'Approve extension' }).click()

    await expect(page.getByRole('status')).toContainText('Extension approved')
    const approval = requests.find((request) => request.path === '/api/auth/devices/pair-approve')!
    expect(approval.body).toEqual({ approvalCode })
    for (const request of requests) {
      expect(request.url).not.toContain(approvalCode)
      expect(request.headers.referer).toBeUndefined()
    }
    // The only address that ever held the code was the one the extension opened.
    expect(visitedUrls.slice(1).some((url) => url.includes(approvalCode))).toBe(false)
    await page.goBack()
    expect(page.url()).not.toContain(approvalCode)
  })

  test('reads a legacy query link and explains an expired code with reduced motion', async ({
    page,
  }) => {
    await page.emulateMedia({ reducedMotion: 'reduce' })
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 204 },
      'POST /api/auth/devices/pair-approve': { status: 404 },
    })

    await page.goto(`/pair?code=${approvalCode}`)
    await expect(page).toHaveURL('/pair')
    const code = page.getByLabel('Pairing code')
    await expect(code).toHaveValue(approvalCode)

    await code.press('Enter')

    await expect(page.getByRole('alert')).toContainText('has expired, was already approved')
    expect(requests.filter((request) => request.url.includes(approvalCode))).toEqual([])
  })

  test('accepts a pasted code after a reload with the keyboard', async ({ page }) => {
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 204 },
      'POST /api/auth/devices/pair-approve': { status: 204 },
    })

    await page.goto(`/pair#code=${approvalCode}`)
    await expect(page).toHaveURL('/pair')
    await expect(page.getByLabel('Pairing code')).toHaveValue(approvalCode)

    await page.reload()
    await expect(page.getByLabel('Pairing code')).toHaveValue('')

    await page.keyboard.press('Tab')
    await expect(page.getByLabel('Pairing code')).toBeFocused()
    await page.keyboard.insertText(approvalCode)
    await page.keyboard.press('Enter')

    await expect(page.getByRole('status')).toContainText('Extension approved')
    expect(requests.at(-1)?.body).toEqual({ approvalCode })
  })
})
