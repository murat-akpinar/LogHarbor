# Outage app

Answers one question: when a cache or a database really goes down, does LogHarbor show it?

A small shop (`shop`) answers `GET /products` every five seconds from a real redis and a real
postgres. Both are stopped in turn, by the clock, for 45 seconds each:

| Minute of the hour | Down | What the shop does | What LogHarbor should show |
|---|---|---|---|
| :00, :10, :20 … | redis | goes on without its cache, answers 200 | Warning; `shop-redis` red on the map, the request itself not failed |
| :05, :15, :25 … | postgres | answers 500 | Error with an exception; `shop` and `shop-db` red, failed share up |

Red turns into ↺ once calls have worked for five minutes, about when the other one goes down.

Look at Services → Traffic with the application `shop`, or at Events with `Service = 'shop'`.
Every event also carries `Source = 'outage-app'`.

## Run it

Docker, and a file with an ingestion key in it (`LOGHARBOR_API_KEY=...`):

```bash
OUTAGE_ENV=/etc/outage-app.conf docker compose up -d     # LogHarbor on this host, port 5000
OUTAGE_ENV=/etc/outage-app.conf docker compose down      # stop and remove it
```

`OUTAGE_URL` names another server, `PERIOD` and `DOWN` (seconds) another rhythm, `REDIS_AT` and
`DB_AT` the second of the period each one goes down. No port is published and nothing is kept.
