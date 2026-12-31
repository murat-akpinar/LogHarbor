// Stack-trace formats differ per runtime, so the first matching pattern wins.
// Mirrors the backend's ExceptionLocation (used for the Exceptions page's Source column).
const PATTERNS: RegExp[] = [
  / in (.+?):line (\d+)/, // .NET: "at Ns.Type.Method() in C:\src\File.cs:line 42"
  /File "(.+?)", line (\d+)/, // Python
  /\((.+?):(\d+):\d+\)/, // Node: "at fn (/app/src/x.js:10:15)"
  // the lookbehind changes no match; it stops a retry from every character of one long word
  /(?<!\S)(\S+\.\w{1,10})(?::(\d+)|\((\d+)\))/, // PHP and generic "path/file.ext:38" / "file.php(38)"
]

// The text comes from whoever sends logs, and these patterns take quadratic time in the length of
// a line: one crafted event froze the tab. The backend uses .NET's non-backtracking engine instead,
// which JavaScript lacks. No real stack frame is this long.
export const MAX_LINE_LENGTH = 1000

/** "path:line" from an exception text, or null when no frame carries a file. */
export function exceptionLocation(exception: string): string | null {
  const text = exception.split('\n').filter((line) => line.length <= MAX_LINE_LENGTH).join('\n')
  for (const pattern of PATTERNS) {
    const match = pattern.exec(text)
    if (match) {
      const line = match[2] ?? match[3]
      return line ? `${match[1]}:${line}` : null
    }
  }
  return null
}
