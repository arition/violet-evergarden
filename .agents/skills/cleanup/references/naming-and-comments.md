# Naming & Comment Standards

## Naming Matrix

| Artifact | Target Form | Examples (Bad → Good) |
|---|---|---|
| **Booleans** | Predicate prefix: `is`, `has`, `can`, `should`, `needs` | `flag`, `open`, `valid` → `isModalOpen`, `hasValidToken`, `shouldRetry` |
| **Functions / Methods** | Verb + specific noun matching exact behavior & side effects | `handleData()`, `process()`, `getUser()` (when creating) → `parseInvoiceRows()`, `syncCartItems()`, `findOrCreateUser()` |
| **Pure Calculations** | `compute*`, `calculate*`, `format*`, `parse*`, `build*`, `to*` | `price()`, `dateStr()` → `calculateSubtotal()`, `formatIsoDate()` |
| **Collections** | Plural noun or explicit container suffix (`ById`, `Map`, `Set`, `List`) | `user`, `dataList`, `arr` → `activeUsers`, `usersById`, `seenPaths` |
| **Variables / Constants** | Domain noun with units where relevant | `timeout = 5000`, `max = 10` → `requestTimeoutMs = 5_000`, `maxRetryAttempts = 10` |
| **Classes / Types** | Concrete domain role; avoid `Manager`, `Helper`, `Processor`, `Info`, `Data` | `UserManager`, `OrderData` → `UserAuthenticator`, `OrderSummary` |
| **Files** | Match primary export; follow repo casing (`kebab-case`, `camelCase`, `PascalCase`, `snake_case`) | `utils2.ts`, `misc.py`, `helper.go` → `currency-format.ts`, `retry_policy.py`, `token_store.go` |
| **Directories** | Cohesive domain or clear architectural responsibility; avoid catch-alls (`misc`, `common2`, `new`, `temp`) | `src/helpers/`, `src/stuff/` → `src/billing/`, `src/auth/`, `src/shared/http/` |

## Renaming Rules

1. **Match behavior honestly**:
   - A function named `get*` or `find*` must not mutate state or trigger hidden network writes. If it mutates, name the mutation (`fetchAndCacheUser`, `ensureSession`).
   - Async operations that perform I/O should read like I/O (`fetch*`, `load*`, `save*`, `send*`) if the codebase distinguishes in-memory lookups (`get*`) from I/O.
2. **Eliminate noise words**:
   - Strip `data`, `info`, `item`, `obj`, `val`, `temp`, `res`, `ret` when a domain word exists (`invoice` instead of `invoiceData`, `customer` instead of `customerObj`).
   - Keep standard short scoped names only where idiomatic (`i`/`j` in tight index loops, `err` in Go/catch blocks, `req`/`res` in HTTP handlers, `id`, `url`, `api`, `db`, `ui`).
3. **Unify vocabulary**:
   - Pick **one** term per domain concept across the codebase. Do not mix `user` / `account` / `member` or `fetch` / `retrieve` / `load` for the exact same entity or action.
4. **Update every reference**:
   - When renaming a symbol, update its declaration, all call sites, re-exports, type definitions, test descriptions, docstrings, comments, and configuration references.

## Comment Rules

### Delete Immediately
- **Restating code**: `// increment retry count` above `retryCount += 1`
- **Commented-out code**: Old implementations, debug `console.log` / `print` lines, disabled blocks (git history already preserves them)
- **Changelog / attribution noise**: `// Added by Alice on 2023-04-12`, `// Fixed bug #123` (unless linking to an active external upstream bug workaround)
- **Section dividers in long functions**: `// --- Step 1: validate ---` → extract a `validateOrderInput()` function instead
- **Stale TODOs**: Completed TODOs or vague `// TODO: fix later` with no actionable context

### Rewrite & Keep
- **Stale docstrings / JSDoc**: Update parameter names, return descriptions, thrown errors, and examples after refactoring
- **"Why" explanations**: Non-obvious business rules, regulatory requirements, protocol quirks, browser/OS/SDK workarounds, or deliberate performance trade-offs
- **Invariants & constraints**: Ordering requirements, concurrency assumptions, units, bounds, or idempotency guarantees not expressible in the type system
