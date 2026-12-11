# PayFlow

**A simulated payment processing and merchant management platform**, built to demonstrate
professional engineering for payment systems: transaction state machines, idempotency,
double-entry ledgering, refunds, signed webhooks, settlement and reconciliation.

> ⚠️ **Educational simulation.** PayFlow does not connect to any bank, card network or acquirer,
> does not move real money, and rejects anything resembling real card data. All payment
> outcomes are produced by a deterministic simulator driven by test tokens such as `sim_card_success`.

## Status

| Phase | State |
|---|---|
| 1. Requirements & architecture | ☑ approved |
| 2. Backend foundation, database, authentication | ☑ tested |
| 3. Merchants & API credentials | ☑ tested |
| 4. Payments, lifecycle, idempotency | ☑ tested |
| 5. Refunds & reversals | ☑ tested |
| 6. Webhooks & delivery retries | ☑ tested (see [TESTING.md](docs/TESTING.md)) |
| 7. Settlement & reconciliation | ☑ tested |
| 8. Frontend & reporting | ☑ tested |
| 9. Hardening & automated testing | ☑ tested; k6 p95 target to confirm on a Linux runner (see [TESTING.md](docs/TESTING.md)) |
| 10. Deployment & docs | in progress |

Details and exit gates: [docs/ROADMAP.md](docs/ROADMAP.md).

## Stack

ASP.NET Core (.NET 10 LTS) · EF Core 10 · PostgreSQL 17 · Redis 7.4 · Angular 21 + Angular Material + ECharts ·
xUnit v3 + Testcontainers · Docker Compose · GitHub Actions

## Quick start (Docker)

Requires Docker Desktop (or Docker Engine) with Compose. Nothing to configure:

```bash
docker compose up --build -d
```

```bash
docker compose run --rm secrets show
```

```bash
docker compose run --rm seed-demo
```

1. The first command starts everything. On the first start a one-shot `secrets` job generates every password and key into a Docker volume; no `.env` is needed ([DEPLOYMENT.md](docs/DEPLOYMENT.md)).
2. The second prints the PlatformAdmin's email, password and authenticator setup key. Add the key to an authenticator app: platform admins sign in with a code.
3. The third is optional: it creates **Demo Coffee Roasters** with an owner, an API key, payments of every outcome, refunds, webhook deliveries, a paid settlement and a reconciliation run with one exception of each kind, and prints the owner's sign-in and API key once.

Then:

- Dashboard: <https://localhost:8443>. The certificate comes from Caddy's local CA, so browsers warn until you trust it, and curl needs `-k` (or `--cacert` with the root certificate from `docker compose cp gateway:/data/caddy/pki/authorities/local/root.crt .`).
- The API is on the same origin: `/api` (dashboard), `/v1` (merchant API), `/health/ready`. The dashboard API only works over HTTPS; plain <http://localhost:8080> is for health checks and debugging.
- Webhook sink: <http://localhost:8090> lists received events and whether each signature verified. To use it yourself, register `http://webhook-sink:8080/webhooks` as an endpoint and `POST /config` with `{"secret":"whsec_…"}`, or `{"failNext":2}` to watch retries.
- If ports 5432, 6379, 8080, 8443 or 8090 are in use, copy `.env.example` to `.env` and set `PAYFLOW_DB_PORT`, `PAYFLOW_REDIS_PORT`, `PAYFLOW_API_PORT`, `PAYFLOW_HTTPS_PORT` or `PAYFLOW_SINK_PORT`. `.env` can also set any secret yourself.
- `docker compose down` stops the stack and keeps data and secrets; `docker compose down -v` deletes both.

### Walkthrough

With the demo seeded:

1. **As the PlatformAdmin:** **Merchants** lists Demo Coffee Roasters; open it for its status, limits and fee plan. **Settlements** shows the paid batch, its items and the CSV export. **Reconciliation** shows the imported statement and its run: matched lines and an exception for each planted discrepancy (missing on either side, amount and currency mismatch, duplicate, status discrepancy), each of which can be reviewed, resolved with an adjustment or dismissed. **Reports** charts the activity across merchants.
2. **As the demo owner** (in a private window): **Overview** shows today's volume and outcomes. **Transactions** lists the payments; open one for its state timeline, ledger entries, refunds and webhook deliveries, and refund it from there. **Webhooks** shows the sink endpoint and each delivery's attempts.
3. **As the merchant's server**, with the printed API key:
   ```bash
   curl -k https://localhost:8443/v1/payments -H "Authorization: Bearer pf_test_sk_…" \
     -H "Idempotency-Key: try-1" -H "Content-Type: application/json" \
     -d '{"amount":"100.00","currency":"ZAR","paymentMethod":"sim_card_success","merchantReference":"try-1"}'
   ```
   Send it again with the same `Idempotency-Key` to get the same payment back, not a second charge. Try `sim_card_declined_insufficient_funds` or `sim_card_pending`, then watch the sink page for the webhooks.

The same flow without the seeder, through the API (full reference in [API.md](docs/API.md)):
1. `GET /api/auth/antiforgery`, then `POST /api/auth/login` as the PlatformAdmin with `X-XSRF-TOKEN` set from the `XSRF-TOKEN` cookie, then `POST /api/auth/mfa/verify` with the authenticator code.
2. `POST /api/merchants` with an `adminEmail`; note the one-time `invitationToken`.
3. `POST /api/merchants/{id}/status` with `{"status":"Active"}`.
4. The invitee calls `POST /api/auth/accept-invitation`, logs in, and creates a key with `POST /api/merchants/{id}/api-keys`.
5. `GET /v1/merchant` with `Authorization: Bearer pf_test_sk_…`.
6. `POST /v1/payments` with an `Idempotency-Key` header, as above.
7. `GET /v1/payments/{id}` for the lifecycle, or `GET /api/merchants/{id}/payments/{paymentId}` on the dashboard for timings and ledger entries.
8. `POST /api/merchants/{id}/webhook-endpoints` with the sink URL, then watch `GET /api/merchants/{id}/webhook-deliveries` and the sink page.

## Developing without Docker for the API

Run Postgres and Redis from Compose, and the API with `dotnet run`:

```bash
docker compose up -d postgres redis
```

```bash
dotnet user-secrets --project src/PayFlow.Api set "ConnectionStrings:PayFlow" "Host=localhost;Database=payflow;Username=payflow_migrator;Password=<docker compose run --rm -T secrets get postgres_migrator_password>"
```

```bash
dotnet user-secrets --project src/PayFlow.Api set "ConnectionStrings:Redis" "localhost:6379,password=<docker compose run --rm -T secrets get redis_password>"
```

```bash
dotnet run --project src/PayFlow.Api
```

In Development the API applies migrations on start, which is why it connects as the migrator role locally.

## Tests

```bash
dotnet test --solution PayFlow.slnx
```

Integration tests need Docker. See [docs/TESTING.md](docs/TESTING.md), including a Windows long-path workaround.

Dashboard (Node 22.14+):

```bash
cd web/payflow-dashboard
npm ci --ignore-scripts
npm run test:ci          # Vitest: components, money formatting, axe accessibility
npm run start:gateway    # http://localhost:4200 against the running Compose stack (see proxy.conf.mjs)
```

## Repository layout

```
src/PayFlow.Api            host: middleware, auth wiring, health, startup
src/PayFlow.SharedKernel   Money, currencies, public ids, results, redaction
src/PayFlow.Infrastructure DbContext, outbox, correlation, HTTP helpers
src/Modules/*              one project per module (Identity, Audit, Merchants, Ledger, Payments, Refunds, Webhooks, Settlement, Reconciliation, Reporting)
src/PayFlow.Webhooks.Signature  dependency-free signing/verification library for receivers
src/PayFlow.Migrations     EF Core migrations
tests/*                    unit, architecture, integration tests
deploy/secrets             secrets job: generates and stores every secret on first start
deploy/postgres            database role setup
deploy/caddy               local HTTPS gateway
web/payflow-dashboard      Angular dashboard (served by nginx behind the gateway)
tools/webhook-sink         demo webhook receiver
tools/demo-seed            opt-in demo data, created through the public APIs
docs/                      design documentation
```

## Documentation

| Document | Contents |
|---|---|
| [REQUIREMENTS.md](docs/REQUIREMENTS.md) | Scope, roles, requirements with traceable IDs |
| [ARCHITECTURE.md](docs/ARCHITECTURE.md) | Modular monolith, boundaries, technology, security, ADRs |
| [DATABASE.md](docs/DATABASE.md) | Domain model, schemas, constraints, ledger, DB roles |
| [PAYMENT_LIFECYCLE.md](docs/PAYMENT_LIFECYCLE.md) | State machines, money/fee/refund/settlement rules, idempotency, sequence diagrams |
| [TESTING.md](docs/TESTING.md) | Test suites, how to run them, exit-gate coverage |
| [ROADMAP.md](docs/ROADMAP.md) | Phases, deliverables, exit gates |
| [API.md](docs/API.md) | Endpoints, conventions, error codes |
| [SETTLEMENT.md](docs/SETTLEMENT.md) | Settlement batches, carry-forward, payouts, concurrency guarantees |
| [RECONCILIATION.md](docs/RECONCILIATION.md) | Statement format, generator, matching rules, exception workflow, adjustments |
| [SECURITY.md](docs/SECURITY.md) | ASVS 5.0 Level 2 review, findings and their status, how to report a vulnerability |
| [DEPLOYMENT.md](docs/DEPLOYMENT.md) | First start, secrets, demo data, hardening, backups, releases, production notes |
