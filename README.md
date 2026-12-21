# loan-review-api

> Work in progress. Phase 1: runs offline with data in memory. Nothing here is a measured result,
> and the container image has not been built yet (no Docker on the author's machine so far).

Staff review API of the synthetic loan-review application (.NET 10, ASP.NET Core minimal API). The only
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
| `/healthz`, `/readyz`, `/metrics` | Kubernetes, Prometheus | Liveness, readiness, Prometheus text |

The full contract is [openapi.yaml](openapi.yaml). `/internal/...` is never routed by the staff ingress
(the load balancer answers 404 itself); only loan-portal's two API services may reach it, by network policy.

It calls two services in its own namespace:

- `decision-engine`, `POST /v1/score`: a score as advice for the reviewer. If it does not answer, the
  application is still accepted, without a score.
- `audit`, `POST /v1/events`: who did what. A submission is recorded best effort. A **decision** is
  recorded first and only stands if audit accepted it; otherwise it is undone and staff get a `503`.

Every outbound call has a 2 second timeout per try and at most 2 retries (timeouts, no answer, 5xx).
Both calls are safe to repeat: scoring is a pure calculation, and audit stores each `eventId` once.
`/readyz` never calls another service, so a service being down does not take the queue out of rotation.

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

## Layout

- `src/Api`: the service (`Program.cs` wiring and request middleware, `Endpoints.cs`, `Downstream.cs` calls out,
  `ApplicationStore.cs` in-memory data, `Metrics.cs`, `Validation.cs`, `Models.cs`).
- `tests/Api.Tests`: unit and in-memory endpoint tests.
- `Dockerfile`: multi-stage, base images pinned by digest, chiseled runtime (no shell), user 10001, port 8080,
  works with a read-only root filesystem. Multi-arch (amd64, arm64) by cross-publishing.
- Deployment values for the platform chart are not in this repo: they live in `loan-review-deploy` (folder `api/`).

## Logs and metrics

One JSON object per line on stdout. Each request is logged with method, route pattern, status and duration, and
carries a request id (`X-Request-Id` from the caller if it is safe, else a new one; passed on to outbound calls and
returned in the response). Names, emails and reasons are never logged. `/metrics` has request counts and
duration sums per route, outbound call outcomes, and counts of submissions and decisions.

## Known limits (phase 1)

- Data is in memory: lost on restart, and each pod has its own copy (with two or more pods, a status can differ
  between pods). PostgreSQL arrives in phase 2.
- No authentication. Service-to-service protection is network policy only; staff access is the VPN only.
  `reviewer` in a decision is free text. Mutual TLS or signed tokens and a staff login are later work.
- A submission has no idempotency key: a caller that retries a submit may create two applications.
- No CI workflow for build, tests, image scan or SBOM yet; only the repository security check runs.
