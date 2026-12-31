import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mountAppAt, sessionActive, stubAuthApi, stubSecureContext } from '@/test/authApp'
import type { StubRoutes } from '@/test/authApp'
import { buttonNamed, deferredReply, linkStartingWith, stubObjectUrls } from '@/test/libraryApp'

const savedId = '00000000-0000-4000-8000-0000000000aa'

function stubSave(routes: StubRoutes) {
  return stubAuthApi({ 'GET /api/auth/session': sessionActive, ...routes })
}

/** Finds the form inside the section with this heading. */
function sectionNamed(wrapper: VueWrapper, heading: string) {
  const section = wrapper
    .findAll('section')
    .find((candidate) => candidate.get('h2').text() === heading)
  if (section === undefined) throw new Error(`No section named ${heading}`)
  return section
}

/** Puts files into the hidden picker the way choosing them in the dialog does. */
async function chooseFiles(wrapper: VueWrapper, files: File[]) {
  const input = sectionNamed(wrapper, 'Save an image').get('input[type="file"]')
  Object.defineProperty(input.element, 'files', { value: files, configurable: true })
  await input.trigger('change')
}

describe('DirectSaveView', () => {
  let objectUrls: ReturnType<typeof stubObjectUrls>
  beforeEach(() => {
    stubSecureContext()
    objectUrls = stubObjectUrls()
  })
  afterEach(() => {
    objectUrls.restore()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('asks the server to save a page and links to the saved item', async () => {
    const { requests } = stubSave({
      'POST /api/library/save/url': {
        status: 200,
        json: { id: savedId, tier: 'Vault', expiresAt: null },
      },
    })
    const { wrapper } = await mountAppAt('/save')
    await flushPromises()
    expect(document.title).toBe('Save to Vault · Violet Evergarden')

    const section = sectionNamed(wrapper, 'Save a webpage')
    await section.get('input[type="url"]').setValue('  https://example.org/article  ')
    await section.get('form').trigger('submit')
    await flushPromises()

    const saves = requests.filter((request) => request.path === '/api/library/save/url')
    expect(saves.map((request) => [request.method, request.body])).toEqual([
      ['POST', { url: 'https://example.org/article' }],
    ])
    // The browser only talks to Violet; the server fetches the page.
    expect(
      requests.every((request) => new URL(request.url).origin === window.location.origin),
    ).toBe(true)
    expect(linkStartingWith(section, 'Open the saved item').attributes('href')).toBe(
      `/items/${savedId}`,
    )
    expect((section.get('input[type="url"]').element as HTMLInputElement).value).toBe('')
  })

  it('refuses addresses Violet cannot save before sending them, and explains server refusals', async () => {
    const { requests } = stubSave({ 'POST /api/library/save/url': { status: 400 } })
    const { wrapper } = await mountAppAt('/save')
    await flushPromises()
    const section = sectionNamed(wrapper, 'Save a webpage')
    const input = section.get('input[type="url"]')

    for (const [value, message] of [
      ['', 'Enter the address of the page to save.'],
      ['example.org', 'Enter a full address that starts with https:// or http://.'],
      ['ftp://example.org/file', 'Violet can save only http and https pages.'],
      ['https://user:secret@example.org/', 'Remove the user name or password from the address.'],
    ]) {
      await input.setValue(value)
      await section.get('form').trigger('submit')
      await flushPromises()
      expect(section.get('[role="alert"]').text()).toBe(message)
      expect(input.attributes('aria-invalid')).toBe('true')
    }
    expect(requests.some((request) => request.path === '/api/library/save/url')).toBe(false)

    await input.setValue('https://192.168.1.10/admin')
    await section.get('form').trigger('submit')
    await flushPromises()
    expect(section.get('[role="alert"]').text()).toContain('Violet can’t save this address.')
  })

  it('uploads a chosen image as raw bytes and links to the saved item', async () => {
    const { requests } = stubSave({
      'POST /api/library/save/image': {
        status: 200,
        json: { id: savedId, tier: 'Vault', expiresAt: null },
      },
    })
    const { wrapper } = await mountAppAt('/save')
    await flushPromises()
    const section = sectionNamed(wrapper, 'Save an image')
    const image = new File([new Uint8Array([137, 80, 78, 71])], 'harbor.png', { type: 'image/png' })

    await chooseFiles(wrapper, [image])
    expect(section.get('img').attributes('src')).toBe(objectUrls.created.at(-1))
    expect(section.text()).toContain('harbor.png')
    await buttonNamed(section, 'Save Image').trigger('click')
    await flushPromises()

    const upload = requests.find((request) => request.path === '/api/library/save/image')
    expect(upload?.method).toBe('POST')
    expect(upload?.rawBody).toBe(image)
    expect(upload?.headers.get('Content-Type')).toBe('image/png')
    expect(linkStartingWith(section, 'Open the saved item').attributes('href')).toBe(
      `/items/${savedId}`,
    )
    expect(section.find('img').exists()).toBe(false)
  })

  it('keeps the next address and image when earlier saves finish', async () => {
    const pageSave = deferredReply()
    const imageSave = deferredReply()
    stubSave({
      'POST /api/library/save/url': () => pageSave.reply,
      'POST /api/library/save/image': () => imageSave.reply,
    })
    const { wrapper } = await mountAppAt('/save')
    await flushPromises()
    const page = sectionNamed(wrapper, 'Save a webpage')
    const image = sectionNamed(wrapper, 'Save an image')
    const address = page.get<HTMLInputElement>('input[type="url"]')
    await address.setValue('https://example.org/first')
    await page.get('form').trigger('submit')
    await chooseFiles(wrapper, [new File(['a'], 'first.png', { type: 'image/png' })])
    await image.get('form').trigger('submit')

    await address.setValue('https://example.org/next')
    await chooseFiles(wrapper, [new File(['b'], 'next.png', { type: 'image/png' })])
    pageSave.release({ status: 200, json: { id: savedId } })
    imageSave.release({ status: 200, json: { id: savedId } })
    await flushPromises()

    expect(page.text()).toContain('Page saved to Vault.')
    expect(image.text()).toContain('Image saved to Vault.')
    expect(address.element.value).toBe('https://example.org/next')
    expect(image.get('figcaption').text()).toBe('next.png')
  })

  it('checks the image type, size and count before uploading', async () => {
    const { requests } = stubSave({})
    const { wrapper } = await mountAppAt('/save')
    await flushPromises()
    const section = sectionNamed(wrapper, 'Save an image')
    const oversized = new File(['x'], 'huge.png', { type: 'image/png' })
    Object.defineProperty(oversized, 'size', { value: 16 * 1024 * 1024 + 1 })
    const png = new File(['x'], 'a.png', { type: 'image/png' })

    for (const [files, message] of [
      [
        [new File(['<svg/>'], 'logo.svg', { type: 'image/svg+xml' })],
        'Use a JPEG, PNG, WebP or GIF image.',
      ],
      [[oversized], 'This image is larger than 16 MB. Use a smaller copy or a screenshot.'],
      [[png, png], 'Choose one image at a time.'],
    ] as const) {
      await chooseFiles(wrapper, [...files])
      expect(section.get('[role="alert"]').text()).toBe(message)
    }
    await buttonNamed(section, 'Save Image').trigger('click')
    await flushPromises()
    expect(section.get('[role="alert"]').text()).toBe('Choose, paste or drop an image first.')
    expect(requests.some((request) => request.path === '/api/library/save/image')).toBe(false)
  })
})
