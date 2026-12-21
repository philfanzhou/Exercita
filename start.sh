#!/usr/bin/env bash
set -euo pipefail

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
  -e Database__Name -e ConnectionStrings__Default -e StudentService__Url \
  "${IMAGE_NAME:-exercita:local}"
