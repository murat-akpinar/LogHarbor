import type { ComponentPropsWithRef } from 'react'
import { applyEdit, boxText, exactIndex } from '../../lib/lineBreaks'
import { FIELD } from './Input'

const MAX_ROWS = 8

interface FilterInputProps extends Omit<ComponentPropsWithRef<'textarea'>, 'value' | 'onChange' | 'rows'> {
  value: string
  /** The new text, and where the caret stands in it. */
  onEdit: (text: string, caret: number) => void
  onEnter: () => void
}

/**
 * A one-line box for filter text that holds several lines when the text has them. An <input>
 * drops line breaks at the first key pressed, and a filter for a statement then matches nothing.
 */
export function FilterInput({ value, onEdit, onEnter, onKeyDown, className = '', ...rest }: FilterInputProps) {
  const shown = boxText(value)
  return (
    <textarea
      {...rest}
      value={shown}
      rows={Math.min(shown.split('\n').length, MAX_ROWS)}
      wrap="off"
      spellCheck={false}
      onChange={(event) => {
        const { value: edited, selectionStart: caret } = event.target
        const next = applyEdit(value, edited, caret)
        onEdit(next, exactIndex(next, caret))
      }}
      onKeyDown={(event) => {
        onKeyDown?.(event)
        // Shift+Enter starts a line; Enter while composing belongs to the input method
        if (event.defaultPrevented || event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) return
        event.preventDefault()
        onEnter()
      }}
      className={`block resize-none overflow-x-hidden font-mono ${FIELD} ${className}`}
    />
  )
}
