import { randomInt } from 'node:crypto'
import type { APIRequestContext } from '@playwright/test'
import { syntheticPhoto } from './rasters.ts'
import { visionTags } from './stack/fakeServices.ts'
import { hasStoredBlob, runStackSql } from './stackDatabase.ts'
import {
  eventually,
  expect,
  issueDevice,
  readItem,
  searchByImage,
  sha256Hex,
  test,
  uniqueSuffix,
} from './stackTest.ts'

/**
 * A public page no other stack test saves. The query keeps each run's address new to the library;
 * the site answers any query with the same page. The server fetches it on the explicit save, which
 * needs outbound internet access.
 */
function resavedPageUrl(): string {
  return `https://example.net/?resave=${uniqueSuffix()}`
}

/** A capture as the ingest routes answer it. */
interface Captured {
  id: string
  tier: 'Stream' | 'Vault'
  expiresAt: string | null
}

/** Sends one passive capture with a device token and returns the server's answer. */
async function ingest(device: APIRequestContext, route: 'webpage' | 'image', data: object) {
  const response = await device.post(`/api/ingest/${route}`, { data: { tier: 'Stream', ...data } })
  expect(response.status(), await response.text()).toBe(200)
  return (await response.json()) as Captured
}

/** A photo no other capture shares, so its blob belongs to this test alone. */
function uniquePhoto(): Buffer {
  return syntheticPhoto(320, 240, randomInt(256), randomInt(1, 2 ** 32))
}

/** IDs of the items an image search for these bytes returns. */
async function imageSearchIds(api: APIRequestContext, bytes: Buffer): Promise<string[]> {
  return (await searchByImage(api, bytes)).map((hit) => hit.id)
}

test.describe('Stream and Vault lifecycle', () => {
  test('explicitly saving a URL or image already in Stream upgrades the same item to Vault', async ({
    ownerApi,
    playwright,
    stack,
  }) => {
    const resavedPage = resavedPageUrl()
    const device = await issueDevice(ownerApi, playwright, stack, `Lifecycle ${uniqueSuffix()}`)
    const streamPage = await ingest(device.api, 'webpage', {
      url: resavedPage,
      title: 'Example Domain',
      readableMarkdown: 'A passive copy of the example page.',
    })
    expect(streamPage).toMatchObject({ tier: 'Stream', expiresAt: expect.any(String) })
    const photo = uniquePhoto()
    const imageContext = {
      bytes: photo.toString('base64'),
      url: `https://example.net/media/${uniqueSuffix()}.png`,
      sourcePageUrl: resavedPage,
    }
    const streamImage = await ingest(device.api, 'image', imageContext)
    expect(streamImage.tier).toBe('Stream')

    // Saving the same URL keeps the item and adds the Vault snapshot it was missing.
    const pageSave = await ownerApi.post('/api/library/save/url', { data: { url: resavedPage } })
    expect(pageSave.status(), await pageSave.text()).toBe(200)
    expect(await pageSave.json()).toMatchObject({
      id: streamPage.id,
      tier: 'Vault',
      expiresAt: null,
    })
    const page = await eventually(
      () => readItem(ownerApi, streamPage.id),
      (item) => item?.hasHtmlSnapshot === true,
      { message: 'The re-saved page never received its HTML snapshot.' },
    )
    expect(page).toMatchObject({ tier: 'Vault', expiresAt: null })

    // Saving the same image from the same page, as the extension's Save Image to Vault does,
    // upgrades it the same way and queues its deep pass.
    const imageSave = await device.api.post('/api/ingest/image', {
      data: { ...imageContext, tier: 'Vault' },
    })
    expect(imageSave.status()).toBe(200)
    expect(await imageSave.json()).toMatchObject({
      id: streamImage.id,
      tier: 'Vault',
      expiresAt: null,
    })
    await device.api.dispose()
    const image = await eventually(
      () => readItem(ownerApi, streamImage.id),
      (item) => item!.tags.some((tag) => tag.source === 'ai'),
      { timeoutMs: 90_000, message: 'The re-saved image never received AI tags.' },
    )
    expect(image).toMatchObject({ tier: 'Vault', expiresAt: null })
    expect(image!.tags.map((tag) => tag.name).sort()).toEqual([...visionTags].sort())
  })

  test('the reaper deletes expired Stream items and unshared blobs but keeps assets Vault still uses', async ({
    ownerApi,
    playwright,
    stack,
  }) => {
    test.setTimeout(240_000)
    const device = await issueDevice(ownerApi, playwright, stack, `Reaper ${uniqueSuffix()}`)
    const suffix = uniqueSuffix()
    const pageUrl = `https://reaper.example.net/notes-${suffix}`
    const shared = uniquePhoto()
    const unshared = uniquePhoto()
    const page = await ingest(device.api, 'webpage', {
      url: pageUrl,
      title: `Reaper notes ${suffix}`,
      readableMarkdown: 'A page whose photo the owner keeps.',
    })
    // The photo is captured on the page, so the page links its asset.
    const kept = await ingest(device.api, 'image', {
      bytes: shared.toString('base64'),
      url: `https://reaper.example.net/media/kept-${suffix}.png`,
      sourcePageUrl: pageUrl,
    })
    const dropped = await ingest(device.api, 'image', {
      bytes: unshared.toString('base64'),
      url: `https://reaper.example.net/media/dropped-${suffix}.png`,
    })
    await device.api.dispose()
    expect(await imageSearchIds(ownerApi, shared)).toEqual(
      expect.arrayContaining([page.id, kept.id]),
    )
    const droppedAsset = (await readItem(ownerApi, dropped.id))!.preview!.assetId
    const keptAsset = (await readItem(ownerApi, kept.id))!.preview!.assetId

    // The owner keeps the photo; the page and the other photo stay in Stream.
    const promote = await ownerApi.put(`/api/library/items/${kept.id}/promote`)
    expect(promote.status()).toBe(204)
    expect(hasStoredBlob(sha256Hex(shared))).toBe(true)
    expect(hasStoredBlob(sha256Hex(unshared))).toBe(true)

    // Their TTL runs out: both look captured 31 days ago and expired an hour ago. The reaper
    // sweeps once a minute.
    runStackSql(
      stack,
      `update items set captured_at = now() - interval '31 days', expires_at = now() - interval '1 hour' where id in ('${page.id}', '${dropped.id}')`,
    )
    await eventually(
      async () => [await readItem(ownerApi, page.id), await readItem(ownerApi, dropped.id)],
      (items) => items.every((item) => item === null),
      {
        timeoutMs: 150_000,
        intervalMs: 5_000,
        message: 'The reaper never removed the expired items.',
      },
    )

    // The unshared blob and its thumbnail are gone; the kept photo still has both.
    await eventually(
      async () => hasStoredBlob(sha256Hex(unshared)),
      (present) => !present,
      { timeoutMs: 30_000, message: 'The unshared blob was not removed.' },
    )
    expect((await ownerApi.get(`/api/media/${droppedAsset}/thumbnail`)).status()).toBe(404)
    expect(hasStoredBlob(sha256Hex(shared))).toBe(true)
    expect((await ownerApi.get(`/api/media/${keptAsset}/thumbnail`)).status()).toBe(200)
    expect(await readItem(ownerApi, kept.id)).toMatchObject({ tier: 'Vault', expiresAt: null })
    const remaining = await imageSearchIds(ownerApi, shared)
    expect(remaining).toContain(kept.id)
    expect(remaining).not.toContain(page.id)
  })
})
