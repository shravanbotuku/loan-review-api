# loan-review-api

> Work in progress. Data is kept in memory, or in PostgreSQL when `DATABASE_HOST` is set. The PostgreSQL code has been
> tested against a PostgreSQL 18 container only; it has not yet run against the real RDS database. Nothing has been deployed to a cluster, and nothing here is a measured result.

Staff review API and web console of the synthetic loan-review application (.NET 10, ASP.NET Core minimal API). The only
service of the application with an ingress (staff, over the VPN). All data is synthetic.

Part of a synthetic lending example on a multi-team EKS platform. Related repos:
`eks-platform-infra` (cloud and cluster) and `eks-platform-gitops` (platform services, policies, tenancy).

## What it does

| Path | Who calls it | What |
|---|---|---|
| `POST /internal/v1/applications` | loan-portal `applications-api` | Submit an application; answers `202` with `applicationId` |
| `GET /internal/v1/applications/{id}/status` | loan-portal `status-api` | Latest status (`submitted`, `approved`, `rejected`) |
| `GET /v1/applications[?status=]` | staff | The review queue, oldest first (default: waiting for a decision) |
| `GET /v1/applications/{id}` | staff | One application |
| `POST /v1/applications/{id}/decision` | staff | Approve or reject, with a reason |
| `GET /staff`, `GET /staff/applications/{id}`, `POST /staff/applications/{id}/decision` | staff, in a browser | The review console (see below) |
| `GET /` | staff | Redirects to `/staff` |
| `/healthz`, `/readyz`, `/metrics` | Kubernetes, Prometheus | Liveness, readiness, Prometheus text |

The full contract is [openapi.yaml](openapi.yaml). `/internal/...` is never routed by the staff ingress
(the load balancer answers 404 itself); only loan-portal's two API services may reach it, by network policy.
The load balancer's path match is case sensitive but the service's routing is not, so the service also answers `404` to any
`/internal` or `/metrics` request, in any letter case, that carries `X-Forwarded-For` (the load balancer always adds it;
in-cluster callers and Prometheus do not).

It calls two services in its own namespace:

- `decision-engine`, `POST /v1/score`: a score as advice for the reviewer. If it does not answer, the
  application is still accepted, without a score.
- `audit`, `POST /v1/events`: who did what. A submission is recorded best effort. A **decision** is
  recorded first and only stands if audit accepted it; otherwise it is undone and staff get a `503`.

Every outbound call has a 2 second timeout per try and at most 2 retries (timeouts, no answer, 5xx).
Both calls are safe to repeat: scoring is a pure calculation, and audit stores each `eventId` once.
`/readyz` never calls another service, so a service being down does not take the queue out of rotation.

## Staff console (web UI)

Open `/staff` (or just `/`) in a browser on the same port as the API. The console is called "Fernbrook Lending, Staff console"
(a made-up lender name; the customer site in `loan-portal-web` uses the same one).

- **Queue** (`/staff`): a table of applications with a status filter (Submitted, Approved, Rejected), showing submitted time,
  applicant, amount in dollars, term, purpose, score and recommendation from decision-engine. An empty queue shows a message.
  Decided lists also show who decided and when. On phones and tablets each row becomes a card.
- **Detail** (`/staff/applications/{id}`): all fields, score and recommendation, status, and for a decided application the reason,
  who decided and when. The **audit trail** is read from the audit service (`GET /v1/events?applicationId=`); if audit does not
  answer, the page says so instead of failing.
- **Decision form**: reviewer name (free text, at most 64 characters) and a reason (required, at most 500 characters), then
  **Approve** or **Reject**. It uses the same code as `POST /v1/applications/{id}/decision`, so a decision is only kept if audit
  recorded it. The page shows a success message, a **409** page when someone decided first (it says who), and a **503** page when audit
  is down (nothing was changed, and what you typed stays in the form). Field errors are shown next to the field.

How it is built, in short: the pages are plain server-rendered HTML written in `src/Api/StaffUi.cs`, with **no JavaScript** (the form is a normal
HTML form) and one stylesheet, `src/Api/Ui/staff.css`, compiled into the program as an embedded resource, so the container needs no extra
files and writes nothing at run time. Every piece of text from outside (names, purposes, reasons, audit events) is HTML-escaped. The
pages send a strict Content-Security-Policy (`default-src none; style-src self; form-action self; ...`) plus `nosniff`, no framing, no
referrer and no caching; the form refuses posts that a browser marks as coming from another site. Light and dark themes follow the browser setting.
The UI is not under `/internal/`, so the staff ingress can route it, and the JSON API, probes and `openapi.yaml` are unchanged.

## How it stores data

Two stores, chosen at start-up by one setting:

- **`DATABASE_HOST` not set**: applications are kept in memory (lost on restart, one copy per pod). This is how it runs on a laptop.
- **`DATABASE_HOST` set**: applications are kept in PostgreSQL. The service never falls back to memory: if the database cannot be
  reached, the pod stays not ready and tries again every 5 seconds (it does not crash).

In PostgreSQL the service uses the schema `api` (named after the service; infrastructure creates it and the database user `api` owns it).
At start-up the service creates its own tables there if they are missing:

| Table | Holds |
|---|---|
| `api.applications` | one row per application: applicant, amount (cents), term, purpose, submitted time, score and recommendation |
| `api.decisions` | at most one row per application (the primary key): approved or rejected, reason, reviewer, time |

An application with no row in `decisions` is `submitted`. A decision is one `INSERT` that only adds a row if the application exists
and has no decision yet, so two reviewers cannot both decide. The `INSERT` stays inside an open transaction while the audit service is called (at most 8 seconds in all), and the transaction is committed only if audit recorded the decision; otherwise it is rolled back. So no one ever sees a decision that audit does not have, and a pod that is killed in between leaves nothing behind (PostgreSQL rolls the transaction back). A second reviewer for the same application waits for the first, then gets "already decided", or succeeds if the first was rolled back; after 10 seconds it gets `503` "another decision is in progress". While it waits, a decision holds one of the 5 pooled connections.
Every value in a SQL statement is a parameter; no SQL is built from text that came from a request.

Several pods can start at the same moment: the table creation runs in one transaction that first takes a PostgreSQL advisory lock,
so the pods do it one after the other, and `CREATE ... IF NOT EXISTS` makes every run after the first do nothing.

The connection pool is small (at most 5 connections per pod), because the database is a `db.t4g.micro` and every pod has its own pool.
`/healthz` (liveness) never touches the database. `/readyz` (readiness) is `503` until the tables exist, and then answers `200` only
while a `SELECT 1` succeeds within 2 seconds.

## How it signs in to the database

In the cluster there is no database password. The service signs in as the PostgreSQL user `api` with an **RDS IAM token**:

1. The token is a signed URL made **on the pod** by the AWS SDK for .NET (`RDSAuthTokenGenerator`) from the pod's own AWS credentials.
   Nothing is sent to AWS to make it. The credentials come from the SDK's standard lookup, which includes EKS Pod Identity
   (`AWS_CONTAINER_CREDENTIALS_FULL_URI` and `AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE`).
2. A token is valid for 15 minutes. Npgsql's *periodic password provider* makes a new one every 10 minutes (and retries every 5 seconds if
   making one fails), and every **new** connection signs in with the latest one. A connection that is already open stays open when its token expires.
3. The connection uses TLS with **full verification** (`SSL Mode=VerifyFull`): the server certificate must chain to the CA file in `DATABASE_CA_FILE`
   (the AWS RDS certificate bundle, mounted by the platform) **and** match the host name in `DATABASE_HOST`.
4. The token is never logged. Start-up errors name the missing setting only.

| Variable | Meaning |
|---|---|
| `DATABASE_HOST`, `DATABASE_PORT` (default 5432), `DATABASE_NAME`, `DATABASE_USER` | where to connect and as whom (set by the platform) |
| `DATABASE_CA_FILE` | the certificate bundle used to check the server (set by the platform) |
| `AWS_REGION` | needed to sign the token (set by the platform) |
| `DATABASE_PASSWORD` | **local runs and tests only**; the platform never sets it. With it, no token is made |

If `DATABASE_HOST` is set but `DATABASE_CA_FILE` and `AWS_REGION` are missing (and there is no `DATABASE_PASSWORD`), the service refuses to start:
that is a wrong setting, not a database that is merely not up yet. A local run with `DATABASE_PASSWORD` and no `DATABASE_CA_FILE` uses no TLS.

## Run it locally

You need the .NET 10 SDK. From the repository root:

```bash
dotnet test --project tests/Api.Tests
ASPNETCORE_HTTP_PORTS=8080 dotnet run --project src/Api
```

Without settings, data is in memory, and `decision-engine` and `audit` are replaced by built-in stand-ins (every application scores
50, "manual-review"; audit events are only logged). To use real ones, set `DECISION_ENGINE_URL` and
`AUDIT_URL` (in the cluster the values in `loan-review-deploy` do this).

**With PostgreSQL.** Start a PostgreSQL 18 (needs Docker). The user must be called `api`, because the service uses the schema `api`,
and the schema must exist (infrastructure makes it in the cluster; here you make it once). The password is for this throw-away container only.

```bash
docker run -d --name loan-review-db -p 127.0.0.1:5432:5432 \
  -e POSTGRES_USER=api -e POSTGRES_PASSWORD=local-only -e POSTGRES_DB=loan_review \
  postgres:18-alpine@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5
docker exec loan-review-db psql -U api -d loan_review -c 'CREATE SCHEMA IF NOT EXISTS api'
```

Then set the variables in the same shell and run the tests (the PostgreSQL tests run instead of being skipped) or the service:

```bash
export DATABASE_HOST=127.0.0.1 DATABASE_PORT=5432 DATABASE_NAME=loan_review DATABASE_USER=api DATABASE_PASSWORD=local-only
dotnet test --project tests/Api.Tests
ASPNETCORE_HTTP_PORTS=8080 dotnet run --project src/Api
```

Without the `DATABASE_` variables the PostgreSQL tests are reported as skipped and `dotnet test` still passes. Stop the database with
`docker rm -f loan-review-db`. (`scripts/check.sh` starts its own PostgreSQL container for the tests and removes it afterwards.)

```bash
curl -s -X POST localhost:8080/internal/v1/applications -H 'content-type: application/json' \
  -d '{"applicant":{"name":"Test Person","email":"test@example.com"},"amount":2500000,"termMonths":36,"purpose":"car"}'
curl -s localhost:8080/v1/applications
curl -s -X POST localhost:8080/v1/applications/<id>/decision -H 'content-type: application/json' \
  -d '{"decision":"approved","reason":"income verified","reviewer":"reviewer-1"}'
```

Then open <http://localhost:8080/staff> in a browser to review and decide in the console.

## Layout

- `src/Api`: the service (`Program.cs` wiring and request middleware, `Endpoints.cs`, `Downstream.cs` calls out,
  `ApplicationStore.cs` the store interface and the in-memory store, `PostgresApplicationStore.cs` the PostgreSQL store and table creation, `DatabaseSettings.cs` connection settings and the IAM token, `Decisions.cs` the approve/reject rules, `StaffUi.cs` the staff pages, `Ui/staff.css`,
  `Metrics.cs`, `Validation.cs`, `Models.cs`).
- `tests/Api.Tests`: unit and in-memory endpoint tests, and PostgreSQL tests (`PostgresTests.cs`, skipped when no database is configured).
- `Dockerfile`: multi-stage, base images pinned by digest, chiseled runtime (no shell), user 10001, port 8080,
  works with a read-only root filesystem. Multi-arch (amd64, arm64) by cross-publishing.
- Deployment values for the platform chart are not in this repo: they live in `loan-review-deploy` (folder `api/`).

## Logs and metrics

One JSON object per line on stdout. Each request is logged with method, route pattern, status and duration, and
carries a request id (`X-Request-Id` from the caller if it is safe, else a new one; passed on to outbound calls and
returned in the response). Names, emails and reasons are never logged. `/metrics` has request counts and
duration sums per route, outbound call outcomes, and counts of submissions and decisions.

## Build and release

The workflow is [.github/workflows/ci.yml](.github/workflows/ci.yml); the shared checks are in [scripts/check.sh](scripts/check.sh) (needs Docker with buildx: `bash scripts/check.sh`).

- **Pull request** (job `ci`): tests (`dotnet test`, run inside the .NET SDK image named in the `Dockerfile`, on a throw-away copy of the repo, against a PostgreSQL 18 container that the script starts and removes; the script fails if any test was skipped), then the image is built for `linux/amd64` and `linux/arm64` and each is scanned with Trivy; any HIGH or CRITICAL finding that has a fix available fails the job (findings with no fix yet are ignored). Nothing is pushed and the job never logs in to AWS.
- **Main** (job `release`, on push or a manual run): the same checks, then a login to AWS with GitHub OIDC (no stored keys), and a push of one multi-platform image to the ECR repository `loan-review-api` in us-east-1. If the tag already exists in ECR the job stops without pushing. The job summary shows the digest of the pushed image index.
- **Tag**: `git-<full commit sha>`, one per commit and nothing else (no `latest`). Tags are immutable in ECR.
- **Not done yet**: image signing, an SBOM, and writing the digest into the deploy repository. The workflow has run on `main` and pushed an image to ECR; nothing has been deployed to a cluster.

## Known limits

- Without `DATABASE_HOST`, data is in memory: lost on restart, and each pod has its own copy (with two or more pods, a status can
  differ between pods). Run one pod until the database is in use.
- Not yet proven against the real database: the IAM sign-in, the certificate check against the RDS bundle, the Pod Identity
  credentials, and several pods starting together on RDS. The tests cover the same code against a plain PostgreSQL 18 container
  (and, by hand, a TLS-enabled one: wrong host name and wrong CA were refused).
- If audit recorded a decision event but the database commit then fails (for example the connection drops at that moment), audit holds an event for a decision that was not saved. That is the safer direction, and the reviewer gets an error and can decide again. Without a database (in memory) a pod that is killed loses its decisions anyway.
- The tables are created by the service itself, with no migration tool. A later change to a table needs a new step in the start-up code.
- The review queue returns every matching application, with no paging.
- **The staff console has no login.** Anyone who can reach this service can approve or reject; the only gate is the internal load
  balancer, reachable over the Client VPN. (The page footer says the same.) Because of that, the form only checks that a post comes
  from the console itself, not who the person is.
- No authentication. Service-to-service protection is network policy only; staff access is the VPN only.
  `reviewer` in a decision is free text. Mutual TLS or signed tokens and a staff login are later work.
- A submission has no idempotency key: a caller that retries a submit may create two applications.
- No SBOM and no chart policy check in CI yet.
