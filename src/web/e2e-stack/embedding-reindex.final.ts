import { backendFixture } from './rasters.ts'
import { runStackSql } from './stackDatabase.ts'
import { eventually, expect, searchByImage, searchText, test } from './stackTest.ts'

/** Text embeddings per model, as `model_id|items` rows. */
function embeddedItemsByModel(stack: Parameters<typeof runStackSql>[0]): Map<string, number> {
  const rows = runStackSql(
    stack,
    'select model_id, count(distinct item_id) from text_embeddings group by model_id',
  )
  return new Map(
    rows
      .split('\n')
      .filter((row) => row.length > 0)
      .map((row) => {
        const [model, items] = row.split('|')
        return [model!, Number(items)]
      }),
  )
}

/**
 * Switches the text embedding model in Settings after the other stack tests have filled Vault,
 * and checks that Vault text is embedded again under the new model while keyword and visual
 * search keep working. It runs in the `final` project because it changes deployment-wide state.
 */
test('changing the embedding model re-embeds Vault text without breaking other search', async ({
  page,
  ownerApi,
  stack,
}) => {
  test.setTimeout(240_000)
  const before = embeddedItemsByModel(stack)
  expect(before.size).toBe(1)
  const [[oldModel, embeddedItems]] = [...before] as [[string, number]]
  expect(embeddedItems).toBeGreaterThan(0)

  await page.goto('/settings')
  const form = page.getByRole('form', { name: 'AI enrichment' })
  await form
    .getByRole('group', { name: 'Text embeddings' })
    .getByLabel('Model name')
    .fill('e2e-embeddings-v2')
  await form.getByRole('button', { name: 'Save AI Providers' }).click()
  await expect(form.getByRole('status')).toHaveText('AI provider settings saved.')

  // The re-index runs in the background and writes rows under a new model ID.
  const after = await eventually(
    async () => embeddedItemsByModel(stack),
    (models) => [...models].some(([model, items]) => model !== oldModel && items >= embeddedItems),
    { timeoutMs: 180_000, intervalMs: 3_000, message: 'Vault text was not embedded again.' },
  )
  expect([...after.keys()].filter((model) => model !== oldModel)).toHaveLength(1)

  // Keyword search and the local visual vectors are untouched.
  expect(await searchText(ownerApi, 'vellum lantern', 'keyword')).not.toHaveLength(0)
  const [first] = await searchByImage(ownerApi, backendFixture('car.png'))
  expect(first).toMatchObject({ kind: 'Image', matchKind: 'Exact' })
  expect(await searchText(ownerApi, 'a blue car with black wheels')).not.toHaveLength(0)
})
