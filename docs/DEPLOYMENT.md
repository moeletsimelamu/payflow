# PayFlow — Deployment

How PayFlow runs with Docker Compose: first start, secrets, demo data, upgrades, backups, releases,
and what to change before running it anywhere other than your own machine. Related:
[ARCHITECTURE.md §9](ARCHITECTURE.md#9-deployment-topology-docker-compose), [SECURITY.md](SECURITY.md),
[TESTING.md](TESTING.md).

> PayFlow is an educational simulation. "Production-style" here means the stack is built the way a
> production deployment would be (generated secrets kept out of the environment, non-root and
> read-only containers, a separate migration job, TLS at the edge), not that it is fit to take
> real payments.

## 1. First start

Requires Docker Engine or Docker Desktop with Compose v2. Nothing to configure:

```bash
git clone https://github.com/moeletsimelamu/payflow.git && cd payflow
docker compose up --build -d
docker compose run --rm secrets show        # the PlatformAdmin's sign-in details
docker compose run --rm seed-demo           # optional: a demo merchant with activity
```

What happens on `up`, in order:

```mermaid
flowchart LR
    S[secrets<br/>one-shot] --> PG[(postgres)]
    S --> RD[(redis)]
    PG -->|healthy| M[migrate<br/>one-shot]
    M -->|completed| API[api]
    RD -->|healthy| API
    GW[gateway<br/>Caddy :8443] --> API
    GW --> WEB[web<br/>nginx]
    API -. webhooks .-> SINK[webhook-sink]
```

1. **`secrets`** generates any secret that does not exist yet into the `secrets` volume, and
   rewrites the per-service files from the stored values (section 2). It runs before every start
   and exits.
2. **`postgres`** starts. On an empty data volume it creates the database owned by
   `payflow_migrator` and runs `deploy/postgres/init`, which creates the restricted `payflow_app`
   role (DATABASE.md, "Roles").
3. **`migrate`** applies EF Core migrations as `payflow_migrator` and exits. The API starts only
   after it succeeds, so it never runs against an old schema.
4. **`api`** starts as `payflow_app`, which cannot change the schema, and creates the first
   PlatformAdmin if there is none.
5. **`gateway`** (Caddy) terminates TLS with its own local CA and routes `/api`, `/v1` and
   `/health` to the API and everything else to the dashboard.

Then open <https://localhost:8443> and sign in with the details from `secrets show`. The admin must
use an authenticator app: add the setup key it prints (or open the `otpauth://` link on a phone).
The browser warns about the certificate until you trust Caddy's root, which you can copy out with
`docker compose cp gateway:/data/caddy/pki/authorities/local/root.crt .`.

| URL | What |
|---|---|
| <https://localhost:8443> | Dashboard; dashboard API under `/api`, merchant API under `/v1` |
| <http://localhost:8080/health/ready> | API health over plain HTTP (the dashboard API refuses non-HTTPS requests) |
| <http://localhost:8090> | Reference webhook receiver: lists deliveries and whether each signature verified |

All ports are bound to 127.0.0.1. If one is taken, set `PAYFLOW_HTTPS_PORT`, `PAYFLOW_API_PORT`,
`PAYFLOW_DB_PORT`, `PAYFLOW_REDIS_PORT` or `PAYFLOW_SINK_PORT` in `.env` (see `.env.example`).

## 2. Secrets

Every credential lives in the Docker volume `payflow_secrets`, written by
[`deploy/secrets/secrets.sh`](../deploy/secrets/secrets.sh) and mounted read-only into the services
that need it. No secret is in a container's environment, the image, the Compose file or the logs.

| Secret | Generated as | Used by |
|---|---|---|
| `postgres_migrator_password` | 24 random bytes, hex | Postgres superuser for the database; `migrate` |
| `postgres_app_password` | 24 random bytes, hex | `payflow_app` role; `api` |
| `redis_password` | 24 random bytes, hex | Redis `requirepass`; `api`, `migrate` |
| `api_key_pepper` | 32 random bytes, base64 | HMAC pepper for API key hashes |
| `master_key` | 32 random bytes, base64 | AES-256 key for webhook signing secrets and the cookie key ring |
| `admin_email` | `admin@payflow.test` | First PlatformAdmin |
| `admin_password` | 16 random bytes, hex | First PlatformAdmin |
| `admin_totp_secret` | 160-bit Base32 | First PlatformAdmin's authenticator |

For each secret, on every start: a value set in `.env` wins (and replaces the stored one);
otherwise the stored value is kept; otherwise a new one is generated. So:

- **Fresh clone, no `.env`:** everything is generated once and then stays the same across restarts,
  rebuilds and `docker compose down`.
- **Existing `.env`** (from before Phase 10): its values are used, so an existing stack keeps
  working unchanged. You can delete the `.env` lines afterwards; the stored copies remain.
- **`docker compose down -v`** deletes the volume with the database. The next start generates new
  secrets for the new, empty database.

The services read derived files rather than raw values:

```
/secrets/<name>                     raw values (table above)
/secrets/api/ConnectionStrings__PayFlow, ConnectionStrings__Redis, Security__ApiKeys__Pepper,
            Security__MasterKey, Seed__PlatformAdmin__{Email,Password,TotpSecret}
/secrets/migrate/...                the same for the migration job, with the migrator's connection string
/secrets/redis/redis.conf           requirepass
```

The API loads its directory with ASP.NET Core's key-per-file configuration provider when
`PAYFLOW_SECRETS_DIR` is set (`__` in a file name is `:` in the configuration key). Postgres reads
its password through `POSTGRES_PASSWORD_FILE`; Redis reads its config file, so the password is not
on its command line.

Reading secrets:

```bash
docker compose run --rm secrets show                  # admin sign-in details
docker compose run --rm -T secrets get redis_password  # one raw value, for tooling
```

The E2E suite and the k6 load test read the admin's details from the volume the same way.

**Rotating** a secret: set the new value in `.env` and run `docker compose up -d`. Note what each
one breaks:

| Secret | Effect of changing it |
|---|---|
| Database passwords | Postgres set the roles up once: also run `ALTER ROLE … PASSWORD …` inside Postgres, or the services cannot connect |
| `redis_password` | None beyond a restart (Redis holds no durable state) |
| `api_key_pepper` | Every API key issued so far stops working |
| `master_key` | Stored webhook signing secrets become unreadable; everyone is signed out |
| `admin_*` | Only applies when there is no PlatformAdmin yet; change an existing admin's password in the dashboard |

## 3. Demo data

`docker compose run --rm seed-demo` ([`tools/demo-seed`](../tools/demo-seed/Program.cs)) builds a
complete demo through the public APIs, signing in exactly as a person and a merchant's server would:

1. Signs in as the PlatformAdmin (password and authenticator code from the secrets volume).
2. Registers and activates **Demo Coffee Roasters** (ZAR and USD).
3. Accepts the owner's invitation (`owner@demo-coffee.test`, a generated password) and issues an
   API key.
4. Adds a webhook endpoint for every event type pointing at the reference sink, and gives the sink
   its signing secret so it verifies every delivery.
5. Takes 16 payments covering every simulated outcome (success, two declines, processor error,
   pending → succeeded, pending → declined), plus one idempotent replay, and waits for the pending
   ones to resolve.
6. Refunds one payment partly and one in full.
7. Runs settlement and pays the batches out; takes three more payments that stay unsettled.
8. Generates today's acquirer statement with one of each discrepancy planted, imports it and runs
   matching, so the reconciliation workspace has an exception of every kind.

It prints the owner's password and the API key once, at the end. Run it again and it reports that
the demo exists and stops. To start over: `docker compose down -v`, then up and seed again.

The seeder runs in the gateway's network namespace so `https://localhost` is Caddy, and it verifies
TLS against Caddy's root certificate fetched from Caddy's admin endpoint (127.0.0.1:2019 in that
namespace); certificate checks are never skipped.

## 4. Container hardening

| Control | Where |
|---|---|
| Non-root users | API, migrate, sink and seeder use the chiseled .NET images (no shell, UID 1654); `web` is unprivileged nginx. `secrets` runs as root in Alpine so it owns the volume, but with every capability dropped, no network and a read-only root filesystem |
| Read-only root filesystem, `/tmp` as tmpfs | `secrets`, `migrate`, `api`, `webhook-sink`, `web`, `seed-demo` |
| All Linux capabilities dropped | the same services |
| `no-new-privileges` | every service |
| No network | `secrets` (`network_mode: none`) |
| Loopback-only ports | every published port |
| Least-privilege database role | the API connects as `payflow_app` (no DDL; append-only tables enforced by triggers) |

Postgres, Redis and Caddy keep their images' default capabilities: their entrypoints switch user
or bind port 443 inside the container.

## 5. Upgrading

```bash
git pull
docker compose up --build -d
```

`secrets` and `migrate` run again first; migrations are forward-only and run before the new API
starts. Data, secrets and Caddy's CA survive in their volumes.

## 6. Backups

Back up two volumes together; one without the other is not a working restore:

- `payflow_pgdata`: the database. Prefer a logical dump while running:
  `docker compose exec -T postgres pg_dump -U payflow_migrator -Fc payflow > payflow.dump`
- `payflow_secrets`: the generated secrets. Without `master_key` the restored webhook secrets are
  unreadable, and without the database passwords the services cannot connect. For example:
  `docker run --rm -v payflow_secrets:/s:ro -v "$PWD":/out alpine tar czf /out/payflow-secrets.tgz -C /s .`

Treat the secrets archive like the secrets themselves: encrypt it and keep it away from the dump.

## 7. Releases

A release is a version tag on `main`:

```bash
git tag -a v1.0.0 -m "PayFlow 1.0.0"
git push origin v1.0.0
```

The [`release`](../.github/workflows/release.yml) workflow then:

1. **Smoke test:** on a clean GitHub Linux runner, starts the stack from the tagged commit with no
   `.env`, waits for readiness, runs `seed-demo` and checks the dashboard over verified HTTPS. This
   is the Phase 10 exit gate, run on every release.
2. **Images:** builds and pushes `payflow-api`, `payflow-web`, `payflow-webhook-sink` and
   `payflow-demo-seed` to `ghcr.io/<owner>/…`, tagged with the version, `major.minor` and the
   commit SHA, with provenance and an SBOM.
3. **GitHub Release:** created with the image list, the run instructions and notes generated from
   the merged pull requests. Tags with a suffix (`v1.1.0-rc.1`) are marked as pre-releases.

## 8. Before running it anywhere else

The Compose file is for one machine. Before exposing PayFlow beyond it:

- **Turn the webhook SSRF guard back on:** remove `Webhooks__AllowHttp` and
  `Webhooks__AllowPrivateNetworks` from the `api` service. They exist only so the API can deliver to
  the sink container over plain HTTP on the private network.
- **Real TLS:** replace `tls internal` in `deploy/caddy/Caddyfile` with a real hostname and certificate
  (Caddy obtains one automatically for a public name), and remove the loopback-only port binding
  on the gateway only.
- **Keep the other ports private:** Postgres, Redis, the API's plain-HTTP port and the sink should
  not be published at all outside development.
- **Use a secrets store:** the volume works for one host; on a cluster, provide the same files from
  Docker Swarm or Kubernetes secrets (the key-per-file layout maps directly).
- **Database:** a managed Postgres with backups and point-in-time recovery, and a disk that can
  sustain the WAL sync rate the payment path needs (TESTING.md, "Load test").
- **Telemetry:** set `PAYFLOW_OTLP_ENDPOINT` to your collector and lower
  `PAYFLOW_TRACE_SAMPLE_RATIO`.
- **Do not seed the demo.** Leave the `demo` and `load` profiles out.
