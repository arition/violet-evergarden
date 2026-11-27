import { randomInt } from 'node:crypto'
import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import type { Page } from '@playwright/test'
import { syntheticPhoto } from './rasters.ts'
import { hasStoredBlob, runStackSql } from './stackDatabase.ts'
import { stackStateDirectory } from './stackState.ts'
import { expect, issueDevice, readItem, sha256Hex, test, uniqueSuffix } from './stackTest.ts'

/** A collection as `GET /api/library/collections` lists it. */
interface CollectionSummary {
  id: string
  name: string
  itemCount: number
}

/** Every file in the stack's content-addressed blob store, by path relative to its root. */
function listBlobFiles(): string[] {
  const root = join(stackStateDirectory(), 'blobs')
  return readdirSync(root, { recursive: true, withFileTypes: true })
    .filter((entry) => entry.isFile())
    .map((entry) => join(entry.parentPath, entry.name).slice(root.length + 1))
    .sort()
}

/** Creates a collection through the sidebar's New collection dialog. */
async function createCollectionInSidebar(page: Page, name: string) {
  const sidebar = page.getByRole('navigation', { name: 'Collections and tags' })
  await sidebar.getByRole('button', { name: 'New collection' }).click()
  const dialog = page.getByRole('dialog', { name: 'New collection' })
  await dialog.getByLabel('Collection name').fill(name)
  await dialog.getByRole('button', { name: 'Create Collection' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(sidebar.getByRole('link', { name: new RegExp(name) })).toBeVisible()
}

test.describe('Collections', () => {
  test('an item assigned to two collections appears in each without duplicating its blobs', async ({
    ownerApi,
    page,
    playwright,
    stack,
  }) => {
    const suffix = uniqueSuffix()
    const title = `Buoy chart ${suffix}`
    const photo = syntheticPhoto(320, 240, randomInt(256), randomInt(1, 2 ** 32))
    const device = await issueDevice(ownerApi, playwright, stack, `Collections ${suffix}`)
    const captured = await device.api.post('/api/ingest/image', {
      data: {
        tier: 'Stream',
        bytes: photo.toString('base64'),
        url: `https://charts.example.net/buoy-${suffix}.png`,
        title,
      },
    })
    expect(captured.status(), await captured.text()).toBe(200)
    const { id: itemId } = (await captured.json()) as { id: string }
    await device.api.dispose()
    const assetId = (await readItem(ownerApi, itemId))!.preview!.assetId
    const digest = sha256Hex(photo)
    expect(hasStoredBlob(digest)).toBe(true)
    const blobsBefore = listBlobFiles()
    const linkedAssetsBefore = runStackSql(
      stack,
      `select count(*) from item_assets where item_id = '${itemId}'`,
    )

    // Two collections, created in the sidebar.
    const boardName = `Harbor board ${suffix}`
    const shelfName = `Chart shelf ${suffix}`
    await page.goto('/')
    await createCollectionInSidebar(page, boardName)
    await createCollectionInSidebar(page, shelfName)

    // The item goes into both in one change from its page.
    await page.goto(`/items/${itemId}`)
    const main = page.getByRole('main')
    await expect(main.getByRole('heading', { level: 1, name: title })).toBeVisible()
    await main.getByRole('button', { name: 'Choose Collections' }).click()
    const picker = page.getByRole('dialog', { name: 'Choose collections' })
    await picker.getByRole('checkbox', { name: new RegExp(boardName) }).check()
    await picker.getByRole('checkbox', { name: new RegExp(shelfName) }).check()
    await picker.getByRole('button', { name: 'Save Collections' }).click()
    await expect(picker).toHaveCount(0)
    const memberships = main.getByRole('list', { name: 'Collections' })
    await expect(memberships.getByRole('listitem')).toHaveText([shelfName, boardName])

    // Each collection's filter lists the item.
    await memberships.getByRole('link', { name: boardName }).click()
    const items = page.getByRole('list', { name: 'Items' })
    await expect(page.getByRole('heading', { level: 1, name: boardName })).toBeVisible()
    await expect(items.getByRole('heading', { level: 3 })).toHaveText([new RegExp(title)])
    await page
      .getByRole('navigation', { name: 'Collections and tags' })
      .getByRole('link', { name: new RegExp(shelfName) })
      .click()
    await expect(page.getByRole('heading', { level: 1, name: shelfName })).toBeVisible()
    await expect(items.getByRole('heading', { level: 3 })).toHaveText([new RegExp(title)])

    // The API counts one member in each, and the item names both collections.
    const listed = await ownerApi.get('/api/library/collections')
    expect(listed.status()).toBe(200)
    const collections = ((await listed.json()) as CollectionSummary[]).filter((collection) =>
      collection.name.endsWith(suffix),
    )
    expect(collections.map(({ name, itemCount }) => ({ name, itemCount }))).toEqual([
      { name: shelfName, itemCount: 1 },
      { name: boardName, itemCount: 1 },
    ])
    for (const collection of collections) {
      const listing = await ownerApi.get(`/api/library/items?collection=${collection.id}`)
      expect(
        ((await listing.json()) as { items: { id: string }[] }).items.map((item) => item.id),
      ).toEqual([itemId])
    }
    const item = await readItem(ownerApi, itemId)
    expect(item!.collections.map((collection) => collection.name)).toEqual([shelfName, boardName])
    expect(item!.preview!.assetId).toBe(assetId)

    // Membership rows are all that changed: one asset row holds the bytes, only this item uses
    // it, and the blob store gained no files.
    expect(
      runStackSql(stack, `select count(*) from collection_items where item_id = '${itemId}'`),
    ).toBe('2')
    expect(runStackSql(stack, `select count(*) from assets where sha256 = '${digest}'`)).toBe('1')
    expect(
      runStackSql(stack, `select count(*) from items where primary_asset_id = '${assetId}'`),
    ).toBe('1')
    expect(runStackSql(stack, `select count(*) from item_assets where item_id = '${itemId}'`)).toBe(
      linkedAssetsBefore,
    )
    const blobsAfter = listBlobFiles()
    expect(blobsAfter.filter((file) => !blobsBefore.includes(file))).toEqual([])
    expect(blobsAfter.filter((file) => file.endsWith(digest))).toHaveLength(1)
  })
})
