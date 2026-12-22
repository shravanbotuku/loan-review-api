# syntax=docker/dockerfile:1

# Build stage runs on the builder's own CPU ($BUILDPLATFORM) and cross-publishes for the target ($TARGETARCH),
# so the arm64 image is not built under emulation. The result is a framework-dependent publish
# (the .NET runtime comes from the final image below).
# Both base images are pinned by digest (the multi-arch index, so amd64 and arm64 both resolve).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ARG TARGETARCH
WORKDIR /src
# Restore first, from the project file alone: this layer is reused until the packages change.
COPY global.json ./
COPY src/Api/Api.csproj src/Api/
RUN dotnet restore src/Api --os linux -a "$TARGETARCH"
COPY src/Api src/Api
RUN dotnet publish src/Api -c Release --os linux -a "$TARGETARCH" --no-restore --no-self-contained -o /app

# Chiseled image: no shell, no package manager, non-root by default.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb
WORKDIR /app
COPY --from=build /app ./
# The staff console stylesheet is embedded in the program (src/Api/Ui/staff.css), so there are no static files to copy.
# 8080: the port the chart's Service and probes expect. Diagnostics off: it would open a socket file in /tmp for no gain here.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0
# A numeric user, as the chart's pod security settings require. The service writes no files, so a read-only root filesystem works.
USER 10001
EXPOSE 8080
ENTRYPOINT ["/app/loan-review-api"]
