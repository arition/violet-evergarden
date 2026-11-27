/**
 * Timing for swapping one step of a form for the next: 200ms on a fast-settling ease-out
 * curve. `MotionConfig reduced-motion="user"` drops the vertical shift and keeps the fade
 * when the OS asks for reduced motion.
 */
export const stepTransition = { duration: 0.2, ease: [0.22, 1, 0.36, 1] } as const

/** Enter and exit states for a step that replaces another in place. */
export const stepMotion = {
  initial: { opacity: 0, y: 6 },
  animate: { opacity: 1, y: 0 },
  exit: { opacity: 0, y: -6 },
} as const

/**
 * Entry for an item that arrives through a live update: a 12px rise and fade over 240ms. Items
 * already on screen when a page loads do not animate. Reduced motion keeps only the fade.
 */
export const arrivalMotion = {
  initial: { opacity: 0, y: 12 },
  animate: { opacity: 1, y: 0 },
  transition: { duration: 0.24, ease: [0.22, 1, 0.36, 1] },
} as const

/** Crossfade between the gallery and editorial layouts: 150ms, opacity only. */
export const layoutSwapMotion = {
  initial: { opacity: 0 },
  animate: { opacity: 1 },
  exit: { opacity: 0 },
  transition: { duration: 0.15, ease: [0.22, 1, 0.36, 1] },
} as const

/**
 * Entry for a chip or list row added after initial render: a fade and a small scale-up over
 * 160ms. Reduced motion keeps only the fade.
 */
export const arrivalChipMotion = {
  initial: { opacity: 0, scale: 0.94 },
  animate: { opacity: 1, scale: 1 },
  transition: { duration: 0.16, ease: [0.22, 1, 0.36, 1] },
} as const
