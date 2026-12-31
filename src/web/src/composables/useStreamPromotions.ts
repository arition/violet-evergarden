import { onScopeDispose, shallowRef } from 'vue'
import { unreachableMessage } from '@/lib/authApi'
import { promoteToVault } from '@/lib/curationApi'
import { describeOwnerFailure } from '@/lib/ownerSession'

/** Status of a card's in-flight or failed promotion request. */
export interface StreamPromotion {
  /** The request is on its way, so another click does nothing. */
  isPending: boolean
  /** Why the last attempt failed, or an empty string. */
  error: string
}

/**
 * Sends Stream items to Vault and tracks each request by item ID. The state lives above the
 * cards, so it survives a layout switch or a list refresh while a request is running.
 */
export function useStreamPromotions(onSessionEnded: () => void) {
  const promotions = shallowRef<ReadonlyMap<string, StreamPromotion>>(new Map())
  let isStopped = false

  /** Replaces one item's entry, or removes it when `promotion` is `null`. */
  function record(itemId: string, promotion: StreamPromotion | null) {
    const next = new Map(promotions.value)
    if (promotion === null) next.delete(itemId)
    else next.set(itemId, promotion)
    promotions.value = next
  }

  /**
   * Promotes one item and returns whether the server moved it. Returns `false` for a repeated
   * click, a failure, or an answer that arrives after the owner has left the screen.
   */
  async function promote(itemId: string): Promise<boolean> {
    if (promotions.value.get(itemId)?.isPending) return false
    record(itemId, { isPending: true, error: '' })
    let error: string
    try {
      const response = await promoteToVault(itemId)
      if (isStopped) return false
      if (response.status === 204) {
        record(itemId, null)
        return true
      }
      error =
        response.status === 404
          ? 'This item is no longer in the library. It may have expired from Stream.'
          : ((await describeOwnerFailure(response, () => {
              if (!isStopped) onSessionEnded()
            })) ?? '')
    } catch {
      error = unreachableMessage
    }
    if (isStopped) return false
    record(itemId, error ? { isPending: false, error } : null)
    return false
  }

  onScopeDispose(() => {
    isStopped = true
  })

  return { promotions, promote }
}
