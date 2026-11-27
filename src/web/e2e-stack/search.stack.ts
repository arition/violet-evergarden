/// <reference lib="dom" />
// Page callbacks below run in the browser, so they use DOM types.
import type { Locator, Page } from '@playwright/test'
import { backendFixture, reencodePngAsJpeg, syntheticPhoto } from './rasters.ts'
import {
  anonymousApi,
  eventually,
  expect,
  issueDevice,
  listItems,
  readItem,
  saveImageToVault,
  searchText,
  test,
  uniqueSuffix,
} from './stackTest.ts'
import type { SearchHit } from './stackTest.ts'

/** Descriptions the backend's SigLIP tests already rank against these fixtures. */
const appleQuery = 'a shiny red apple with a green leaf'
const carQuery = 'a blue car with black wheels'

/** The asset ID behind a saved image item, read from its preview. */
async function assetOf(api: Parameters<typeof readItem>[0], id: string): Promise<string> {
  const item = await readItem(api, id)
  expect(item?.preview?.assetId).toBeTruthy()
  return item!.preview!.assetId
}

/**
 * The first image hit's asset, which is what the visual ranking decided. With `tier`, only images
 * in that tier count: Vault images also match through their deep text embeddings and win ties.
 */
function firstImageAsset(hits: SearchHit[], tier?: SearchHit['tier']): string | undefined {
  return hits.find((hit) => hit.kind === 'Image' && (tier === undefined || hit.tier === tier))
    ?.preview?.assetId
}

/** Pastes image bytes into the search box the way a browser hands over a copied image. */
async function pasteImage(box: Locator, bytes: Buffer, type: string) {
  await box.evaluate(
    (input, { data, mime }) => {
      const transfer = new DataTransfer()
      transfer.items.add(new File([new Uint8Array(data)], 'pasted', { type: mime }))
      input.dispatchEvent(
        new ClipboardEvent('paste', { clipboardData: transfer, bubbles: true, cancelable: true }),
      )
    },
    { data: [...bytes], mime: type },
  )
}

/** Runs one search from the search bar and returns the JSON the page received. */
async function searchFromBar(page: Page, run: () => Promise<void>, path: RegExp) {
  const response = page.waitForResponse((candidate) => path.test(new URL(candidate.url()).pathname))
  await run()
  const received = await response
  expect(received.status()).toBe(200)
  return (await received.json()) as SearchHit[]
}

test.describe('hybrid and Image-to-Image search', () => {
  test('ingested items are searchable by keyword before any background pass', async ({
    ownerApi,
    playwright,
    stack,
  }) => {
    const device = await issueDevice(ownerApi, playwright, stack, `Search device ${uniqueSuffix()}`)
    const word = `tidepool${uniqueSuffix()}`
    const captured = await device.api.post('/api/ingest/webpage', {
      data: {
        tier: 'Stream',
        url: `https://almanac.example.net/${word}`,
        title: `Almanac of the ${word} coast`,
        readableMarkdown: `# Almanac\n\nThe ${word} fills twice a day.`,
      },
    })
    expect(captured.status()).toBe(200)
    const { id, tier, expiresAt } = (await captured.json()) as {
      id: string
      tier: string
      expiresAt: string | null
    }
    expect(tier).toBe('Stream')
    expect(expiresAt).not.toBeNull()

    // No waiting: the keyword index is written with the capture itself.
    const hits = await searchText(ownerApi, word, 'keyword')
    expect(hits.map((hit) => hit.id)).toContain(id)
    await device.api.dispose()
  })

  test('text search ranks uncaptioned images by concept and links image hits to their page', async ({
    page,
    ownerApi,
    playwright,
    stack,
  }) => {
    // The owner uploads the apple from Direct Save; the others go through the same route.
    await page.goto('/save')
    await page.locator('input[type="file"]').setInputFiles({
      name: 'apple.png',
      mimeType: 'image/png',
      buffer: backendFixture('apple.png'),
    })
    const imageSection = page.getByRole('region', { name: 'Save an image' })
    await imageSection.getByRole('button', { name: 'Save Image' }).click()
    const opened = imageSection.getByRole('link', { name: 'Open the saved item' })
    await expect(opened).toBeVisible()
    const appleId = (await opened.getAttribute('href'))!.split('/').at(-1)!
    const appleAsset = await assetOf(ownerApi, appleId)

    // The car and the catalogue arrive as passive Stream captures, which are never sent to the
    // AI providers, so only the local CPU pass can make them findable.
    const device = await issueDevice(ownerApi, playwright, stack, `Search device ${uniqueSuffix()}`)
    const streamImage = async (name: 'car.png' | 'catalogue.png') => {
      const response = await device.api.post('/api/ingest/image', {
        data: {
          tier: 'Stream',
          bytes: backendFixture(name).toString('base64'),
          url: `https://gallery.example.net/${uniqueSuffix()}/${name}`,
        },
      })
      expect(response.status()).toBe(200)
      return (await response.json()) as { id: string; tier: string }
    }
    const car = await streamImage('car.png')
    const catalogue = await streamImage('catalogue.png')
    expect([car.tier, catalogue.tier]).toEqual(['Stream', 'Stream'])
    const carAsset = await assetOf(ownerApi, car.id)
    const catalogueId = catalogue.id

    // The local CPU pass reads the catalogue's text into keyword search...
    await eventually(
      () => searchText(ownerApi, 'summer catalogue', 'keyword'),
      (hits) => hits.some((hit) => hit.id === catalogueId),
      { timeoutMs: 120_000, message: 'OCR text never became searchable.' },
    )
    // ...and embeds every image, so a description finds the matching picture among the Stream
    // captures, none of which a provider has described.
    await eventually(
      () => searchText(ownerApi, carQuery),
      (hits) => firstImageAsset(hits, 'Stream') === carAsset,
      { timeoutMs: 120_000, message: 'The car never ranked first for its description.' },
    )

    // A Stream image captured on a page, linked to that page by its canonical URL.
    const suffix = uniqueSuffix()
    const pageUrl = `https://orchard.example.net/notes-${suffix}`
    const webpage = await device.api.post('/api/ingest/webpage', {
      data: {
        tier: 'Stream',
        url: pageUrl,
        title: `Orchard field notes ${suffix}`,
        readableMarkdown: 'Notes from the apple orchard, with a photo of the far field.',
      },
    })
    expect(webpage.status()).toBe(200)
    const pageId = ((await webpage.json()) as { id: string }).id
    const fieldPhoto = syntheticPhoto(
      320,
      240,
      Number.parseInt(suffix.slice(0, 2), 16),
      Number.parseInt(suffix, 16),
    )
    const image = await device.api.post('/api/ingest/image', {
      data: {
        tier: 'Stream',
        bytes: fieldPhoto.toString('base64'),
        url: `https://orchard.example.net/media/field-${suffix}.png`,
        sourcePageUrl: pageUrl,
      },
    })
    expect(image.status()).toBe(200)
    await device.api.dispose()

    // The concept alone ranks the apple first among images, with no caption or keyword. If local
    // enrichment was still encoding fieldPhoto at the instant of the call, wait for the slot.
    await eventually(
      () => searchText(ownerApi, appleQuery),
      (hits) => firstImageAsset(hits) === appleAsset,
      {
        timeoutMs: 10_000,
        intervalMs: 250,
        message: 'The apple never ranked first for its query.',
      },
    )

    // From the search bar, one query fuses the page's keywords with the images' visual ranks.
    await page.goto('/?layout=editorial')
    const box = page.getByRole('searchbox', { name: 'Search your library' })
    await box.fill('apple orchard')
    const textHits = await searchFromBar(page, () => box.press('Enter'), /^\/api\/search$/)
    expect(textHits.map((hit) => hit.id)).toContain(pageId)
    expect(firstImageAsset(textHits)).toBe(appleAsset)
    const results = page.getByRole('list', { name: 'Search results' })
    await expect(
      page.getByRole('heading', { level: 2, name: 'Results for “apple orchard”' }),
    ).toBeVisible()
    await expect(results.getByRole('heading', { level: 3 })).toHaveCount(textHits.length)
    await expect(results).toContainText(`Orchard field notes ${suffix}`)

    // Pasting the page's photo finds it exactly, with a jump to the page it was seen on.
    const imageHits = await searchFromBar(
      page,
      () => pasteImage(box, fieldPhoto, 'image/png'),
      /^\/api\/search\/image$/,
    )
    // The page itself matches through its linked photo, and so does the photo's own item.
    expect(imageHits.slice(0, 2)).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ id: pageId, matchKind: 'Exact' }),
        expect.objectContaining({ kind: 'Image', matchKind: 'Exact', sourcePageId: pageId }),
      ]),
    )
    await expect(
      page.getByRole('heading', { level: 2, name: 'Matches for your image' }),
    ).toBeVisible()
    const photoResult = results
      .getByRole('listitem')
      .filter({ has: page.getByRole('link', { name: /Source page/ }) })
      .first()
    await expect(photoResult).toContainText('Exact match')
    await photoResult.getByRole('link', { name: /Source page/ }).click()
    await expect(page).toHaveURL(`/items/${pageId}`)
    await expect(
      page.getByRole('heading', { level: 1, name: `Orchard field notes ${suffix}` }),
    ).toBeVisible()
  })

  test('pasted, recompressed and stored images find exact, near-duplicate and similar items', async ({
    page,
    ownerApi,
  }) => {
    const apple = backendFixture('apple.png')
    const appleId = (await saveImageToVault(ownerApi, apple)).id
    const appleAsset = await assetOf(ownerApi, appleId)
    const libraryBefore = (await listItems(ownerApi)).length

    await page.goto('/?tier=Vault&media=Images')
    const box = page.getByRole('searchbox', { name: 'Search your library' })
    const results = page.getByRole('list', { name: 'Search results' })

    const exact = await searchFromBar(
      page,
      () => pasteImage(box, apple, 'image/png'),
      /^\/api\/search\/image$/,
    )
    expect(exact[0]).toMatchObject({ matchKind: 'Exact', preview: { assetId: appleAsset } })
    await expect(results.getByRole('listitem').first()).toContainText('Exact match')

    // A recompressed copy has new bytes but nearly the same perceptual hash, so it ranks the
    // original ahead of merely similar pictures.
    const recompressed = await reencodePngAsJpeg(page, apple, 0.7)
    const near = await searchFromBar(
      page,
      () => pasteImage(box, recompressed, 'image/jpeg'),
      /^\/api\/search\/image$/,
    )
    expect(near[0]).toMatchObject({ matchKind: 'NearDuplicate', preview: { assetId: appleAsset } })
    const kinds = near.map((hit) => hit.matchKind)
    expect(kinds.lastIndexOf('NearDuplicate')).toBeLessThan(
      kinds.includes('Visual') ? kinds.indexOf('Visual') : Number.POSITIVE_INFINITY,
    )
    await expect(results.getByRole('listitem').first()).toContainText('Near duplicate')

    // Search uploads are never saved.
    expect((await listItems(ownerApi)).length).toBe(libraryBefore)

    // Find Similar on a stored image respects the active Vault and Images filters.
    await page.getByRole('button', { name: 'Clear Search' }).click()
    const items = page.getByRole('list', { name: 'Items' })
    const similar = await searchFromBar(
      page,
      () =>
        items
          .getByRole('button', { name: /^Find Similar to / })
          .first()
          .click(),
      /^\/api\/items\/[0-9a-f-]{36}\/similar$/,
    )
    await expect(page.getByRole('heading', { level: 2, name: /^Similar to / })).toBeFocused()
    expect(similar.length).toBeGreaterThan(0)
    for (const hit of similar) {
      expect(hit).toMatchObject({ tier: 'Vault', kind: 'Image' })
    }
  })

  test('tier filters and both layouts show only the chosen tier with session-loaded thumbnails', async ({
    page,
    ownerApi,
    playwright,
    stack,
  }) => {
    await saveImageToVault(ownerApi, backendFixture('car.png'))
    const vault = await listItems(ownerApi, { tier: 'Vault' })
    const stream = await listItems(ownerApi, { tier: 'Stream' })
    expect(vault.length).toBeGreaterThan(0)

    await page.goto('/')
    await page.getByRole('button', { name: 'Vault', exact: true }).click()
    await expect(page).toHaveURL('/?tier=Vault')
    const items = page.getByRole('list', { name: 'Items' })
    await expect(items.getByRole('listitem')).toHaveCount(Math.min(vault.length, 40))
    // Thumbnails load with the session cookie alone...
    const thumbnail = items.getByRole('img').first()
    await expect
      .poll(() => thumbnail.evaluate((image: HTMLImageElement) => image.naturalWidth))
      .toBeGreaterThan(0)
    const source = new URL((await thumbnail.getAttribute('src'))!, stack.origin).pathname
    // ...and not without it.
    const anonymous = await anonymousApi(playwright, stack)
    expect((await anonymous.get(source)).status()).toBe(401)
    await anonymous.dispose()

    await page.getByRole('button', { name: 'Editorial' }).click()
    await expect(page).toHaveURL('/?tier=Vault&layout=editorial')
    await expect(items.getByRole('listitem')).toHaveCount(Math.min(vault.length, 40))
    for (const card of await items.getByRole('listitem').all()) {
      await expect(card).toContainText('Vault')
    }

    await page.getByRole('button', { name: 'Stream', exact: true }).click()
    await expect(page).toHaveURL(/tier=Stream/)
    if (stream.length === 0) {
      await expect(items).toHaveCount(0)
    } else {
      await expect(items.getByRole('listitem')).toHaveCount(Math.min(stream.length, 40))
      for (const card of await items.getByRole('listitem').all()) {
        await expect(card).toContainText('Stream')
      }
    }
  })
})
