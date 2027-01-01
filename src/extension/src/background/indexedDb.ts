/**
 * Promise helpers for IndexedDB database setup, requests, and serialized transactions in
 * background stores.
 */

/**
 * Opens or upgrades an IndexedDB database and closes the handle if a later extension version
 * requests a schema upgrade.
 */
export async function openDatabase(
  factory: IDBFactory,
  name: string,
  version: number,
  upgrade: (database: IDBDatabase) => void,
): Promise<IDBDatabase> {
  const request = factory.open(name, version)
  request.onupgradeneeded = () => upgrade(request.result)
  const database = await settleRequest(request)
  database.onversionchange = () => database.close()
  return database
}

/** Resolves with an IndexedDB request's result or rejects with its error. */
export function settleRequest<T>(request: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result)
    request.onerror = () => reject(request.error)
  })
}

/** Resolves once a transaction commits, or rejects if it aborts or fails. */
export function completeTransaction(transaction: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    transaction.oncomplete = () => resolve()
    transaction.onabort = () =>
      reject(transaction.error ?? new DOMException('Aborted', 'AbortError'))
    transaction.onerror = () => reject(transaction.error)
  })
}

/**
 * Aborts an active transaction without throwing if it already finished, and silences the
 * resulting rejection on its completion promise.
 */
export async function abortTransaction(
  transaction: IDBTransaction,
  completion: Promise<void>,
): Promise<void> {
  try {
    transaction.abort()
  } catch {
    // The transaction already committed or aborted.
  }
  await completion.catch(() => undefined)
}

/**
 * Runs `work` inside a `readwrite` transaction and resolves once the transaction commits.
 * Aborts the transaction if `work` throws before commit.
 */
export async function runReadWrite<T>(
  database: IDBDatabase,
  storeNames: string | string[],
  work: (transaction: IDBTransaction) => Promise<T> | T,
): Promise<T> {
  const transaction = database.transaction(storeNames, 'readwrite')
  const completion = completeTransaction(transaction)
  try {
    const result = await work(transaction)
    await completion
    return result
  } catch (error) {
    await abortTransaction(transaction, completion)
    throw error
  }
}
