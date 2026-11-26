import type { Directive } from 'vue'

/**
 * Moves keyboard focus to an element when it mounts. Use it on the first control or heading
 * of a step that replaces another, so focus does not fall back to the page body.
 */
export const vFocusOnMount: Directive<HTMLElement> = {
  mounted(element) {
    element.focus()
  },
}
