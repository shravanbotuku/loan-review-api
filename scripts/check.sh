#!/usr/bin/env bash
# The checks shared by pull requests and main: unit tests, then build both images
# (amd64 and arm64) and scan each one with Trivy. Needs docker with buildx.
# It never logs in to AWS and never pushes. Run it with: bash scripts/check.sh
set -euo pipefail

# Trivy runs from a container pinned by digest, so no extra GitHub Action is needed.
# Dependabot does not see this line: update the version and digest by hand.
TRIVY_IMAGE="ghcr.io/aquasecurity/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36"
BUILDER="ci-builder"
IMAGE="loan-review-api"

cd "$(dirname "$0")/.."

# 1. Unit tests, inside the same .NET SDK image the Dockerfile uses (the runner's SDK may differ;
# global.json pins the SDK version). Taking the name from the Dockerfile keeps one pin, which Dependabot keeps current.
# The repo is mounted read-only and copied inside the container, because dotnet writes bin/ and obj/
# while it builds. Nothing is written to the checkout, so the Docker build context stays clean.
sdk_image=$(grep -m1 -o 'mcr.microsoft.com/dotnet/sdk:[^ ]*@sha256:[0-9a-f]*' Dockerfile)
echo "Unit tests with ${sdk_image%%@*}"
docker run --rm -v "$PWD:/repo:ro" -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 "$sdk_image" bash -c '
  set -euo pipefail
  mkdir /work
  tar -C /repo --exclude=./.git --exclude=./scan --exclude=bin --exclude=obj -cf - . | tar -C /work -xf -
  cd /work
  dotnet test --project tests/Api.Tests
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
  docker run --rm -v "$PWD/scan:/scan:ro" "$TRIVY_IMAGE" image \
    --input "/scan/$arch.tar" --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 --no-progress
done
