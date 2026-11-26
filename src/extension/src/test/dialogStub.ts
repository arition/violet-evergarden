/**
 * jsdom has `<dialog>` but not `showModal()` or `close()`. This adds the parts the confirmation
 * dialogs rely on: the `open` state, the return value and the `close` event.
 */
export function installDialogMethods() {
  const prototype = HTMLDialogElement.prototype
  if (typeof prototype.showModal === 'function' && typeof prototype.close === 'function') {
    return
  }
  prototype.showModal = function showModal(this: HTMLDialogElement) {
    this.open = true
  }
  prototype.close = function close(this: HTMLDialogElement, returnValue?: string) {
    if (!this.open) {
      return
    }
    if (returnValue !== undefined) {
      this.returnValue = returnValue
    }
    this.open = false
    this.dispatchEvent(new Event('close'))
  }
}
