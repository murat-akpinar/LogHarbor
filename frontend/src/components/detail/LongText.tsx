import type { ReactNode } from 'react'

// about what fits in the box at the drawer's width; a shorter text needs no box and no tab stop
const LONG_CHARS = 400
const LONG_LINES = 12

/**
 * Event text in full. A long one scrolls in a box of its own instead of pushing what is below it
 * away, and takes a tab stop, because not every browser lets the keyboard into a box without one.
 */
export function LongText({
  text,
  label,
  className = '',
  children,
}: {
  text: string
  /** What the box holds, for a screen reader that lands on it. */
  label: string
  className?: string
  children: ReactNode
}) {
  const isLong = text.length > LONG_CHARS || text.split('\n', LONG_LINES + 1).length > LONG_LINES
  if (!isLong) return <span className={className}>{children}</span>
  return (
    <span
      role="group"
      aria-label={label}
      tabIndex={0}
      className={`block max-h-72 overflow-y-auto rounded focus-visible:ring-2 focus-visible:ring-accent/40 focus-visible:outline-none ${className}`}
    >
      {children}
    </span>
  )
}
