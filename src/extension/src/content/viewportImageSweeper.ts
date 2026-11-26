import {
  maxWatchedImages,
  minPassiveImageSidePx,
  passiveImageVisibleMs,
  passiveImageVisibleRatio,
} from '@/lib/passiveObservation'

/**
 * Watches the page's `<img>` elements with an `IntersectionObserver` and reports each one that
 * stays at least half in view for `passiveImageVisibleMs` without a break while the page is
 * active, with natural and rendered width and height of at least `minPassiveImageSidePx`.
 *
 * Leaving the viewport or the page becoming inactive cancels the wait, and coming back starts
 * it over. Each image is reported once until `reset`. At most `maxWatchedImages` elements are
 * watched per document, and nothing is read from an image here: the caller decides.
 */
export class ViewportImageSweeper {
  private readonly doc: Document
  private readonly onImageSeen: (image: HTMLImageElement) => void
  private readonly inView = new Set<HTMLImageElement>()
  private readonly timers = new Map<HTMLImageElement, ReturnType<typeof setTimeout>>()
  private watched = new WeakSet<HTMLImageElement>()
  private watchedCount = 0
  private reported = new WeakSet<HTMLImageElement>()
  private intersections: IntersectionObserver | null = null
  private mutations: MutationObserver | null = null
  private abortListeners: AbortController | null = null
  private isActive = false

  constructor(doc: Document, onImageSeen: (image: HTMLImageElement) => void) {
    this.doc = doc
    this.onImageSeen = onImageSeen
  }

  /** Starts watching the images already in the page and any added later, while setting activity. */
  start(isActive: boolean) {
    if (this.intersections !== null) {
      this.setActive(isActive)
      return
    }
    this.isActive = isActive
    this.intersections = new IntersectionObserver((entries) => this.update(entries), {
      threshold: [0, passiveImageVisibleRatio],
    })
    this.mutations = new MutationObserver((records) => {
      for (const record of records) {
        for (const node of record.addedNodes) {
          this.watchWithin(node)
        }
      }
    })
    this.mutations.observe(this.doc.documentElement, { childList: true, subtree: true })
    this.abortListeners = new AbortController()
    // An image that was in view before it finished loading gets its chance once it loads.
    this.doc.addEventListener(
      'load',
      (event) => {
        if (event.target instanceof HTMLImageElement && this.inView.has(event.target)) {
          this.wait(event.target)
        }
      },
      { capture: true, signal: this.abortListeners.signal },
    )
    this.watchWithin(this.doc.documentElement)
  }

  /** Pauses every wait while the page is inactive and resumes them when it is active again. */
  setActive(isActive: boolean) {
    this.isActive = isActive
    if (isActive) {
      for (const image of this.inView) {
        this.wait(image)
      }
    } else {
      this.clearTimers()
    }
  }

  /** Lets every image be reported again, after a route change, and rechecks what is in view. */
  reset() {
    if (this.intersections === null) {
      return
    }
    this.clearTimers()
    this.inView.clear()
    this.reported = new WeakSet()
    // Observing again delivers a fresh entry for every watched image.
    const images = Array.from(this.doc.images).filter((image) => this.watched.has(image))
    for (const image of images) {
      this.intersections.unobserve(image)
      this.intersections.observe(image)
    }
  }

  /** Stops watching and cancels every wait. */
  stop() {
    this.clearTimers()
    this.inView.clear()
    this.intersections?.disconnect()
    this.mutations?.disconnect()
    this.abortListeners?.abort()
    this.intersections = null
    this.mutations = null
    this.abortListeners = null
    this.watched = new WeakSet()
    this.watchedCount = 0
  }

  /** Starts watching every `<img>` at or inside a node, up to the per-document limit. */
  private watchWithin(node: Node) {
    if (!(node instanceof Element)) {
      return
    }
    const images = node instanceof HTMLImageElement ? [node] : node.getElementsByTagName('img')
    for (const image of images) {
      if (this.watchedCount >= maxWatchedImages || this.intersections === null) {
        return
      }
      if (!this.watched.has(image)) {
        this.watched.add(image)
        this.watchedCount += 1
        this.intersections.observe(image)
      }
    }
  }

  /** Tracks which images are at least half in view. */
  private update(entries: IntersectionObserverEntry[]) {
    for (const entry of entries) {
      const image = entry.target as HTMLImageElement
      if (entry.isIntersecting && entry.intersectionRatio >= passiveImageVisibleRatio) {
        this.inView.add(image)
        this.wait(image)
      } else {
        this.inView.delete(image)
        clearTimeout(this.timers.get(image))
        this.timers.delete(image)
      }
    }
  }

  /** Starts the visibility wait for an image in view, unless one is running or it was reported. */
  private wait(image: HTMLImageElement) {
    if (!this.isActive || this.timers.has(image) || this.reported.has(image)) {
      return
    }
    this.timers.set(
      image,
      setTimeout(() => {
        this.timers.delete(image)
        if (this.isActive && this.inView.has(image) && isLargeEnough(image)) {
          this.reported.add(image)
          this.onImageSeen(image)
        }
      }, passiveImageVisibleMs),
    )
  }

  private clearTimers() {
    for (const timer of this.timers.values()) {
      clearTimeout(timer)
    }
    this.timers.clear()
  }
}

/** Whether the image file and its box on screen are both at least the minimum size. */
function isLargeEnough(image: HTMLImageElement): boolean {
  const box = image.getBoundingClientRect()
  return (
    image.naturalWidth >= minPassiveImageSidePx &&
    image.naturalHeight >= minPassiveImageSidePx &&
    box.width >= minPassiveImageSidePx &&
    box.height >= minPassiveImageSidePx
  )
}
