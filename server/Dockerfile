# Base images are pinned by digest so two builds of one commit use the same
# toolchain and runtime. Bump the tag and digest together, e.g.
#   docker buildx imagetools inspect golang:1.27.5-alpine3.25
# and keep the Go version equal to the toolchain line in go.mod.

# --- build: compile the static binaries (CGo-free pure-Go SQLite) ---
FROM golang:1.27.5-alpine3.25@sha256:8a75a689dd0c842764e6df05ff6d8a06fd2c2824f3668352f747bef28e6b39fa AS build
WORKDIR /src
ENV CGO_ENABLED=0 GOFLAGS="-trimpath -mod=readonly" GOTOOLCHAIN=local
# Dependencies come only from the committed go.mod/go.sum: download, then
# verify the module cache against go.sum. Nothing is re-resolved at build time.
COPY go.mod go.sum ./
RUN go mod download && go mod verify
COPY . .
RUN go build -mod=readonly -ldflags="-s -w" -o /out/cleanyfin-api ./cmd/api \
 && go build -mod=readonly -ldflags="-s -w" -o /out/hubctl ./cmd/hubctl

# --- runtime: tiny image, non-root, data on a mounted volume ---
FROM alpine:3.25@sha256:deacde40308b959536d03736c06b3d40e090189155a25fe244ec5c606cf9dc2e
RUN adduser -D -u 10001 app && mkdir -p /data && chown app:app /data
COPY --from=build /out/cleanyfin-api /out/hubctl /usr/local/bin/
USER app
ENV CLEANYFIN_ADDR=":8080" CLEANYFIN_DB="/data/cleanyfin.db"
EXPOSE 8080
VOLUME ["/data"]
HEALTHCHECK --interval=30s --timeout=3s --start-period=5s \
  CMD wget -qO- http://127.0.0.1:8080/healthz >/dev/null 2>&1 || exit 1
ENTRYPOINT ["cleanyfin-api"]
