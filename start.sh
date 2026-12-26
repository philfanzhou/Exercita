#!/usr/bin/env bash
set -euo pipefail

# Validate the optional per-replica budget before touching a running container.
pool_args=()
if [[ -n ${Database__Pool__MaximumSize+x} ]]; then
  if [[ ! $Database__Pool__MaximumSize =~ ^[1-9][0-9]{0,8}$ ]]; then
    echo "Database__Pool__MaximumSize must be a positive integer (up to nine digits)." >&2
    exit 2
  fi
  pool_args+=(-e Database__Pool__MaximumSize)
fi
if [[ -n ${Database__Pool__MinimumSize+x} ]]; then
  if [[ ! $Database__Pool__MinimumSize =~ ^(0|[1-9][0-9]{0,8})$ ]] ||
     (( Database__Pool__MinimumSize > ${Database__Pool__MaximumSize:-100} )); then
    echo "Invalid Database__Pool__MinimumSize for the selected budget." >&2
    exit 2
  fi
  pool_args+=(-e Database__Pool__MinimumSize)
fi
if [[ -n ${Database__ApplicationName:-} ]]; then
  pool_args+=(-e Database__ApplicationName)
fi

# Build locally or set IMAGE_NAME to the released image pinned by digest.
docker run -d \
  --name "${CONTAINER_NAME:-exercita}" \
  --restart unless-stopped \
  --log-opt max-size="${CONTAINER_LOG_MAX_SIZE:-20m}" \
  --log-opt max-file="${CONTAINER_LOG_MAX_FILE:-3}" \
  -p "${BIND_ADDRESS:-127.0.0.1}:${PORT:-5009}:5009" \
  -e TZ="${TZ:-Asia/Shanghai}" \
  -e Repractice__CatalogLayoutKey \
  -e CONSUL_HTTP_ADDR -e CONSUL_TOKEN -e CONSUL_KV_PREFIX \
  -e Worksheets__Storage__Endpoint -e Worksheets__Storage__Bucket -e Worksheets__Storage__Region \
  -e Worksheets__Storage__AccessKey -e Worksheets__Storage__SecretKey -e Worksheets__ImageOrigins \
  "${pool_args[@]}" \
  -e Database__Name -e ConnectionStrings__Default -e StudentService__Url \
  "${IMAGE_NAME:-exercita:local}"
