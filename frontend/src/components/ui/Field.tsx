import type { ComponentPropsWithoutRef } from 'react'
import { Input } from './Input'

/** A field label above its input: a placeholder that doubles as the label disappears exactly when
 *  the user needs it. */
export function Field({ label, ...rest }: { label: string } & ComponentPropsWithoutRef<typeof Input>) {
  return (
    <label className="mb-3 block">
      <span className="mb-1.5 block text-xs font-medium text-fg-muted">{label}</span>
      <Input {...rest} className="w-full" />
    </label>
  )
}
