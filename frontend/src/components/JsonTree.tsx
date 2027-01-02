import { visibleText } from '../lib/visibleText'
import { LongText } from './detail/LongText'

export type Json = string | number | bigint | boolean | null | Json[] | { [key: string]: Json }

/** A name on one line: the sender chooses its length. The rest of the line is for the arrow and the count. */
function Name({ name }: { name: string }) {
  const text = visibleText(name)
  return (
    <span className="inline-block max-w-[calc(100%-5rem)] truncate align-bottom text-fg-muted" title={text}>
      {text}
    </span>
  )
}

/** What the server writes where a property matched the redaction list (backend EventRedactor). */
export const REDACTED = '[redacted]'

function Primitive({ name, value }: { name: string; value: string | number | bigint | boolean | null }) {
  if (value === null) {
    return <span className="text-fg-subtle">null</span>
  }
  if (typeof value === 'string') {
    // not an ordinary string: this one was written by this server, not by the application, and
    // a reader has to be able to tell "the field was empty" from "we refused to keep it"
    return value === REDACTED ? (
      <span className="rounded bg-level-warning/12 px-1 py-0.5 text-level-warning">{REDACTED}</span>
    ) : (
      <LongText text={value} label={visibleText(name)} className="break-all text-fg">
        "{visibleText(value)}"
      </LongText>
    )
  }
  // a whole number keeps every digit it was sent with, so it can be long too
  return (
    <LongText text={String(value)} label={visibleText(name)} className="break-words text-accent">
      {String(value)}
    </LongText>
  )
}

function Entry({ name, value }: { name: string; value: Json }) {
  if (value === null || typeof value !== 'object') {
    return (
      <div className="py-0.5">
        <Name name={name} />
        <span className="text-fg-subtle">: </span>
        <Primitive name={name} value={value} />
      </div>
    )
  }

  const entries = Array.isArray(value)
    ? value.map((item, index) => [String(index), item] as const)
    : Object.entries(value)
  return (
    <details className="py-0.5">
      <summary className="cursor-pointer">
        <Name name={name} />
        <span className="text-fg-subtle">
          {' '}
          {Array.isArray(value) ? `[${entries.length}]` : `{${entries.length}}`}
        </span>
      </summary>
      <div className="ml-2 border-l border-border pl-3">
        {entries.map(([key, child]) => (
          <Entry key={key} name={key} value={child} />
        ))}
      </div>
    </details>
  )
}

/** Syntax-highlighted JSON tree; nested objects/arrays collapse via native details/summary. */
export function JsonTree({ value }: { value: Record<string, Json> }) {
  return (
    <div className="font-mono text-xs">
      {Object.entries(value).map(([key, child]) => (
        <Entry key={key} name={key} value={child} />
      ))}
    </div>
  )
}
