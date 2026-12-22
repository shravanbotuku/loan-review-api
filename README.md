# loan-review-api

> Work in progress. Phase 1: runs offline with data in memory. Nothing here is a measured result,
> and the container image has not been built yet (no Docker on the author's machine so far).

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

## Run it locally

You need the .NET 10 SDK. From the repository root:

```bash
dotnet test --project tests/Api.Tests
ASPNETCORE_HTTP_PORTS=8080 dotnet run --project src/Api
```

Without settings, `decision-engine` and `audit` are replaced by built-in stand-ins (every application scores
50, "manual-review"; audit events are only logged). To use real ones, set `DECISION_ENGINE_URL` and
`AUDIT_URL` (in the cluster the values in `loan-review-deploy` do this).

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
  `ApplicationStore.cs` in-memory data, `Decisions.cs` the approve/reject rules, `StaffUi.cs` the staff pages, `Ui/staff.css`,
  `Metrics.cs`, `Validation.cs`, `Models.cs`).
- `tests/Api.Tests`: unit and in-memory endpoint tests.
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

- **Pull request** (job `ci`): unit tests (`dotnet test`, run inside the .NET SDK image named in the `Dockerfile`, on a throw-away copy of the repo), then the image is built for `linux/amd64` and `linux/arm64` and each is scanned with Trivy; any HIGH or CRITICAL finding that has a fix available fails the job (findings with no fix yet are ignored). Nothing is pushed and the job never logs in to AWS.
- **Main** (job `release`, on push or a manual run): the same checks, then a login to AWS with GitHub OIDC (no stored keys), and a push of one multi-platform image to the ECR repository `loan-review-api` in us-east-1. If the tag already exists in ECR the job stops without pushing. The job summary shows the digest of the pushed image index.
- **Tag**: `git-<full commit sha>`, one per commit and nothing else (no `latest`). Tags are immutable in ECR.
- **Not done yet**: image signing, an SBOM, and writing the digest into the deploy repository. The workflow has not run yet, so none of the above has been tried in CI.

## Known limits (phase 1)

- Data is in memory: lost on restart, and each pod has its own copy (with two or more pods, a status can differ
  between pods). PostgreSQL arrives in phase 2.
- **The staff console has no login.** Anyone who can reach this service can approve or reject; the only gate is the internal load
  balancer, reachable over the Client VPN. (The page footer says the same.) Because of that, the form only checks that a post comes
  from the console itself, not who the person is.
- No authentication. Service-to-service protection is network policy only; staff access is the VPN only.
  `reviewer` in a decision is free text. Mutual TLS or signed tokens and a staff login are later work.
- A submission has no idempotency key: a caller that retries a submit may create two applications.
- The image build, scan and push workflow is new and has not run yet; no SBOM and no chart policy check in CI yet.
