# Redaction: the values this server refuses to keep

Whatever an application logs, LogHarbor stores verbatim and keeps: a password in a
property bag, an Authorization header a middleware captured, a national id in a
request body. Redaction is the one switch that stops that, and it is **off until
you name something** — the list ships empty.

Why off by default: dropping data at ingest is irreversible, and a server that
quietly deletes fields nobody asked it to delete loses information invisibly and
permanently. Seq does not redact by default either.

--- HOW IT WORKS ---

Settings -> Ingestion -> Redaction holds a list of property names. Every event
arriving on /api/events/raw (CLEF and the Seq envelope) and /v1/logs (OTLP), and
every span arriving on /v1/traces, is rewritten before it is written to the
database, so no stored event or span ever held the value.

Names are matched as **fragments, ignoring case**, against every property name in
the event including nested ones. "token" covers AccessToken, refresh_token and
X-Csrf-Token; that is what makes a short list worth keeping.

Every form of the letter i counts as the same letter: i, I, İ, ı, and the i with a
separate combining dot (U+0307) that a browser makes of İ. "ŞİFRE" covers Şifre, ŞIFRE and
KullanıcıŞifresi, whichever way either side is written, and a name saved before this
rule needs no new save. A letter whose mark is a character of its own (s and U+0327), as some
systems write it, counts as the composed one (ş): the two look the same. Other letters are
compared character by character, ignoring case, whatever the server's locale: "sifre" does not
cover Şifre.

The value is **replaced, not deleted**:

    "Authorization": "[redacted]"

The key survives on purpose. "This request carried no Authorization header" and
"it did, and this server refused to keep it" are different facts, and a missing
key tells the first while meaning the second. The event detail draws the
placeholder in the warning colour and offers no filter action on that row or on
its chip above the list — every redacted value is the same text, so filtering by it
would select the redactions rather than anything about the event.

--- THE MESSAGE, TOO ---

A rendered message is the properties spelled into a sentence. Redacting the bag
and leaving

    Signed in as ada with hunter2

on the row would hide the secret from the property tree and from nowhere else, so
the message is rewritten as well — but only when it holds a redacted value or its
template names one:

  * the event has a message template (@mt, the normal case for Serilog, NLog and
    OTLP): the message is rendered again from the redacted properties. The template's
    own text is cleaned first, and stored that way: an interpolated string sent as a
    template spells the value out in it. A {Name} that names a property is left as
    it is.
  * the event arrived pre-rendered with no template (CLEF @m alone): the value is
    replaced as text.
  * the message or the template is itself a JSON object or array, as an OTLP log body that
    is an object is stored: the names inside it are matched like any property's.
    If one of those names cannot be read (half of a surrogate pair), the whole text is
    replaced, and so is the message if rendering the template again gives no readable JSON.

When a property is repeated, only its last value is stored, and the earlier ones are
taken out of the message as well. The same goes for a resource attribute that a log
record replaces with its own, and for the resource attributes a record is stored
without because its request carried too many copies of them (docs/ingestion-otlp.md).

A value shorter than 3 characters is not scrubbed out of a pre-rendered message.
Two characters cannot be told from ordinary text by substring search, and blanking
every "42" in a sentence damages the line to hide something the property already
shows as redacted. A template token has no such limit: it says where the value
stands, however short it is. The rule does apply to a template's own text ("PIN 42"
sent as the template) and to a token the renderer does not fill, such as a dotted
name ("{user.pin}").

One request has a limit on what this may cost: 50 million steps of searching
(a character compared, a value tried), and 16 million characters of growth. No ordinary request comes near either.
Past the first, or when a replacement would pass the second, a text that may hold a
redacted value is replaced whole by "[redacted]"; a template rendered again keeps the
tokens that no longer fit as {Name}. The event is stored either way, and its other
properties are untouched.

A request that cannot be parsed never reaches redaction, so the error in its 400,
in the server log and in the recorded rejection says what is wrong without quoting
the value.

--- SPANS ---

A span's attributes are matched the same way. Its name and status message have no
template to render again, so a redacted value is replaced in them as text, under the
same 3-character rule. The service column is the resource's service.name, so an entry
matching "service.name" redacts it, as it does on a log.

--- WHAT IT DOES NOT REACH ---

Say this out loud when you turn it on, because a list that reads as "secrets
cannot be here" stops people looking at the places it cannot clean:

  * **Events and spans already stored.** It applies to what arrives from now on. There is no
    retro-active pass, and there will not be one that pretends to be complete —
    archived days are compressed files, and a rewrite that missed them would be
    worse than no rewrite at all.
  * **Free text.** It reads property *names*. A secret pasted into a message
    string that never was a property, or sitting inside an exception stack trace,
    stays. The same goes for a template that is JSON only once its tokens are filled
    ({"password":"hunter2","user":{User}}) when neither it nor its message can be read as
    JSON.
  * **A copy that is written differently.** Text is searched for the exact characters
    of the value; an escaped, URL-encoded or reformatted copy is not found.
  * **A copy in another property.** It is taken out of the message, but a property
    whose name is not on the list keeps its value: a Path of "/x?token=abc123" stays.
  * **A repeated name inside a nested OTLP value.** The last value is the one kept and
    redacted; an earlier one that the sender also wrote into the message stays there.
  * **Anything not on the list.** There is no built-in list. The card offers the
    usual names (password, authorization, cookie, token, secret, api_key,
    credential) as one-click suggestions, and each one is still a deliberate
    click.

--- API ---

    GET /api/settings/redaction    200: { "properties": ["password"], "enabled": true }
    PUT /api/settings/redaction    body { "properties": ["Password", " token "] }

PUT trims, lowercases and deduplicates before saving — the match is
case-insensitive, so two entries differing only in case, or in the form of an i, are
one rule wearing two hats; the first one is kept. Sent in both spellings of a letter and its mark, a
name is kept in both, so that saving a list never masks less. At most 50 names, each at most 64 characters, no
character that cannot be seen and no space other than the ordinary one (400 with a ProblemDetails
otherwise). "pass\u200bword", pasted from a web page with a zero-width space in it, would read as
"password" in the list and not match it, so the answer writes the character out. If a
property's name really has such a character (U+200C in Persian), list the part before or after it:
names match as fragments. An entry saved before
this rule keeps matching what it matched, and has to be removed before the list can be saved again.
An empty list turns redaction off; a body without the list is refused, not taken for an empty one. Reading is open to any session; saving is a
mutation, so it needs the admin role like every other setting.

--- IF YOU NEED MORE THAN THIS ---

Redact at the source. A logging library that never puts the value in the event is
strictly better than a server that removes it on arrival: the value then never
crosses the network either. Serilog has destructuring policies, and OpenTelemetry
has processors. This exists for what those miss, and for the day nobody has time
to redeploy the application.
