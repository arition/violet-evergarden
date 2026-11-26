<script setup lang="ts">
import { Eye, EyeOff } from '@lucide/vue'
import { shallowRef } from 'vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'

/** Props for a password field with a show/hide toggle. Other attributes reach the `<input>`. */
interface PasswordInputProps {
  id: string
  /** Name of the value for the toggle's label, such as "password" or "setup token". */
  valueName?: string
}

defineOptions({ inheritAttrs: false })
const props = withDefaults(defineProps<PasswordInputProps>(), { valueName: 'password' })
const value = defineModel<string>({ required: true })

const isVisible = shallowRef(false)
</script>

<template>
  <div class="flex items-center gap-2">
    <Input
      :id="props.id"
      v-model="value"
      v-bind="$attrs"
      :type="isVisible ? 'text' : 'password'"
      class="h-10 flex-1"
    />
    <Button
      type="button"
      variant="ghost"
      size="icon-lg"
      :aria-controls="props.id"
      :aria-pressed="isVisible"
      :aria-label="`Show ${props.valueName}`"
      @click="isVisible = !isVisible"
    >
      <EyeOff v-if="isVisible" aria-hidden="true" />
      <Eye v-else aria-hidden="true" />
    </Button>
  </div>
</template>
