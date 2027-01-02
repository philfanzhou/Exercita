# Exercita

Exercita is a self-hosted .NET 10 service for assigning homework to students, collecting submissions, grading and annotating work, and tracking periodic check-ins. It exposes an internal HTTP API on port 5009 and owns its PostgreSQL database. The calling portal authenticates users and authorizes their access.

## Run locally

Use an empty development database on PostgreSQL 15. The Host initializes the schema at startup. The following example reads a connection string from the environment and starts the complete service.

```bash
export ConnectionStrings__Default='Host=localhost;Database=exercita_dev;Username=postgres;Password=YOUR_LOCAL_PASSWORD'
dotnet run --project src/Host/Exercita.Host.csproj
curl --fail http://localhost:5009/
```

Run the service on a trusted network. For assignment-image cleanup, set `StudentService__Url` to the Student API reachable by the Host. Existing installations can continue to load their settings from Consul. See the [deployment guide](docs/development/Deployment.md) for Docker and configuration.

## Build and test

```bash
dotnet build src/Exercita.sln -c Release
dotnet test src/Exercita.sln -c Release --no-build
docker build -f src/Host/Dockerfile -t exercita:local .
```

The PostgreSQL regression tests require `HOMEWORK_REFERENCE_TEST_CONNECTION` to point to a disposable PostgreSQL 15 instance with permission to create databases. The two core integration tests additionally require `PRACTICE_TEST_RENDERER` (installed `src/Host/renderer` dependencies, Chromium and Noto CJK fonts) and, for the re-practice flow, `PRACTICE_TEST_S3` (disposable MinIO endpoint; credentials `minioadmin`/`minioadmin`, the test creates the `practice` bucket). CI runs ordinary tests and PostgreSQL regressions in `build-and-test`, runs the core tests with disposable PostgreSQL, MinIO and renderer in `practice-integration`, and lets `test-report-gate` reject any skipped, missing, duplicated, corrupted or stale test report before checking the built container's HTTP response. See [测试规范](docs/development/Testing.md) for the verification boundaries and local commands.

## Origin and compatibility

The service was extracted from `src/services/ruoyu.homework` at Ruoyu.Study commit `4181bb6431561bb4be85d3acb09f75463b44a062`. Existing integrations retain their HTTP routes, payloads, error codes, Consul configuration keys, database name and schema initialization. The established log label and root response are also preserved.

- [Documentation index](docs/README.md)
- [Domain vocabulary](CONTEXT.md)
- [Reporting a vulnerability](SECURITY.md)
- [MIT license](LICENSE)

Version tags such as `v1.2.3-rc.1` trigger full CI, a multi-platform GHCR image with an SBOM and a GitHub build provenance attestation, followed by a GitHub Release. Stable tags also update the stable image aliases. To verify a published image by digest, run `gh attestation verify oci://ghcr.io/philfanzhou/exercita@sha256:<digest> --repo philfanzhou/Exercita`.
