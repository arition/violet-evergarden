import { backendFixture, reencodePngAsJpeg } from './rasters.ts'
import {
  anonymousApi,
  expect,
  listItems,
  readItem,
  saveImageToVault,
  searchByImage,
  searchText,
  test,
  uniqueSuffix,
} from './stackTest.ts'
import { TelegramFake, buttonUrl, buttonsOf } from './telegramFake.ts'
import type { BotReply } from './telegramFake.ts'

/** A public page the server fetches when the owner sends its link. See vault-snapshots. */
const sharedPage = 'https://example.com/'

/** Finds the library items an exact image search returns for these bytes. */
async function exactImageHits(api: Parameters<typeof readItem>[0], bytes: Buffer, type: string) {
  return (await searchByImage(api, bytes, type)).filter((hit) => hit.matchKind === 'Exact')
}

/** Item ID inside a signed snapshot link such as `/api/snapshots/{id}/raw?...`. */
function snapshotItemId(url: string | undefined): string {
  const match = /\/api\/snapshots\/([0-9a-f-]{36})\/raw\?/.exec(url ?? '')
  expect(match, `Not a snapshot link: ${url}`).not.toBeNull()
  return match![1]!
}

/** Labels of the action buttons on a reply. */
function labels(reply: BotReply): string[] {
  return buttonsOf(reply.message).map((button) => button.text)
}

test.describe('Telegram bot', () => {
  test('ignores other users and serves only the configured owner', async ({
    playwright,
    stack,
    ownerApi,
  }) => {
    const telegram = await TelegramFake.open(playwright, stack)
    const before = await telegram.lastSeq()
    const libraryBefore = (await listItems(ownerApi)).map((item) => item.id)
    const intruderUrl = `https://example.net/?intruder=${uniqueSuffix()}`
    const photo = await telegram.uploadFile(backendFixture('car.png'), 'png')

    await telegram.sendMessage({ text: intruderUrl }, stack.telegramIntruderId)
    await telegram.sendMessage({ text: '/search Example Domain' }, stack.telegramIntruderId)
    await telegram.sendMessage(
      {
        photo: [
          {
            file_id: photo.fileId,
            file_unique_id: photo.fileUniqueId,
            width: 224,
            height: 224,
            file_size: photo.size,
          },
        ],
        caption: '/similar',
      },
      stack.telegramIntruderId,
    )
    // The owner's message queues behind the others, so its reply means they were all handled.
    const ownerSearch = await telegram.sendMessage({ text: '/search Example Domain' })
    await telegram.waitForReplies(before, ownerSearch.message_id)
    await telegram.waitUntilDelivered()

    // Every reply went to the owner's search; the stranger got no answer at all.
    const calls = await telegram.calls(before)
    expect(calls.length).toBeGreaterThan(0)
    for (const call of calls) {
      expect(call.method).toBe('sendMessage')
      expect(Number(call.body.chat_id)).toBe(stack.telegramOwnerId)
      expect(call.body.reply_parameters).toMatchObject({ message_id: ownerSearch.message_id })
    }
    // Nothing the stranger sent was fetched or saved.
    expect(calls.some((call) => call.method === 'getFile')).toBe(false)
    expect((await listItems(ownerApi)).map((item) => item.id)).toEqual(libraryBefore)
    await telegram.dispose()
  })

  test('saves an original document, a compressed photo and a link to Vault with actions', async ({
    page,
    playwright,
    stack,
    ownerApi,
  }) => {
    const telegram = await TelegramFake.open(playwright, stack)
    const before = await telegram.lastSeq()

    // An uncompressed image document keeps its exact bytes.
    const original = backendFixture('catalogue.png')
    const document = await telegram.uploadFile(original, 'png')
    const sentDocument = await telegram.sendMessage({
      document: {
        file_id: document.fileId,
        file_unique_id: document.fileUniqueId,
        file_name: 'catalogue.png',
        mime_type: 'image/png',
        file_size: document.size,
      },
    })
    const [documentReply] = await telegram.waitForReplies(before, sentDocument.message_id)
    expect(documentReply!.message.text).toBe('Saved to Vault.')
    expect(labels(documentReply!)).toEqual(['View Image', 'Find Similar', 'Add Tag', 'Delete'])
    // Other tests also store these bytes, for example as a Stream capture with a page address.
    const documentHits = await exactImageHits(ownerApi, original, 'image/png')
    expect(documentHits).toContainEqual(expect.objectContaining({ kind: 'Image', tier: 'Vault' }))
    // The signed image link opens without a session.
    const anonymous = await anonymousApi(playwright, stack)
    const imageLink = await anonymous.get(buttonUrl(documentReply!.message, 'View Image')!)
    expect(imageLink.status()).toBe(200)
    expect(Buffer.from(await imageLink.body()).equals(original)).toBe(true)

    // A compressed photo uses the largest size Telegram offers.
    const jpeg = await reencodePngAsJpeg(page, backendFixture('car.png'))
    const large = await telegram.uploadFile(jpeg, 'jpg')
    const sentPhoto = await telegram.sendMessage({
      photo: [
        {
          file_id: 'missing-thumbnail',
          file_unique_id: 'thumb',
          width: 90,
          height: 90,
          file_size: 10,
        },
        {
          file_id: large.fileId,
          file_unique_id: large.fileUniqueId,
          width: 224,
          height: 224,
          file_size: large.size,
        },
      ],
    })
    const [photoReply] = await telegram.waitForReplies(before, sentPhoto.message_id)
    expect(photoReply!.message.text).toBe('Saved to Vault.')
    expect((await exactImageHits(ownerApi, jpeg, 'image/jpeg')).length).toBeGreaterThan(0)

    // A link inside a forwarded post is fetched by the server and archived.
    const text = `Forwarded: read ${sharedPage} later`
    const sentLink = await telegram.sendMessage({
      text,
      entities: [{ type: 'url', offset: text.indexOf(sharedPage), length: sharedPage.length }],
      forward_origin: { type: 'hidden_user', sender_user_name: 'Someone', date: 1 },
    })
    const [linkReply] = await telegram.waitForReplies(before, sentLink.message_id)
    expect(linkReply!.message.text).toBe('Saved to Vault.')
    expect(labels(linkReply!)).toEqual(['Open Original', 'View Snapshot', 'Add Tag', 'Delete'])
    expect(buttonUrl(linkReply!.message, 'Open Original')).toBe(sharedPage)
    const pageId = snapshotItemId(buttonUrl(linkReply!.message, 'View Snapshot'))
    const saved = await readItem(ownerApi, pageId)
    expect(saved).toMatchObject({ kind: 'Webpage', tier: 'Vault', hasHtmlSnapshot: true })
    expect(saved!.readableMarkdown).toContain('domain')
    const snapshot = await anonymous.get(buttonUrl(linkReply!.message, 'View Snapshot')!)
    expect(snapshot.status()).toBe(200)
    expect(snapshot.headers()['content-security-policy']).toMatch(/(^|;)\s*sandbox/)
    await anonymous.dispose()
    await telegram.dispose()
  })

  test('recalls with /search and /similar and runs inline actions', async ({
    page,
    playwright,
    stack,
    ownerApi,
  }) => {
    const telegram = await TelegramFake.open(playwright, stack)
    const before = await telegram.lastSeq()
    // Make sure the recalled items exist regardless of test order.
    const apple = backendFixture('apple.png')
    await saveImageToVault(ownerApi, apple)
    const ownerSave = await telegram.sendMessage({ text: sharedPage })
    await telegram.waitForReplies(before, ownerSave.message_id)

    // Text recall returns ranked webpages with signed snapshot links. Other tests save more
    // pages titled Example Domain, so pick the one sent above by its original address.
    const search = await telegram.sendMessage({ text: '/search Example Domain' })
    const searchReplies = await telegram.waitForReplies(before, search.message_id)
    await telegram.waitUntilDelivered()
    const pageResult = (await telegram.replies(before)).find(
      (reply) =>
        reply.replyTo === search.message_id &&
        /^\d\. Example Domain\nWebpage · Vault$/.test(reply.message.text) &&
        buttonUrl(reply.message, 'Open Original') === sharedPage,
    )
    expect(
      pageResult,
      JSON.stringify(searchReplies.map((reply) => reply.message.text)),
    ).toBeTruthy()
    expect(labels(pageResult!)).toEqual(['Open Original', 'View Snapshot', 'Add Tag', 'Delete'])
    const anonymous = await anonymousApi(playwright, stack)
    const snapshot = await anonymous.get(buttonUrl(pageResult!.message, 'View Snapshot')!)
    expect(snapshot.status()).toBe(200)
    expect(await snapshot.text()).toContain('Example Domain')
    await anonymous.dispose()

    // A photo captioned /similar searches without saving the photo.
    const libraryBefore = (await listItems(ownerApi)).length
    const query = await telegram.uploadFile(await reencodePngAsJpeg(page, apple), 'jpg')
    const photoMessage = {
      file_id: query.fileId,
      file_unique_id: query.fileUniqueId,
      width: 224,
      height: 224,
      file_size: query.size,
    }
    const similar = await telegram.sendMessage({ photo: [photoMessage], caption: '/similar' })
    const [firstSimilar] = await telegram.waitForReplies(before, similar.message_id)
    expect(firstSimilar!.message.text).toMatch(/^1\. .+\nImage · (Vault|Stream)$/)
    expect(labels(firstSimilar!)).toContain('Find Similar')
    expect((await listItems(ownerApi)).length).toBe(libraryBefore)

    // Replying /similar to an earlier photo in the chat does the same.
    const earlierPhoto = await telegram.sendMessage({ photo: [photoMessage], caption: 'for later' })
    await telegram.waitForReplies(before, earlierPhoto.message_id)
    const reply = await telegram.sendMessage({ text: '/similar', reply_to_message: earlierPhoto })
    const [replySimilar] = await telegram.waitForReplies(before, reply.message_id)
    expect(replySimilar!.message.text).toMatch(/^1\. .+\nImage · /)

    // Find Similar on a result searches from that stored image.
    const afterReply = await telegram.lastSeq()
    await telegram.tap(firstSimilar!.message, 'Find Similar')
    const tapped = await telegram.waitForReplies(afterReply, firstSimilar!.message.message_id)
    expect(tapped[0]!.message.text).toMatch(/^1\. .+\nImage · /)
    const answered = (await telegram.calls(afterReply)).filter(
      (call) => call.method === 'answerCallbackQuery',
    )
    expect(answered.length).toBeGreaterThan(0)

    // Add Tag asks for a reply and stores it as a manual tag on that result's item.
    const target = firstSimilar!.message
    const beforeTag = await telegram.lastSeq()
    await telegram.tap(target, 'Add Tag')
    const [prompt] = await telegram.waitForReplies(beforeTag, target.message_id)
    expect(prompt!.message.text).toMatch(/^Reply with one tag for: /)
    const tag = `telegram${uniqueSuffix()}`
    const tagReply = await telegram.sendMessage({ text: tag, reply_to_message: prompt!.message })
    const [added] = await telegram.waitForReplies(beforeTag, tagReply.message_id)
    expect(added!.message.text).toBe('Tag added.')
    const [tagged] = await searchText(ownerApi, tag, 'keyword')
    const taggedItem = await readItem(ownerApi, tagged!.id)
    expect(taggedItem!.tags).toContainEqual(
      expect.objectContaining({ name: tag, source: 'manual' }),
    )

    // Delete on the same result asks for confirmation, then removes only that item.
    const beforeDelete = await telegram.lastSeq()
    await telegram.tap(target, 'Delete')
    const [confirm] = await telegram.waitForReplies(beforeDelete, target.message_id)
    expect(confirm!.message.text).toMatch(/^Permanently delete this item\?/)
    expect(await readItem(ownerApi, tagged!.id)).not.toBeNull()
    await telegram.tap(confirm!.message, 'Confirm Delete')
    const [deleted] = await telegram.waitForReplies(beforeDelete, confirm!.message.message_id)
    expect(deleted!.message.text).toBe('Item deleted.')
    expect(await readItem(ownerApi, tagged!.id)).toBeNull()
    await telegram.dispose()
  })
})
