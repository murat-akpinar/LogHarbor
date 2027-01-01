#!/usr/bin/env python3
"""LogHarbor traffic simulator: streams realistic multi-service log traffic until stopped.

One CLEF event per POST at Poisson-distributed intervals, shaped by a diurnal curve, so live
tail trickles like a real deployment instead of clumping once a minute. Every event carries
Source="traffic-sim": there is no delete-events API, so that tag is the only cleanup handle.

Usage:
  python3 traffic-sim.py            # stream until stopped (systemd / Ctrl-C)
  python3 traffic-sim.py --dry-run  # print the rate table + sample events, send nothing
"""
import json
import os
import random
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone

URL = os.environ.get("LOGHARBOR_URL", "http://127.0.0.1:5000")
API_KEY = os.environ.get("LOGHARBOR_API_KEY", "")
EVENTS_PER_DAY = float(os.environ.get("EVENTS_PER_DAY", "10000"))
WEEKEND_FACTOR = float(os.environ.get("WEEKEND_FACTOR", "0.5"))
# one distributed trace per this many seconds; 0 turns them off
TRACE_SECONDS = float(os.environ.get("TRACE_SECONDS", "60"))

# Relative traffic per UTC hour. Each curve is divided by its own mean at use, so editing a
# shape never changes the daily total.
DAY_CURVE = [0.30, 0.25, 0.25, 0.30, 0.40, 0.60, 1.00, 1.60, 2.20, 2.80, 3.00, 3.00,
             2.70, 2.90, 3.00, 2.90, 2.60, 2.10, 1.60, 1.20, 0.90, 0.70, 0.50, 0.35]
# the worker never sleeps; it just runs its batch at 02:00
WORKER_CURVE = [1.0, 1.0, 4.0, 2.5, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0,
                1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0]

SERVICES = {
    "api": {"share": 0.55, "curve": DAY_CURVE},
    "worker": {"share": 0.25, "curve": WORKER_CURVE},
    "db": {"share": 0.12, "curve": DAY_CURVE},
    "auth": {"share": 0.08, "curve": DAY_CURVE},
}

LEVEL_WEIGHTS = {
    "api": {"Information": 70, "Debug": 12, "Warning": 12, "Error": 5, "Fatal": 1},
    "worker": {"Information": 75, "Debug": 10, "Warning": 10, "Error": 5},
    "db": {"Information": 85, "Warning": 15},
    "auth": {"Information": 80, "Warning": 15, "Error": 5},
}

PATHS = ["/api/orders", "/api/orders/{id}", "/api/users", "/healthz", "/api/reports/daily"]
METHODS = ["GET", "POST", "PUT", "DELETE"]
JOB_TYPES = ["invoice-export", "email-digest", "image-resize", "nightly-rollup"]
QUERIES = ["orders_by_status", "user_by_email", "daily_revenue", "cart_items"]
SQL_QUERIES = [
    "SELECT * FROM orders WHERE id = @p0",
    "SELECT * FROM users WHERE email = @p0",
    "UPDATE orders SET status = @p0 WHERE id = @p1",
    "INSERT INTO audit_log (user_id, action) VALUES (@p0, @p1)",
    "SELECT o.*, u.name FROM orders o JOIN users u ON u.id = o.user_id WHERE o.created_at > @p0",
    "DELETE FROM sessions WHERE expires_at < @p0",
]
EXCEPTIONS = [
    "System.InvalidOperationException: Order is already shipped\n   at Api.Orders.Ship() in /src/Api/Orders/OrderService.cs:line 88",
    "System.TimeoutException: The operation timed out\n   at Api.Db.Query() in /src/Api/Db/Database.cs:line 41",
    "Npgsql.PostgresException: 23505: duplicate key value\n   at Api.Db.Insert() in /src/Api/Db/Database.cs:line 129",
]


def iso(when):
    """CLEF @t: UTC ISO-8601 with milliseconds."""
    return when.strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def service_rate(service, when):
    """Events per second for one service at `when` (UTC)."""
    spec = SERVICES[service]
    curve = spec["curve"]
    shape = curve[when.hour] / (sum(curve) / len(curve))
    weekend = WEEKEND_FACTOR if when.weekday() >= 5 else 1.0
    return EVENTS_PER_DAY * spec["share"] / 86400.0 * shape * weekend


def pick_level(service):
    weights = LEVEL_WEIGHTS[service]
    return random.choices(list(weights), weights=list(weights.values()))[0]


def _user():
    return f"user-{random.randrange(50)}"


def _ip():
    return f"10.0.{random.randrange(256)}.{random.randrange(256)}"


def build_event(service, level, timestamp):
    """One CLEF event as a dict. Template (@mt) is fixed per (service, level) so groups form."""
    event = {"@t": timestamp, "@l": level, "Source": "traffic-sim", "Service": service}
    if service == "api":
        if level in ("Error", "Fatal"):
            event["@mt"] = "Request failed {Path}"
            event["Path"] = random.choice(PATHS)
            event["@x"] = random.choice(EXCEPTIONS)
            event["UserId"] = _user()
            event["StatusCode"] = random.choice([500, 502, 503])
            # nested value exercises EventDetail's collapsible property tree
            event["Cart"] = {"Total": round(random.uniform(5, 500), 2), "Items": ["sku-1", "sku-7"]}
        elif level == "Warning":
            event["@mt"] = "Slow request {Path} took {Elapsed} ms"
            event["Path"] = random.choice(PATHS)
            event["Elapsed"] = random.randrange(800, 5000)
            event["StatusCode"] = 200
        elif level == "Debug":
            event["@mt"] = "Cache {Outcome} for {Path}"
            event["Outcome"] = random.choice(["hit", "miss"])
            event["Path"] = random.choice(PATHS)
        elif random.random() < 0.35:
            # EF Core-shaped DB query log: feeds the Queries tab of Performance
            event["@mt"] = "Executed DbCommand ({elapsed}ms) {commandText}"
            event["commandText"] = random.choice(SQL_QUERIES)
            event["elapsed"] = (
                random.randrange(500, 2000) if random.random() < 0.05 else random.randrange(2, 180)
            )
            event["connection"] = random.choice(["main", "replica"])
        else:
            event["@mt"] = "Handled {Method} {Path} in {Elapsed} ms"
            event["Method"] = random.choice(METHODS)
            event["Path"] = random.choice(PATHS)
            event["Elapsed"] = random.randrange(3, 400)
            event["UserId"] = _user()
            event["StatusCode"] = random.choices(
                [200, 201, 204, 301, 404, 429], weights=[76, 8, 5, 3, 6, 2]
            )[0]
    elif service == "worker":
        job = f"job-{random.randrange(10000, 99999)}"
        if level == "Error":
            event["@mt"] = "Job {JobId} failed"
            event["JobId"] = job
            event["JobType"] = random.choice(JOB_TYPES)
            event["@x"] = random.choice(EXCEPTIONS)
        elif level == "Warning":
            event["@mt"] = "Job {JobId} retry {Attempt}"
            event["JobId"] = job
            event["Attempt"] = random.randrange(1, 4)
        elif level == "Debug":
            event["@mt"] = "Job {JobId} dequeued from {Queue}"
            event["JobId"] = job
            event["Queue"] = random.choice(["default", "bulk"])
        else:
            event["@mt"] = "Processed job {JobType} ({JobId}) in {Elapsed} ms"
            event["JobType"] = random.choice(JOB_TYPES)
            event["JobId"] = job
            event["Elapsed"] = random.randrange(50, 3000)
    elif service == "db":
        # Elapsed is the property slow-operations defaults to, so this feeds the Analysis card
        event["@mt"] = "Query {Name} took {Elapsed} ms"
        event["Name"] = random.choice(QUERIES)
        event["Elapsed"] = random.randrange(300, 1500) if level == "Warning" else random.randrange(2, 120)
    else:
        if level == "Error":
            event["@mt"] = "Account {UserId} locked"
            event["UserId"] = _user()
        elif level == "Warning":
            event["@mt"] = "Failed login for {UserId}"
            event["UserId"] = _user()
            event["Ip"] = _ip()
        else:
            event["@mt"] = "User {UserId} signed in from {Ip}"
            event["UserId"] = _user()
            event["Ip"] = _ip()
    return event


def _step(service, name, start, duration, *children, peer=None, error=None):
    """One call in a trace. `start` is ms after its parent began. `peer` is what a client call
    went to (attribute, value), the way OTel instrumentation names a database or a broker."""
    return {"service": service, "name": name, "start": start, "duration": duration,
            "children": children, "peer": peer, "error": error}


def checkout_steps():
    """A checkout through ten stops. The database is slow in some runs, the payment
    provider fails in others: a trace view is only worth testing on requests that went wrong."""
    mood = random.choices(["ok", "slow-db", "retry", "declined"], weights=[45, 25, 20, 10])[0]
    r = random.uniform
    redis, postgres = ("db.system.name", "redis"), ("db.system.name", "postgresql")
    stripe, kafka = ("peer.service", "stripe"), ("messaging.system", "kafka")

    auth = r(25, 40)
    select = r(170, 260) if mood == "slow-db" else r(20, 45)
    pricing = r(35, 50)
    tax_at = max(select, pricing) + 16
    tax = r(30, 45)
    cart = tax_at + tax + 6
    charge = r(35, 60)
    calls = [_step("payments", "POST /v1/charges", 6, charge, peer=stripe,
                   error="503 Service Unavailable" if mood in ("retry", "declined") else None)]
    pay = charge + 12
    if mood in ("retry", "declined"):
        again = r(30, 50)
        calls.append(_step("payments", "POST /v1/charges", charge + 20, again, peer=stripe,
                           error="402 card_declined" if mood == "declined" else None))
        pay = charge + 20 + again + 6
    cart_at, pay_at = auth + 8, auth + 8 + cart + 6
    steps = [
        _step("auth", "auth.verify", 5, auth, _step("auth", "GET session", 7, r(8, 14), peer=redis)),
        _step("cart", "cart.load", cart_at, cart,
              _step("cart", "SELECT cart_items", 10, select, peer=postgres),
              _step("pricing", "pricing.quote", 12, pricing,
                    _step("pricing", "MGET prices", 14, r(10, 18), peer=redis)),
              _step("tax", "tax.calculate", tax_at, tax)),
        _step("payments", "payments.charge", pay_at, pay, *calls,
              error="payment declined" if mood == "declined" else None),
    ]
    total = pay_at + pay + 4
    if mood != "declined":
        steps.append(_step("gateway", "INSERT orders", total, 14, peer=postgres))
        steps.append(_step("gateway", "orders publish", total + 6, 9, peer=kafka))
        total += 20
    return _step("gateway", "POST /checkout", 0, total, *steps,
                 error="payment declined" if mood == "declined" else None)


def build_trace(root, ended):
    """An OTLP/JSON export that finished at `ended`, plus the log lines its services wrote."""
    trace_id = f"{random.getrandbits(128) | 1:032x}"
    began = ended - timedelta(milliseconds=root["duration"])
    spans, logs = {}, []

    def visit(step, parent_id, parent_start):
        span_id = f"{random.getrandbits(64) | 1:016x}"
        start = parent_start + timedelta(milliseconds=step["start"])
        end = start + timedelta(milliseconds=step["duration"])
        attributes = [{"key": "traffic.source", "value": {"stringValue": "traffic-sim"}}]
        if step["peer"]:
            attributes.append({"key": step["peer"][0], "value": {"stringValue": step["peer"][1]}})
        spans.setdefault(step["service"], []).append({
            "traceId": trace_id, "spanId": span_id, "parentSpanId": parent_id, "name": step["name"],
            "kind": 3 if step["peer"] else 2,
            "startTimeUnixNano": str(int(start.timestamp() * 1e6) * 1000),
            "endTimeUnixNano": str(int(end.timestamp() * 1e6) * 1000),
            "status": {"code": 2, "message": step["error"]} if step["error"] else {},
            "attributes": attributes,
        })
        log = {"@t": iso(end), "Source": "traffic-sim", "Service": step["service"],
               "@tr": trace_id, "@sp": span_id}
        if not parent_id:
            method, path = step["name"].split(" ")
            logs.append({**log, "@l": "Error" if step["error"] else "Information",
                         "@mt": "Handled {Method} {Path} in {Elapsed} ms", "Method": method, "Path": path,
                         "Elapsed": round(step["duration"]), "StatusCode": 402 if step["error"] else 200})
        elif step["error"]:
            logs.append({**log, "@l": "Warning", "@mt": "{Call} failed: {Reason}",
                         "Call": step["name"], "Reason": step["error"]})
        for child in step["children"]:
            visit(child, span_id, start)

    visit(root, "", began)
    return {"resourceSpans": [
        {"resource": {"attributes": [
            {"key": "service.name", "value": {"stringValue": service}},
            {"key": "service.namespace", "value": {"stringValue": "demo-shop"}}]},
         "scopeSpans": [{"spans": group}]}
        for service, group in spans.items()]}, logs


def dry_run():
    """Print the shape without sending: config, the weekday rate table, and sample events."""
    print(f"URL={URL}  EVENTS_PER_DAY={EVENTS_PER_DAY:.0f}  WEEKEND_FACTOR={WEEKEND_FACTOR}")
    names = list(SERVICES)
    print("\nweekday rate table (events/min):")
    print(f"{'hour':>4} " + " ".join(f"{name:>7}" for name in names) + f"{'total':>8}")
    thursday = datetime(2026, 7, 16, 0, tzinfo=timezone.utc)
    for hour in range(24):
        when = thursday.replace(hour=hour)
        rates = [service_rate(name, when) * 60 for name in names]
        print(f"{hour:>4} " + " ".join(f"{rate:>7.1f}" for rate in rates) + f"{sum(rates):>8.1f}")
    daily = sum(service_rate(name, thursday.replace(hour=hour)) * 3600
                for hour in range(24) for name in names)
    print(f"\nweekday total ~{daily:.0f} events/day (EVENTS_PER_DAY={EVENTS_PER_DAY:.0f})")
    print("\nsample events:")
    for _ in range(10):
        service = random.choice(names)
        print(json.dumps(build_event(service, pick_level(service), iso(datetime.now(timezone.utc)))))
    print("\nsample trace and its log lines:")
    export, logs = build_trace(checkout_steps(), datetime.now(timezone.utc))
    print(json.dumps(export))
    for log in logs:
        print(json.dumps(log))


def post(body, path="/api/events/raw", content_type="application/vnd.serilog.clef", expected=201):
    """POST one JSON document (a CLEF event by default); raise unless the server answers as expected."""
    request = urllib.request.Request(
        f"{URL}{path}",
        data=json.dumps(body).encode("utf-8"),
        method="POST",
        headers={"Content-Type": content_type, "X-LogHarbor-ApiKey": API_KEY},
    )
    with urllib.request.urlopen(request, timeout=10) as response:
        if response.status != expected:
            raise RuntimeError(f"HTTP {response.status}")


def post_trace():
    """Send one checkout: its spans first, so a log line never points at a trace that is not there."""
    export, logs = build_trace(checkout_steps(), datetime.now(timezone.utc))
    post(export, "/v1/traces", "application/json", expected=200)
    for log in logs:
        post(log)


def run():
    """Stream until killed. Ingest failures back off but never stop the run."""
    backoff = 1.0
    next_trace = 0.0
    while True:
        rates = {name: service_rate(name, datetime.now(timezone.utc)) for name in SERVICES}
        time.sleep(random.expovariate(sum(rates.values())))
        service = random.choices(list(rates), weights=list(rates.values()))[0]
        event = build_event(service, pick_level(service), iso(datetime.now(timezone.utc)))
        try:
            post(event)
            if TRACE_SECONDS > 0 and time.monotonic() >= next_trace:
                post_trace()
                next_trace = time.monotonic() + TRACE_SECONDS
            backoff = 1.0
        except (urllib.error.URLError, RuntimeError, OSError) as error:
            # a week-long run must survive a container restart, so never exit on ingest failure
            print(f"ingest failed: {error}; retry in {backoff:.0f}s", file=sys.stderr, flush=True)
            time.sleep(backoff)
            backoff = min(backoff * 2, 60.0)


if __name__ == "__main__":
    if "--dry-run" in sys.argv:
        dry_run()
        sys.exit(0)
    if not API_KEY:
        sys.exit("set LOGHARBOR_API_KEY (see .env.example)")
    print(f"streaming to {URL} at ~{EVENTS_PER_DAY:.0f} events/day (weekday); Ctrl-C to stop", flush=True)
    try:
        run()
    except KeyboardInterrupt:
        print("stopped", flush=True)
