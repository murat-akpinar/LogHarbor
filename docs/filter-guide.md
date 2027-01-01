# Filter Guide

*[Türkçe](filter-guide_TR.md)*

What to type in the filter box on the Events page, by what you want to find.
Every example can be copied as it is; `Service`, `StatusCode`, `UserId` and the other names
stand for whatever your own application sends. Click any event to see the names it carries.

The exact rules are in [query-language.md](query-language.md).

## Start here

Press `/`, type, press Enter.

| You type | You get |
|---|---|
| `timeout` | events with the word "timeout" in the message or the exception |
| `StatusCode >= 500` | events whose `StatusCode` is 500 or more |

Each Enter adds a chip, and an event has to match all of them. Click a chip to change it, ✕ to
remove it. If you would rather not type, **+ Add filter** builds the same chips by clicking.

The period comes from the time range picker, top right, not from the filter. If you find nothing,
look there first.

## Recipes

### Errors

| I want | Filter |
|---|---|
| Errors only | `@Level = 'Error'` |
| Errors and fatals | `@Level = 'Error' or @Level = 'Fatal'` |
| Everything with an exception | `@Exception <> null` |
| One exception type | `@Exception contains 'TimeoutException'` |
| Errors of one service | `@Level = 'Error' and Service = 'shop-api'` |

The levels are `Verbose`, `Debug`, `Information`, `Warning`, `Error` and `Fatal`, written exactly
like that. The level chips under the box do the same with one click.

### Text

| I want | Filter |
|---|---|
| A phrase, in the message or the exception | `'connection refused'` |
| Two words, anywhere | `'payment' and 'refused'` |
| Part of a word | `@Message contains 'connect'` |

### Requests

| I want | Filter |
|---|---|
| Server errors | `StatusCode >= 500` |
| Client errors | `StatusCode >= 400 and StatusCode < 500` |
| Slower than half a second | `Elapsed > 500` |
| Paths that begin with /api/ | `RequestPath like '/api/%'` |
| Everything but health checks | `not RequestPath like '/health%' or not Has(RequestPath)` |
| One request, across services | `@TraceId = '0af7651916cd43dd8448eb211c80319c'` |

`%` stands for any text. `Elapsed` is in whatever unit your application sends, usually
milliseconds.

### One user, one order

| I want | Filter |
|---|---|
| One user | `UserId = 42` |
| Either of two users | `UserId = 42 or UserId = 43` |
| Events that carry an order | `Has(OrderId)` |
| Events that don't | `not Has(OrderId)` |
| A name with an apostrophe | `Name = 'O''Brien'` |

## Combining

`and` is read before `or`, so put parentheses around an `or` that belongs together:

```
(@Level = 'Error' or @Level = 'Fatal') and Service = 'shop-api'
```

Without them it means "every error, and the fatals of shop-api".

Chips cannot show an `or`, so the box then becomes one line of text. **Clear and use filters**
brings the chips back.

## When it finds nothing, or too much

| What happens | Why | Write instead |
|---|---|---|
| `StatusCode <> 200` leaves out events with no `StatusCode` | a missing value is neither equal nor different; `not` behaves the same | `StatusCode <> 200 or not Has(StatusCode)` |
| `'timeout'` does not find "timeouts" or "TimeoutException" | text in quotes is matched by whole words | `@Message contains 'timeout'`, or the same with `@Exception` |
| `UserId = 42` finds nothing | the application sent it as text | `UserId = '42'` |
| `StatusCode >= 500` also brings a 200 | the application sent that one as text, and text counts as more than any number | send numbers as numbers |
| `Service = 'Shop-API'` finds nothing | `=` is strict about upper and lower case; `like` and `contains` are not | `Service like 'shop-api'` |
| `service = 'shop-api'` finds nothing | so are property names | `Service = 'shop-api'` |
| `Level = 'Error'` finds nothing | built-in fields begin with `@` | `@Level = 'Error'` |
| `@Level >= 'Warning'` misses errors | levels are compared as text, in alphabetical order | `@Level = 'Warning' or @Level = 'Error' or @Level = 'Fatal'` |
| `user.id = 5` finds nothing | a dot is part of the name; it does not look inside a nested value | `user contains '"id":5'` (this finds 50 too) |

## When it is refused

The box names the mistake and where it is. The usual ones:

| Not accepted | Write |
|---|---|
| `Service = "shop-api"` | `Service = 'shop-api'` |
| `Service = shop-api` | `Service = 'shop-api'` |
| `Service == 'shop-api'` | `Service = 'shop-api'` |
| `Service != 'shop-api'` | `Service <> 'shop-api'` |
| `UserId = 42 && StatusCode = 500` | `UserId = 42 and StatusCode = 500` |
| `Elapsed > 500ms` | `Elapsed > 500` |

A property whose name has a character other than an English letter, a digit, `_` or `.` (`user-id`,
`şehir`) cannot be filtered by name; search for its value in the message instead.

## Keep it

Save a filter you use often as a signal (Alerts page, **Signals** tab): it becomes a button on the
Events page, and an alert rule can use it. The address of the page holds the filter too, so you can
send the link to a colleague.
