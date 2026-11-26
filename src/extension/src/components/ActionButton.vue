<script setup lang="ts">
/**
 * Native button with the extension's three looks. It defaults to `type="button"` so only a
 * button that asks for `submit` sends its form.
 */
const props = withDefaults(
  defineProps<{
    variant?: 'primary' | 'secondary' | 'danger'
    type?: 'button' | 'submit'
  }>(),
  { variant: 'secondary', type: 'button' },
)

const variantClasses = {
  primary:
    'border-transparent bg-neutral-900 text-white hover:bg-neutral-700 dark:bg-neutral-100 dark:text-neutral-900 dark:hover:bg-neutral-300',
  secondary:
    'border-neutral-300 bg-white text-neutral-900 hover:bg-neutral-100 dark:border-neutral-700 dark:bg-neutral-900 dark:text-neutral-100 dark:hover:bg-neutral-800',
  danger:
    'border-transparent bg-red-50 text-red-700 hover:bg-red-100 dark:bg-red-950 dark:text-red-300 dark:hover:bg-red-900',
}
</script>

<template>
  <button
    :type="props.type"
    class="inline-flex h-9 shrink-0 items-center justify-center rounded-lg border px-3 text-sm font-medium outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 disabled:cursor-not-allowed disabled:opacity-50 motion-safe:transition-colors"
    :class="variantClasses[props.variant]"
  >
    <slot />
  </button>
</template>
