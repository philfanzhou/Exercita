# Deployment

The Host serves HTTP/1 on port 5009. A trusted portal handles authentication, authorization and caller identity. Keep the Host on an internal network.

Kestrel binds port 5009 in code. The image clears the inherited `ASPNETCORE_HTTP_PORTS` setting. Map the desired host port to container port 5009 and leave `ASPNETCORE_HTTP_PORTS` and `ASPNETCORE_URLS` unset when starting the container.

The Host caps a request body at 16 MiB, concurrent connections at 1024 and upgraded connections at 16 in code. A larger body is rejected with `413`. Database concurrency is bounded by the Npgsql pool, not by the connection cap.

## Question-bank worksheet storage and rendering

Provision a private SeaweedFS S3 bucket. Set `Worksheets:Storage:Endpoint`, `Bucket`, `AccessKey` and `SecretKey` under the same storage section. The endpoint must be an absolute URL with its scheme, such as `http://172.17.0.1:8333`: the S3 client rejects `host:port` alone, so the first worksheet upload, download or cleanup would fail. The optional `Region` defaults to `us-east-1`. The service account needs read, write and delete access to `homework/worksheets/`. Configure `Worksheets:ImageOrigins` with a comma-separated list of trusted catalog image origins. The browser receives files only through the portal. Back up both PostgreSQL and the bucket. Cleanup removes expired unpublished previews and deleted assignments' objects.

The host image includes Node, Chromium, KaTeX and CJK fonts. For a source checkout run `npm ci --prefix src/Host/renderer`, install a compatible Chromium browser and configure `Worksheets:RendererPath` to the renderer directory and `Worksheets:Chromium` to the browser executable. Verify a preview containing a formula and an image, then compare the student download with the preview.

## Container

From the repository root:

```bash
docker build -f src/Host/Dockerfile -t exercita:local .
# Export a connection string reachable from the container, or configure Consul.
export ConnectionStrings__Default='Host=postgres.example.internal;Database=exercita_dev;Username=exercita;Password=YOUR_DB_PASSWORD'
./start.sh
curl --fail http://127.0.0.1:5009/
```

The helper creates a container named `exercita` and publishes to loopback by default. Set `BIND_ADDRESS` to a trusted interface and `PORT` to the desired host port for cross-host access. Set `IMAGE_NAME` to select a previously built image or a published GHCR digest. Supply a distinct `CONTAINER_NAME` and available port when running an isolated rehearsal. Docker reports an error if the name or port is already occupied.

## Configuration

| Setting | Purpose |
| --- | --- |
| `CONSUL_HTTP_ADDR`, `CONSUL_TOKEN` | Consul address (host:port) and optional ACL token. Consul KV is read during startup. |
| `CONSUL_KV_PREFIX` | Shared configuration prefix, default `config/ruoyu`. The Host reads KV without registering in the service catalog. |
| `CONSUL_CACHE_DIR` | Local Consul cache, default `./data/consul`. Protect the directory when persisting it. |
| `PostgreSql:Host/Port/Username/Password`, `Database:Name` | Shared PostgreSQL credentials and service-owned database name. The existing default name is `ruoyu_study_homework`. |
| `ConnectionStrings__Default` | Fallback PostgreSQL connection string when shared settings are unavailable. |
| `StudentService__Url` | Learner history reads only. |
| `HomeworkImages__Key` | Private random credential shared with the two portal APIs, at least 32 characters. See [image migration](../modules/Homework/ImageStorage.md). |
| `HomeworkService:Url` | Endpoint configured on the calling portals. The service listens on port 5009 inside its container. |

In the Study deployment, shared settings come from `config/ruoyu/shared.json` and endpoint configuration from `config/ruoyu/service-endpoints.json`. The existing Consul identity and log label are `Ruoyu.Study.Homework`. Retain the same credentials, database, cache and consumer endpoint when replacing the legacy binary. Restart affected portals if their startup configuration changes.

## Existing data

The startup initializer applies the existing Homework schema and upgrade logic. Keep the normal database backup and restore procedure for upgrades.

- The annotation upgrade copies the current revision document into the annotation, populates its edit token and last teacher, then removes the superseded revision table and pointer columns.
- The grading upgrade adds the grading type, maximum score and grade value. Historical normal assignments default to points out of 100, with existing scores copied to the new value. The legacy score column is retained.
- The historical storage-reference snapshot cleanup still runs. The regression suite exercises the old schema and repeated initialization.
- For assignment images, see [attachment storage and rollout](../database/tables/homework_attachment.md#upgrade-and-rollout). Validate Host readiness before switching caller traffic.

## Pool budget in the launch script

Export `Database__Pool__MaximumSize`, `Database__Pool__MinimumSize` and
`Database__ApplicationName` per service before calling `start.sh`.
For example, a maximum of 6 and minimum of 0 allow one pooled data source per
replica to use up to six physical sessions. Include all replicas and rollout
overlap in the server budget. The script accepts positive maxima and nonnegative
minima in decimal without leading zeros (up to nine digits). Set both together.
Confirm pooling is enabled and inspect the effective settings at startup and in
`pg_stat_activity`. Unset these variables and recreate the container with its
previous configuration to roll back.

The script also passes through the optional `Database__Pool__IdleLifetimeSeconds`
and `Database__Pool__PruningIntervalSeconds`. Use positive decimal integers up
to nine digits. Configure them together, for example 60 and 5. The idle lifetime
must cover the pruning interval. Verify session counts and connection checkout
latency after a burst. Restore the previous settings to roll back.

## Optional download concurrency

When large downloads contend with interactive writes on a shared storage node,
set `Oss__DownloadConcurrency` to a positive integer from 1 to 9999 before
running `start.sh`. This sets `Oss:DownloadConcurrency`. Omit the setting
to keep the previous unlimited behavior.

The per-instance limit applies to S3 worksheet downloads while streaming PDFs to clients. Digest-verified internal reads, writes and deletes are unchanged.
Waiting callers can cancel. Budget all replicas together. A lower limit can
increase download latency. Compare download throughput and P95 with edit
and CRUD P95 under concurrent load before retaining a value. To roll back,
remove the setting and restart the service.
