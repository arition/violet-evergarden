/**
 * Counts how long the owner actively views one route of a page and calls back once, when the
 * total reaches the threshold. Time only counts while the page is active (visible and focused);
 * switching away pauses the count and coming back resumes it. A route change starts over.
 */
export class ActiveDwellTimer {
  private readonly thresholdMs: number
  private readonly onReached: () => void
  private readonly now: () => number
  private accumulatedMs = 0
  private activeSince: number | null = null
  private timer: ReturnType<typeof setTimeout> | undefined
  private isFinished = false

  constructor(
    thresholdMs: number,
    onReached: () => void,
    now: () => number = () => performance.now(),
  ) {
    this.thresholdMs = thresholdMs
    this.onReached = onReached
    this.now = now
  }

  /** Starts or pauses counting. Has no effect once the threshold was reached or the timer stopped. */
  setActive(isActive: boolean) {
    if (this.isFinished) {
      return
    }
    if (isActive && this.activeSince === null) {
      this.activeSince = this.now()
      this.schedule()
    } else if (!isActive && this.activeSince !== null) {
      this.accumulatedMs += this.now() - this.activeSince
      this.activeSince = null
      clearTimeout(this.timer)
    }
  }

  /** Forgets the time counted so far, for a new route. The caller sets the activity again. */
  restart() {
    clearTimeout(this.timer)
    this.accumulatedMs = 0
    this.activeSince = null
    this.isFinished = false
  }

  /** Cancels the pending callback for good, until `restart`. */
  stop() {
    clearTimeout(this.timer)
    this.activeSince = null
    this.isFinished = true
  }

  /** Waits for the time still missing. */
  private schedule() {
    clearTimeout(this.timer)
    this.timer = setTimeout(() => this.check(), Math.max(0, this.thresholdMs - this.accumulatedMs))
  }

  /** Calls back if enough active time has passed; timers can fire early, so wait again if not. */
  private check() {
    if (this.activeSince === null) {
      return
    }
    const totalMs = this.accumulatedMs + this.now() - this.activeSince
    if (totalMs < this.thresholdMs) {
      this.schedule()
      return
    }
    this.stop()
    this.onReached()
  }
}
