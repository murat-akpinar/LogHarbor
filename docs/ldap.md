# Directory sign-in (LDAP / Active Directory)

A domain user signs in with their directory credentials. No account is created in LogHarbor
first, and their group membership decides whether they are an admin or a viewer.

Configured entirely on the **Settings** page — nothing goes in a config file, and no password
is stored anywhere. LogHarbor binds as the user who is signing in, which both proves who they
are and lets it read their own groups back.

## What to put in each field

| Field | Active Directory | OpenLDAP / other |
|---|---|---|
| Server | `dc01.corp.example` | `ldap.example.internal` |
| Second server, Third server | `dc02.corp.example`, or leave blank | same |
| Port | 636 (LDAPS) or 389 (StartTLS) | same |
| Connection | LDAPS or StartTLS | same |
| Base DN | `dc=corp,dc=example` | `dc=example,dc=internal` |
| UPN suffix | `corp.example` | leave blank |
| User DN pattern | leave blank | `uid={0},ou=users,dc=example,dc=internal` |
| Admin group | `logharbor-admin` | same |
| Viewer group | `logharbor-viewer` | same |

**Each server field takes one DNS name, IPv4 or IPv6 address and nothing else.** With LDAPS and StartTLS
that name or address has to be in that server's own certificate. Active Directory certificates usually hold
only the DNS name, so an IP address is refused unless it was added to the certificate.

* A pasted `ldaps://dc01.corp.example:636`, `dc01:636` or `[2001:db8::5]:636` is refused, not tidied
  up: the port and LDAPS or StartTLS have their own fields, and dropping a part could contradict them.
  So are a path, `user@`, a list of servers in one field, a name with non-ASCII letters (type its `xn--` form), and
  short forms of an IPv4 address such as `10.1` or `010.0.0.1`.
* IPv6 goes without brackets. An address with a zone (`fe80::1%eth0`) is refused: libldap cannot take it.
* A name with a final dot is refused: libldap compares the dot with the certificate, which has none.
* This is checked when enabled settings are saved and on every Test, never at sign-in. A value stored
  by an earlier version keeps signing in as it did, but the next save with LDAP on asks for it to be
  corrected. Switching LDAP off is always possible. Note that for a stored `dc01:636` the port in the
  name is the one in use, not the Port field.

### More than one server

One server is enough. A second and a third are for when it is down. They have to be servers of the same
directory: the port, the connection, the Base DN, the groups and the CA certificate hold for all of them.
An empty field is skipped and the gap closed; the same name twice is refused.

They are asked in order, and the next one **only when this one could not be asked**, so before the password
was sent to it: its name does not resolve, the port is closed, it does not answer, TLS fails (also over its
certificate), StartTLS is refused, it refuses the anonymous bind that comes before the password, whatever
the error, or its 16 places are taken.

Once the password was sent, that server's answer is final: a wrong password, no entry found, in no group,
and also a connection that breaks or falls silent from there on. Asking the next one would count one typo
on several servers, and Active Directory could lock the account.

* **Time.** A server with another one behind it gets 3 seconds to be ready for the password, the last one the
  usual 10. Two silent servers therefore cost 6 seconds, and a sign-in ends after at most 16. With one
  server it stays at 10.
* A server that did not answer is asked after the others for the next minute, so that not every sign-in waits
  for it. It is still asked when all the others fail.
* Every server's certificate is checked against its own name. None is asked with less protection.
* The server log names the server that answered, and those that could not be asked with the reason. With one
  server it logs what it always did. The sign-in page shows no difference.

```
warn: LogHarbor.Ldap[0]
      LDAP sign-in for jdoe from 10.0.0.5 answered by dc02.corp.example, because another could not be asked: dc01.corp.example: LDAP error 81: …
```

Adding, changing or removing a server signs nobody out.

**One of UPN suffix or user DN pattern is required.** They are two ways of turning a username
into something to bind as:

* **UPN suffix** is Active Directory's, and needs no knowledge of where the account sits in the
  tree: `jdoe` + `corp.example` binds as `jdoe@corp.example`. The groups are then read from the
  entry with exactly that `userPrincipalName`. Where none is found under the Base DN, the entry
  whose `sAMAccountName` or `uid` is `jdoe` is used only if the directory confirms, through
  `msDS-PrincipalName`, that it is the account that just signed in. Otherwise the sign-in is
  refused with "no entry found": guessing could hand out somebody else's role. Samba does not
  report that attribute (Samba bug 15595), so there every account needs the matching
  `userPrincipalName`.
* **User DN pattern** builds the full DN, with `{0}` replaced by the username. Everything that
  is not AD needs this, because UPN bind is an AD extension that no other directory implements.

If both are filled in, the DN pattern wins.

## The two groups

Create `logharbor-admin` and `logharbor-viewer` in the directory (any name works — the fields
are settings) and put people in them. Then:

* in the admin group → **admin**
* in the viewer group → **viewer**
* in both → **admin**, because the alternative is a role that depends on which one the
  directory happened to list first
* in neither → **refused**

Someone in neither group gets exactly what a wrong password gets: `401`, same body, nothing
else. The real reason goes to the server log — "no such user" and "in none of the LogHarbor
groups" are both answers an attacker would like:

```
warn: LogHarbor.Ldap[0]
      LDAP sign-in refused for jdoe from 10.0.0.5: in none of the configured groups (1 membership(s) found)
warn: LogHarbor.Ldap[0]
      LDAP sign-in refused for jdoe from 10.0.0.5: the directory rejected the credentials
```

That line is where to look when someone says they cannot sign in, and the two reasons above
are the two it distinguishes: the password was wrong, or the password was right and the
groups were not.

It counts the memberships rather than listing them. Which groups a person is in is their
data, and a server log is the wrong place to accumulate it — so when you need the names, use
the test button below, which reports them to the admin who pressed it and writes nothing.

## Press the test button

The card has a username and password box and a **Test** button. It asks the directory the same
question the login page will and shows what came back — the groups it returned and the role
they map to — without creating a session. It tests what is on screen, so it can be pressed
before saving.

Use it. Everything that can be wrong here — a base DN one level too deep, a group named
differently in this domain, a certificate nobody trusts — is invisible until somebody tries to
sign in, and then it is a 401 with no reason attached.

A likely first result is *"the password was accepted, but this account is in neither group"*
together with a list of the groups it did find. Compare those to what you typed in the group
fields; note that they come back as full DNs (`cn=logharbor-admin,ou=groups,dc=…`), and either
the bare name or the whole DN is accepted in the settings.

With several servers, Test looks at **each of them by itself** and shows a result for each, so a broken
spare shows before it is needed. The password goes to the next server only while every one before it
accepted it or could not be asked. After that the others are only connected to, without the password, and
say so: one press of Test counts as at most one wrong attempt. Each server gets 3 seconds to be ready and 8
in all, so a Test of three ends after at most 24 seconds.

## Certificates

Plain `ldap://` puts a domain password on the wire, so the Connection field defaults to LDAPS
and the plain option carries a warning. Prefer StartTLS or LDAPS on any network you do not
already trust end to end.

### Upload the directory's CA certificate

LDAPS and StartTLS need it, whether the directory's certificate comes from an internal CA or a public
one: the image trusts no authority by itself. The connection stays verified, and it works from the next
sign-in without a restart. On the card, under **CA certificate of the directory**:

1. **Choose CA certificate** only picks the file. Press **Test** to try it before storing it.
2. **Upload** stores it and replaces what was stored, after asking if there is anything to replace. **Save directory settings** does not.
3. The card then lists the name, expiry date and SHA-256 fingerprint of each stored certificate.
   Compare the fingerprint with `openssl x509 -in corp-root-ca.pem -noout -fingerprint -sha256`.

**Delete CA certificate** removes all of them, also when the stored one is damaged. An admin session
can do the same through the API (docs/api.md).

* PEM and DER are both accepted (`.pem`, `.crt`, `.cer`), and a PEM may hold the root together
  with its intermediates, up to five certificates. Every one of them becomes trusted, so each has
  to be a CA certificate that is valid today.
* Send the certificate of the **authority**, not the directory's own, and never a file with a
  private key in it: both are refused.
* Only the connection to the directory trusts it. It is stored in the database, so the backup
  carries it.
* The name in each server field still has to be in that server's certificate.
* If the stored certificate is damaged or cannot be handed to libldap (it needs a writable temp
  directory), sign-in is refused and the log says so. It never continues unverified.
* It does not override **Accept an untrusted certificate**: a server started with that on verifies
  nothing. Turn it off and restart once. Until then a successful Test says that the certificate was
  not checked, because any CA, even a wrong one, would have passed.
* Without an uploaded certificate the image's libldap trusts no authority at all, public ones
  included: it does not read the system's list (measured 2027-01-01).
* On Windows the uploaded certificate is not used; install it in the system store there.

Measured 2027-01-01 from the shipped image against a local OpenLDAP with its own CA, over LDAPS and
StartTLS: the right CA signs in, another CA or none is refused with the errors below. Not measured
against Active Directory.

### Accepting an untrusted certificate

**Accept an untrusted certificate** exists for self-signed test directories. It keeps the
connection encrypted but stops it proving who is on the other end, so it should not survive
into production.

It is the one setting on this card that needs a **server restart** on Linux, because of how it
has to be applied: .NET's LDAP client there is a thin layer over the system libldap, which does
its own TLS verification and ignores the managed "trust this certificate" callback entirely, so
LogHarbor sets libldap's `TLS_REQCERT` at startup instead — and libldap reads that exactly once
per process.

With the setting off, LogHarbor sets `LDAPTLS_REQCERT=demand` at startup, so a `TLS_REQCERT never` in
an `ldap.conf` or `.ldaprc` on the machine cannot switch the check off. If you set that variable
yourself, your value is kept; with `never` or `allow`, Test says that the certificate was not checked.

Against a self-signed directory you will need it, and the earlier claim here that you would not
was measured wrong. Re-measured 2026-08-09 against `test/ldap_test`'s self-signed OpenLDAP
(192.168.1.132) from the shipped image, storing the setting and restarting between runs rather
than only passing it to the test button:

| stored setting, then restarted | LDAPS 636 | StartTLS 389 | plain 389 |
|---|---|---|---|
| accept untrusted **off** | LDAP error 81 | LDAP error 91 | binds, role admin |
| accept untrusted **on**  | binds, role admin | binds, role admin | binds, role admin |

Why the first measurement said the opposite, because the trap catches anyone checking this: the
flag is **process-global**. LogHarbor applies it by setting libldap's `TLS_REQCERT` at startup,
so a server that booted with it on verifies nothing for the rest of its life, whatever any
individual test request asks for. Test *from* a process started with the setting on and TLS
appears to work with it off. The only honest way to measure it is to store the value, restart,
and then test — the same sequence a real deployment goes through.

### When the connection fails

libldap reports a refused certificate with the same error numbers as a network fault, 81 for LDAPS
and 91 for StartTLS. LogHarbor tells them apart, in the Test result and in the server log:

| It says | Meaning |
|---|---|
| `LDAP error 81: … this looks like the network` | No connection: the name does not resolve, or the port is closed or blocked |
| `TLS failed (LDAP error 81)` or `(LDAP error 91)` | The directory answered and TLS failed, most likely over its certificate |
| `the directory refused StartTLS` | StartTLS is not offered, most likely because there is no certificate |
| `the directory did not answer in time` | Nothing came back: the address drops the connection, the name server is slow, or the directory accepted the connection and went silent |
| `too many directory sign-ins are waiting` | 16 attempts at this server are still unanswered, so this one was not sent |
| `the directory rejected the credentials` | The directory was reached; wrong password |
| `the directory refused the anonymous bind` | LogHarbor connects with an anonymous bind before it sends the password, and the directory does not allow that |

libldap gives no reason for a refused certificate, so **Test** opens a second connection to read the
certificate and adds what it finds. That connection sends no credentials and cannot turn a failure
into a success. A login never opens it, so the log only has the line above: press Test for the rest.

| Test adds | What to do |
|---|---|
| `issued by "…" and no CA certificate is uploaded` | Upload that authority's certificate |
| `issued by "…" and does not lead to the CA certificate` | Another CA is uploaded, or an intermediate is missing |
| `"…" expired on …` | Renew it on the directory; if it names the CA, upload the new one |
| `it is for …, not for …` | Put one of the names it lists in the **Server** field. `localhost` never works: libldap looks for the machine's own name instead |
| `without showing a certificate` | See the first point below |
| `The reason is not known` | The second look failed, timed out or found nothing wrong |
| `an IPv6 address with a letter before its first colon` | Use the DNS name. libldap sends `fd00::5` or `2a00::5` as the TLS server name, which OpenLDAP built on GnuTLS (Debian, Ubuntu) refuses; `2001:db8::5` is not affected |

Measured 2027-01-01 from the image against a local OpenLDAP, for LDAPS and StartTLS.

### A directory that does not answer

With one server, a sign-in or a Test ends after at most 10 seconds ([several servers](#more-than-one-server)): 5 for the connection and 5 for the TLS handshake,
10 for everything together. The login page gets the usual `401`; the reason is in the log and in Test.
If only the nested groups are late, the sign-in ends after the same 10 seconds with the groups read so far.

At most 16 attempts wait for one server at a time, and the next is refused at once. Somebody who
floods the login page can use up those places while the directory is silent, when nobody could sign in
through it anyway, or while it is slow (5 seconds a sign-in, say, because the first address of its name
is dead), when others then have to try again. Local accounts do not need a place.

A place is free again when its sign-in ends. Where the directory stops in the middle of an answer or never
answers a search, libldap would wait on, so LogHarbor cuts that connection about 2 seconds after the
sign-in gave up. A directory that keeps going silent can therefore not use up the places for good.

LogHarbor sets these limits through libldap's environment variables `LDAPNETWORK_TIMEOUT`, `LDAPTIMEOUT`
and `LDAPKEEPALIVE_IDLE`, `_INTERVAL` and `_PROBES`. A value you set yourself is kept, but the 10 seconds
stay. On Windows only the 10 seconds and the 16 places apply.

Two causes need more than the message:

* **The directory has no certificate at all.** Nothing on this card fixes it — not "accept an
  untrusted certificate", not a restart. LDAPS is not a switch in AD: a DC serves 636 when it
  has a certificate with Server Authentication and its own FQDN, and refuses the handshake
  when it does not. Confirm from outside LogHarbor: a StartTLS request on 389 comes back
  `resultCode 52` with `comment: Error initializing SSL/TLS`, and 636 accepts the TCP
  connection and then closes it without sending a certificate. Fix it on the directory —
  AD CS issues these automatically — and this card needs no change beyond the port.
* **The directory has a certificate nobody trusts** (self-signed, or an internal CA the
  container does not know). Upload the CA's certificate, as above. A self-signed certificate that
  is not a CA itself cannot be uploaded; that is what "accept an untrusted certificate" plus a
  restart is for.

If you turn the setting on and press **Test** before restarting, and the directory was in fact
rejecting the certificate, that is exactly what you will still see — so the test button adds
"this server has not been restarted since …" to the message.

## Nested groups

Off by default. When on, LogHarbor also asks the directory for groups reached *through* other
groups — "member of a team that is a member of logharbor-admin", which plain `memberOf` does
not report.

This is **Active Directory only**: it uses the `member:1.2.840.113556.1.4.1941:` matching rule,
which no other directory implements. Elsewhere the extra query finds nothing or is refused, and the
direct memberships still work.

The groups are read in pages of 1000, Active Directory's default limit for one answer, and at most 10
pages. When the directory refuses, stops answering or has more, the sign-in goes on with the direct
groups and the nested ones it did return: a role can be missing then, never one too many. The reason is

* in **Test**, as a warning beside the result,
* in the server log, without group names: added to the line of a refused sign-in, or a line of its own
  for somebody who got in as a viewer. An admin has nothing to gain from the missing groups, so an
  admin's sign-in logs nothing.

```
warn: LogHarbor.Ldap[0]
      Nested groups could not all be read for jdoe from 10.0.0.5, signed in as viewer: LDAP result 50 (InsufficientAccessRights)
```

A directory that finds nothing causes no warning. If one that is not Active Directory answers with an
error, every viewer's sign-in logs this line: turn the setting off. Not measured against Active
Directory, only against a test server that pages the same way.

## What turning it on changes

Enabling directory sign-in **turns authentication on for the whole server**, even with no local
accounts. An LDAP-only install legitimately has no rows in the users table, and "is auth on?"
would otherwise answer "no users exist, so no" — leaving every page open to anyone who could
reach the port, on a server that looked configured.

For the same reason it cannot be turned off while there is no local admin: that would open the
server. Create a local admin first, sign in with it, then turn LDAP off.

Local accounts keep working alongside it; the login page offers both and remembers which one
was used last.

The Users list under Settings shows both, and the difference between them is the point. A
directory user is **not** given an account: nothing is written before their first sign-in,
there is no password to keep, and the role is re-read from the directory every single time
they come in — a mirrored copy would go stale the moment somebody is moved out of a group.
What is kept, from 2026-08-01, is a record that they signed in: the row is tagged **LDAP**,
carries the date they last came in, and shows the role the directory answered *at that
sign-in*. It has no Delete button, because there is nothing there to revoke — access is added
and removed in the directory, and the row would come back on their next login anyway.

Somebody signed in through the directory cannot change a password in LogHarbor: **Settings -> My
account** says that it is changed in the directory, and the server refuses the request, also when a
local account has the same username.

Local accounts carry the same "last sign-in" column, which is empty until the first successful
one. A rejected password stamps nothing.

### How long a removed admin stays an admin

**Up to 12 hours**, and this is the one number worth understanding before trusting the group
mapping to control access.

The role in a directory session is whatever the directory answered when that session started.
LogHarbor cannot ask a second time: it binds as the person signing in, with their password, and
keeps neither. Re-reading somebody's group membership later would need a stored service account
— exactly the thing this feature was designed not to have. So the session running out *is* the
re-check, and there is no other one.

Which is why a directory session is given a fixed 12-hour deadline that does not slide. It used
to inherit the ordinary 7-day sliding cookie, and sliding meant it never expired at all: any
open tab pushed the deadline forward, so someone removed from `logharbor-admin` kept the role
for as long as they left a page open. "Seven days" was not the window; there was no window.

Twelve hours is a working day: remove someone in the morning and they have lost it by evening.
If that is too long for your directory's offboarding, the lever is the same either way — LogHarbor
enforces what the directory said at sign-in, so the tighter control is to disable the account
there, which stops the *next* sign-in immediately and is the thing your offboarding already does.

Turning LDAP sign-in off ends every directory session on its next request, whatever is left of
the twelve hours, and turning it back on does not revive them. That is the switch for cutting off everybody the directory let in at once.

None of this applies to local accounts. Deleting one, or changing its password, ends its
sessions on the very next request (the gate re-checks the users table), and there is no endpoint that changes a local user's role.

## A directory to try it against

`test/ldap_test/` runs an OpenLDAP with the two groups and a user for each case — one in each
group, one in both, one in neither. Its README has the setup, including the two ways an
OpenLDAP silently reports no group memberships at all.
