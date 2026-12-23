#!/usr/bin/env bash
# The checks shared by pull requests and main: unit tests (including the PostgreSQL ones, against a real
# PostgreSQL 18 started here), then build both images (amd64 and arm64) and scan each one with Trivy.
# Needs docker with buildx. It never logs in to AWS and never pushes. Run it with: bash scripts/check.sh
set -euo pipefail

# Trivy runs from a container pinned by digest, so no extra GitHub Action is needed.
# Dependabot does not see this line: update the version and digest by hand.
TRIVY_IMAGE="ghcr.io/aquasecurity/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36"
# PostgreSQL for the tests, the same major version as the RDS database. Pinned by digest (the multi-arch index).
# Dependabot does not see this line either: update the version and digest by hand.
POSTGRES_IMAGE="postgres:18-alpine@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5"
BUILDER="ci-builder"
IMAGE="loan-review-api"

cd "$(dirname "$0")/.."

# The folder docker mounts. In Git Bash on Windows docker needs a drive path (G:/projects/x), and Git Bash must
# not rewrite the other paths in the docker commands. On Linux (the CI runner) this is just the current folder.
repo="$PWD"
if command -v cygpath > /dev/null; then
  repo="$(cygpath -m "$PWD")"
  export MSYS_NO_PATHCONV=1
fi

# 1. Tests. First a throw-away PostgreSQL on a private docker network, so the test container can reach it by name.
# The password is only for this container, which lives for the length of this script and has no published port.
network="loan-review-test-$$"
database="loan-review-test-db-$$"
cleanup() {
  docker rm -f "$database" > /dev/null 2>&1 || true
  docker network rm "$network" > /dev/null 2>&1 || true
}
trap cleanup EXIT
docker network create "$network" > /dev/null
docker run -d --name "$database" --network "$network" \
  -e POSTGRES_USER=api -e POSTGRES_PASSWORD=test-only -e POSTGRES_DB=loan_review "$POSTGRES_IMAGE" > /dev/null
# Ask over TCP (-h): while the image sets itself up, its temporary server only listens on a socket and would say "ready" too early.
for _ in $(seq 1 60); do
  docker exec "$database" pg_isready -h 127.0.0.1 -U api -d loan_review -q && break
  sleep 1
done
docker exec "$database" pg_isready -h 127.0.0.1 -U api -d loan_review

# The tests run inside the same .NET SDK image the Dockerfile uses (the runner's SDK may differ;
# global.json pins the SDK version). Taking the name from the Dockerfile keeps one pin, which Dependabot keeps current.
# The repo is mounted read-only and copied inside the container, because dotnet writes bin/ and obj/
# while it builds. Nothing is written to the checkout, so the Docker build context stays clean.
# The DATABASE_ variables switch the PostgreSQL tests on. The script then checks that none was skipped,
# so a wrong setting cannot quietly turn them off.
sdk_image=$(grep -m1 -o 'mcr.microsoft.com/dotnet/sdk:[^ ]*@sha256:[0-9a-f]*' Dockerfile)
echo "Tests with ${sdk_image%%@*} and ${POSTGRES_IMAGE%%@*}"
docker run --rm --network "$network" -v "$repo:/repo:ro" \
  -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -e DATABASE_HOST="$database" -e DATABASE_PORT=5432 -e DATABASE_NAME=loan_review -e DATABASE_USER=api -e DATABASE_PASSWORD=test-only \
  "$sdk_image" bash -c '
  set -euo pipefail
  mkdir /work
  tar -C /repo --exclude=./.git --exclude=./scan --exclude=bin --exclude=obj -cf - . | tar -C /work -xf -
  cd /work
  dotnet test --project tests/Api.Tests | tee /tmp/test.log
  grep -q "skipped: 0" /tmp/test.log || { echo "Some tests were skipped; the PostgreSQL tests must run here."; exit 1; }
'

# 2. A builder that can make multi-platform images and keeps its layer cache,
# so the push build later in the workflow reuses what is built here.
docker buildx inspect "$BUILDER" > /dev/null 2>&1 || docker buildx create --name "$BUILDER" --driver docker-container > /dev/null

# 3. Build each platform into the local docker, save it as a file and scan it.
# The scan fails the script on any HIGH or CRITICAL finding that has a fix available.
# --ignore-unfixed skips findings with no fixed version yet (nothing here can fix those); they stay visible in a plain Trivy run.
mkdir -p scan
for arch in amd64 arm64; do
  echo "Build and scan linux/$arch"
  docker buildx build --builder "$BUILDER" --platform "linux/$arch" \
    --provenance=false --sbom=false --load -t "$IMAGE:scan-$arch" .
  docker save -o "scan/$arch.tar" "$IMAGE:scan-$arch"
  docker run --rm -v "$repo/scan:/scan:ro" "$TRIVY_IMAGE" image \
    --input "/scan/$arch.tar" --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 --no-progress
done
