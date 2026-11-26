import type { InjectionKey } from 'vue'
import type { ToggleVariants } from '@/components/ui/toggle'

export { default as ToggleGroup } from './ToggleGroup.vue'
export { default as ToggleGroupItem } from './ToggleGroupItem.vue'

/** Shared styling options provided from `ToggleGroup` to its `ToggleGroupItem` children. */
export interface ToggleGroupContext {
  variant?: ToggleVariants['variant']
  size?: ToggleVariants['size']
  spacing?: number
}

/** Injection key connecting `ToggleGroup` and `ToggleGroupItem`. */
export const toggleGroupContextKey: InjectionKey<ToggleGroupContext> = Symbol('toggleGroup')
