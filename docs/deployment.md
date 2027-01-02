# Running LogHarbor in production

HTTPS, reverse proxies, every setting, backup, restore and upgrades. The first start is in the
[README](../README.md#quick-start).

*[Türkçesi](deployment_TR.md)*

## Without compose

```bash
docker build -t logharbor .
docker run -d --name logharbor -p 5000:5000 -v logharbor-data:/data \
  -e LOGHARBOR_ADMIN_PASSWORD='...' \
  --cap-drop ALL --log-driver local logharbor
```

`--log-driver local` caps the container's own log at 100 MB, which Docker otherwise keeps
forever, and `--cap-drop ALL` drops privileges LogHarbor does not use. `docker-compose.yml`
already sets both.

## Testing over plain HTTP (home / LAN)

In production LogHarbor is reached over HTTPS, [served by itself](#https-without-a-reverse-proxy) or
by a reverse proxy, so outside development the session cookie is issued with `Secure`. Reaching it over plain HTTP at **a LAN address** like
`http://192.168.1.50:5000` then breaks login: the client drops the `Secure` cookie, the
sign-in never sticks, and you land back on the login screen even though the password is
correct. Measured on a fresh install — the login call
answers `200`, the cookie is never stored, and the next request is unauthenticated.

`http://localhost:5000` is the exception, not an example of the problem: loopback counts as a
trustworthy origin, so browsers and command-line clients keep a `Secure` cookie there and
login works without any of this.

For HTTP testing, opt out explicitly with `LogHarbor__AllowInsecureCookie=true`. With `docker run`:

```bash
docker run -d --name logharbor -p 5000:5000 -v logharbor-data:/data \
  -e LOGHARBOR_ADMIN_PASSWORD='...' \
  -e LogHarbor__AllowInsecureCookie=true logharbor
```

Or add it to the `environment:` block in `docker-compose.yml`, then `docker compose up -d` (with
the password in front, as above, if this is the first start):

```yaml
    environment:
      LogHarbor__AllowInsecureCookie: "true"
```

Now log in over HTTP. Leave this off
(the default) whenever LogHarbor is reached over HTTPS — the cookie must
stay `Secure` there. It is a testing convenience, not for anything exposed beyond a trusted LAN.

## HTTPS without a reverse proxy

LogHarbor can serve HTTPS itself; it needs a certificate and its key as PEM files. If you have them
from a CA, name them `tls.crt` (with any intermediate certificates after the server's own) and
`tls.key`, and skip to the second step.

**1. Make a certificate.** This needs OpenSSL 3. Put the address people type in `subjectAltName`, as
`IP:` or `DNS:`; clients ignore the name in `CN`.

```bash
openssl req -x509 -newkey rsa:3072 -nodes -days 800 -subj "/CN=LogHarbor CA" \
  -addext "keyUsage=critical,keyCertSign" -keyout ca.key -out ca.crt
openssl req -newkey rsa:3072 -nodes -subj "/CN=logharbor" \
  -addext "subjectAltName=IP:192.168.1.50,DNS:logs.example.lan" \
  -addext "extendedKeyUsage=serverAuth" -keyout tls.key -out tls.csr
openssl x509 -req -in tls.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 800 \
  -copy_extensions copy -out tls.crt
rm ca.key tls.csr
```

Import `ca.crt` on every machine that opens LogHarbor or sends logs to it. `ca.key` is deleted on
purpose: whoever holds it can make a certificate for any site those machines would accept. The
price is that after 800 days you repeat this step and import the new `ca.crt`.

**2. Put the files where the container can read them.** It runs as uid 999, not as root:

```bash
sudo install -d /etc/logharbor-tls
sudo install -m 644 tls.crt /etc/logharbor-tls/
sudo install -m 400 -o 999 tls.key /etc/logharbor-tls/
```

**3. Change `docker-compose.yml`**, keeping the other lines under `environment:`, then run
`docker compose up -d`:

```yaml
    ports:
      - "443:5443"                               # instead of 5000:5000
    volumes:
      - logharbor-data:/data
      - /etc/logharbor-tls:/tls:ro
    environment:
      ASPNETCORE_URLS: http://+:5000;https://+:5443   # 5000 is for the health check
      Kestrel__Certificates__Default__Path: /tls/tls.crt
      Kestrel__Certificates__Default__KeyPath: /tls/tls.key
```

Open `https://192.168.1.50`. Remove `LogHarbor__AllowInsecureCookie` if you had set it, and leave
`LogHarbor__KnownProxies__0` unset. If the container keeps restarting and its log says
`Access to the path '/tls/tls.key' is denied`, the key does not belong to uid 999.

Port 5000 stays inside the container. If you also publish it for log senders that cannot use HTTPS
yet, whatever goes through it, passwords and API keys included, is still readable on the network.

After replacing the certificate, run `docker compose restart`.

## Behind a reverse proxy: name the proxy

If TLS is terminated in front of LogHarbor, set **`LogHarbor__KnownProxies__0`** to the proxy's
address:

```yaml
    environment:
      LogHarbor__KnownProxies__0: 172.18.0.2     # the proxy, as LogHarbor sees it
```

Without it, every request arrives wearing the proxy's address, and the login rate limiter —
ten attempts per minute, per client — puts the whole organisation in one bucket. **Ten wrong
passwords from one person then lock everybody out**, for as long as anyone keeps trying.

Measured 2026-08-09 against Caddy in front of the shipped image, two clients on different
addresses:

| | client A: 12 attempts | client B: first attempt |
|---|---|---|
| `KnownProxies` set | `401`×10 then `429` | `401` — unaffected |
| `KnownProxies` unset | `401`×10 then `429` | **`429`** — locked out by A |

A client is one IPv4 address or one IPv6 /64 network: a single machine normally owns a whole /64
and could otherwise use a new address for every attempt. People who share a /64, or one IPv4 address
behind NAT, share the limit too.

Only addresses listed here may rewrite the client address, so an unset value is safe rather than
trusting; it is the availability that suffers, not the authentication. With nothing in front of
LogHarbor, leave it unset.

Each entry (`__0`, `__1`, …) is one IP address. A blank entry counts as unset; a host name, a range
such as `172.18.0.0/16` or a typo stops startup with an error that names the entry. So does
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, which would trust every sender.

If the proxy runs on the host itself, publish the port to it alone (`127.0.0.1:5000:5000`). LogHarbor
then sees the proxy as the Docker gateway, and outside clients that reach the port directly can
arrive from that same address and would be trusted too.

Pass the original `Host` header on as well. LogHarbor answers only its own page, and where
the browser does not say which page is asking it compares the page's address with `Host`. Without the
header, sign-in and live tail can answer `403`. Caddy passes it by default; nginx needs
`proxy_set_header Host $http_host;`.

A filter is part of the address and can make it about 100 KB long. nginx refuses an address over 8 KB
with `414`; `large_client_header_buffers 4 128k;` lets every filter LogHarbor accepts through.

## Configuration

Environment variables (or `appsettings.json` under `LogHarbor:`):

| Setting | Default | Meaning |
|---|---|---|
| `LogHarbor__DatabasePath` | `data/logharbor.db` | SQLite file location |
| `LogHarbor__MaxBatchBytes` | 5 MB | Max ingestion payload per request |
| `LogHarbor__MaxEventBytes` | 256 KB | Max size of a single event |
| `LogHarbor__IngestRateLimitPerMinute` | 1200 | Per-API-key ingestion rate limit |
| `LogHarbor__LoginRateLimitPerMinute` | 10 | Login attempt limit per minute, per IPv4 address or IPv6 /64 |
| `LogHarbor__RetentionDays` | 365 | Delete logs, archives and traces older than N days. At least 1, or startup stops; there is no "unlimited", the longest is 36500 |
| `LogHarbor__Archive__CompressAfterDays` | 90 | Compress events older than N days (0 = off; a negative value also turns it off, and startup logs a warning). Above `LogHarbor__RetentionDays`, events are deleted before they are archived, and startup logs a warning |
| `LogHarbor__Archive__HydrationKeepDays` | 1 | Keep an extracted archive day in the cache for N days. At least 1, or startup stops |
| `LogHarbor__Archive__MaxDatabaseBytes` | 0 (off) | Hard ceiling on the database file; over it the oldest days in the database are dropped whatever their age; compressed archive files stay. In bytes: a positive value under 67108864 (64 MB) stops startup |
| `LogHarbor__ArchivePath` | `archive/` next to the database | Where compressed daily segments are written |
| `LogHarbor__SeedDefaultAdmin` | `true` | Seed the admin account on an empty user table. With `false`, an empty server is **open to anyone** until an account is created or LDAP is turned on |
| `LogHarbor__AllowInsecureCookie` | `false` | Issue the session cookie without `Secure` so login works over plain HTTP (testing/LAN only; leave `false` with HTTPS) |
| `ASPNETCORE_URLS`, `Kestrel__Certificates__Default__Path`, `…__KeyPath` | `http://+:5000`, *(unset)* | Addresses to listen on and the PEM certificate and key for `https://` ones (see [HTTPS without a reverse proxy](#https-without-a-reverse-proxy)) |
| `LogHarbor__KnownProxies__0`, `__1`, … | *(unset)* | IP address of each reverse proxy whose `X-Forwarded-For` is believed. Blank counts as unset; anything else that is not an IP address stops startup (see [Behind a reverse proxy](#behind-a-reverse-proxy-name-the-proxy)) |
| `LDAPTLS_REQCERT`, `LDAPNETWORK_TIMEOUT`, `LDAPTIMEOUT`, `LDAPKEEPALIVE_IDLE`, `_INTERVAL`, `_PROBES` | set at startup | libldap's own settings for directory sign-in; a value you set is kept (see [docs/ldap.md](ldap.md)) |
| `LOGHARBOR_ADMIN_PASSWORD` | *(unset)* | Password of the first admin account. At least 8 characters, required on an empty database: without it the server does not start. Not read once an account exists |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | *(unset)* | When set, LogHarbor exports its own metrics (ingest rate, query latency, archive job duration, HTTP server metrics) to this OTLP endpoint; unset means self-telemetry is fully off |

Archive settings are also editable at runtime on the Settings page, which takes precedence.

Directory sign-in has no entry in this table on purpose: it is configured on the Settings page
and stored in the database, and it holds no password to keep out of a file
([docs/ldap.md](ldap.md)).

## Backup & restore

`GET /api/admin/backup` (admin only — also linked on the Settings page) streams
one zip holding everything an instance needs:

```
logharbor-backup-YYYYMMDD-HHmmss.zip
├── logharbor.db          the database, snapshotted with VACUUM INTO
└── archive/              the compressed daily segments, when archiving has run
    └── events-YYYY-MM-DD.jsonl.br
```

Both parts matter. Once archiving has run, the database holds recent events plus
the *file names* of the archived days — the history itself lives in `archive/`.
A backup of the database alone restores an instance that lists days it can no
longer produce. So the backup fails when the database lists archived days and
none of their files is there, as when the archive volume is not mounted; the
server log names the folder. If only some files are missing, the backup succeeds
and the log gives their number.

Restore — unzip into the data volume:

```bash
docker compose stop logharbor
docker run --rm -v logharbor_logharbor-data:/data -v "$PWD":/backup alpine \
  sh -c 'owner=$(stat -c "%u:%g" /data) && \
         apk add --no-cache unzip >/dev/null && \
         unzip -o /backup/logharbor-backup-YYYYMMDD-HHmmss.zip -d /data && \
         chown -R "$owner" /data'
docker compose start logharbor
```

The `chown` is not optional. LogHarbor runs as a non-root user inside the
container, and unzipping as root leaves files it cannot write — the server then
dies at startup with `SQLite Error 8: attempt to write a readonly database`.
Reading the owner off `/data` keeps the restore correct whatever uid the image
uses.

The volume name carries your compose project as a prefix (`logharbor_...` when
the project directory is `logharbor`); `docker volume ls` shows the exact name.

Running from source: stop the backend, unzip over the directory holding
`LogHarbor__DatabasePath` (default `data/`), then start again.

An older `.db`-only backup still restores — put it in place as `logharbor.db`.
Any archived day whose file is then missing is shown as **file missing** on the
Settings page instead of being offered for extraction, so the gap is visible
rather than silent. While every archived day is in that state, a new backup
fails as described above. Archiving also fails while the `archive/` folder
itself is missing, because its volume may just not be mounted: mount it, or
create the folder, writable by the server's user, if the files are gone for good.

## Upgrading

New code, same data volume. Schema changes are numbered SQL files applied at
startup, in order, each in its own transaction and recorded in
`schema_migrations`, so upgrading is a rebuild and a restart:

```bash
git pull
docker compose up -d --build
```

From source: `git pull`, then run the backend again against the same
`LogHarbor__DatabasePath`.

Take a backup first when it costs you nothing — the download link on the
Settings page, or `GET /api/admin/backup` with an admin session.

The startup log names every migration it applies and how many there were:

```
info: LogHarbor.Migrations[0]
      Applied migration 014_ingest_rejections.sql
info: LogHarbor.Migrations[0]
      Schema upgraded: 7 migration(s) applied
```

An ordinary restart prints none of this. That is the difference to check for
after a rebuild — silence means the schema was already current, not that the
migration step was skipped. A migration that fails takes the whole startup with
it (the transaction rolls back and the process exits), so a server that answers
`/healthz` has the schema the build expects.

**Rolling back.** Migrations are forward-only and tracked by file name, so an
older build started against a newer database does not try to undo anything: it
skips every migration it knows about and runs. Measured on a database seeded by
the 001–007 schema, upgraded to 014 and then handed back to the old build — it
started clean, read the hot events, the events the new build had ingested, and
the archived days. That is one measurement, not a guarantee for every future
pair of versions: a rollback across a migration that *rewrites* data would still
need the backup. Take one first if the upgrade spans a release you have not run.
