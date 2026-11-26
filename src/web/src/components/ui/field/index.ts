import type { VariantProps } from 'class-variance-authority'
import { cva } from 'class-variance-authority'

/** Class-variance-authority preset for `Field` layout orientations. */
export const fieldVariants = cva(
  'group/field flex w-full gap-2 data-[invalid=true]:text-destructive',
  {
    variants: {
      orientation: {
        vertical: 'flex-col *:w-full [&>.sr-only]:w-auto',
        horizontal: 'flex-row items-center *:data-[slot=field-label]:flex-auto',
        responsive:
          'flex-col *:w-full @md/field-group:flex-row @md/field-group:items-center @md/field-group:*:w-auto @md/field-group:*:data-[slot=field-label]:flex-auto [&>.sr-only]:w-auto',
      },
    },
    defaultVariants: {
      orientation: 'vertical',
    },
  },
)

/** Accepted `orientation` prop types derived from `fieldVariants`. */
export type FieldVariants = VariantProps<typeof fieldVariants>

export { default as Field } from './Field.vue'
export { default as FieldDescription } from './FieldDescription.vue'
export { default as FieldGroup } from './FieldGroup.vue'
export { default as FieldLabel } from './FieldLabel.vue'
export { default as FieldSeparator } from './FieldSeparator.vue'
