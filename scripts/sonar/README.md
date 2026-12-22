# Local SonarQube analysis

Two scripts that do the same thing, one per platform. They run a full SonarQube analysis of this repository against a SonarQube
on your own machine: build, **all** tests (unit and integration) with coverage, and the upload of the results.

| File | For |
|---|---|
| `analysis_mac.sh` | Linux, macOS (bash) |
| `analysis_win.ps1` | Windows (PowerShell 7; also works with `pwsh` on macOS/Linux) |

The CI does not use them (CI gates coverage with `scripts/ci-detector/ci-check-coverage.py`). They are for looking at the code quality dashboard
while you work.

## What you need

- **A running SonarQube** at `http://localhost:9002`. Start it with the compose file of this repository (it needs the
  `infra-postgres` container and the `local.infrastructure-network` network of your local infrastructure):

  ```bash
  docker compose -f docker/sonarqube.compose.yml up -d
  ```

  The first start takes about a minute. Log in at `http://localhost:9002` (`admin` / `admin` on a fresh install; SonarQube asks you to
  change the password).
- **A token.** In SonarQube: *My Account > Security > Generate Tokens* (type *User token*). Treat it like a password and never
  commit it. Keep it in `scripts/sonar/.env` (next to the scripts; copy `.env.example` and fill in `SONAR_TOKEN=`). Git ignores
  `*.env` files, so it is never uploaded. A variable already set in your shell wins over the file.
- **Docker running**, because the integration tests start their services (RabbitMQ, Kafka, Redis, MongoDB, PostgreSQL, SQL Server,
  MinIO) with Testcontainers. SQL Server needs about 2 GB of memory in Docker.
- The .NET SDK. The scripts install the `dotnet-sonarscanner` global tool on first use.

## How to run

From anywhere (the scripts find the repository root and the `.env` themselves):

```bash
# Linux / macOS
./scripts/sonar/analysis_mac.sh
```

```powershell
# Windows
./scripts/sonar/analysis_win.ps1
```

Without a `.env` file, pass the token through the environment instead: `SONAR_TOKEN=<token> ./scripts/sonar/analysis_mac.sh` or
`$env:SONAR_TOKEN = "<token>"` before the PowerShell script.

| Setting | Default | Meaning |
|---|---|---|
| `SONAR_TOKEN` | required (`.env` or environment) | Token of the user that owns the analysis |
| `SONAR_HOST_URL` | `http://localhost:9002` | Where SonarQube runs |
| `SONAR_PROJECT_KEY` | `hsnsoft-base-framework` | The project key; the project is created on the first analysis |

A full run takes about 3-4 minutes. When it ends it prints the dashboard link, e.g.
`http://localhost:9002/dashboard?id=hsnsoft-base-framework`. SonarQube processes the uploaded report in the background, so the
numbers may appear a few seconds after the script finishes.

Before the closing banner the scripts print an overview like the dashboard's: quality gate, security / reliability /
maintainability ratings, hotspots, coverage, tests, duplications and lines of code. They wait for SonarQube to finish processing the
uploaded report and read the figures from its API, because the ratings, issues and duplications are computed by SonarQube itself.

## Sonar and CI show the same results

Sonar and the CI run the same tests with the same settings (`test/coverlet.runsettings`) in `Release`, with warnings as errors, so the
numbers match:

| What | CI (GitHub Actions) | Sonar dashboard |
| --- | --- | --- |
| Build | `dotnet build`, warnings are errors | the script builds the same way and stops on a warning |
| Tests | `run-tests.sh unit` and `integration` | all test projects, unit and integration |
| Passed tests | the sum over the test jobs | *Unit Tests* in Measures (`tests`) |
| Lines to cover | `ci-check-coverage.py` line count | *Lines to cover* |
| Line coverage | `ci-check-coverage.py` (gate: 99 %) | *Line coverage* (not the overall *Coverage*) |

When they differ, look at the test count first: a skipped Docker, a failed container start or a project missing from `test/` is
the usual reason.

## What the scripts do

Each step prints a blue `[INFO]` banner, so you can see where a run is:

1. **Check the environment**: SonarQube answers and is `UP`, Docker is running. Stops with a message otherwise.
2. **Install the scanner**: `dotnet-sonarscanner` global tool, only if missing.
3. **Clean `TestResults/`**: the folder the reports are written to (git ignores it).
4. **`sonarscanner begin`**: tells the scanner where the test and coverage reports will be.
5. **Restore and build** in `Release`.
6. **Test every project under `test/`** with `test/coverlet.runsettings`, writing `.trx` results and OpenCover coverage to
   `TestResults/<project>/`. The unit test projects run first and the integration tests (Docker, the slow ones) last, so a broken unit
   test stops the run at once. Each project prints `TEST n/total [ name ] STARTED` and `COMPLETED in 1m 05s`, every test prints its own
   result line as it ends, and the banners of the whole run carry the time and the total. A failing test stops the run, so you never
   upload half a picture.
7. **`sonarscanner end`**: uploads the sources, the issues the Roslyn analyzers found, and the results.

## What is analysed

Only the packages under `src/` count. These are left out of the analysis and of the coverage figure:

- `test/**` and `scripts/**` (tests and tooling are not the product)
- `**/Migrations/**`, `**/tmp/**`, files named `*Test*`
- `**/*.js`, `**/*.css` and `**/node_modules/**`: the analysis is for the C# of the repository, not for script and style files
- only the `*.cs`, `*.js` and `*.css` files **under `src/`** are inspected (`/d:sonar.inclusions`): nothing else of the repository is looked at
- the issues in `test/**` are ignored (`/d:sonar.issue.ignore.multicriteria`): `sonar.exclusions` only covers the main sources, and the scanner treats the `*.Tests` projects as test sources, so without this rule the test files would still get issues. The test files stay in the analysis, so the `.trx` results and the coverage still attach to them
- three rules are switched off for the whole repository (the same `/d:sonar.issue.ignore.multicriteria` lines): `csharpsquid:S3776` (cognitive complexity), `csharpsquid:S107` (more than 7 parameters) and `csharpsquid:S3358` (nested ternary). The maintainer decided they do not pay for what they cost here; to bring one back, remove its `r<rule>` entry from the list and its two lines in both scripts

The exclusion lists are the `/d:sonar.exclusions`, `/d:sonar.coverage.exclusions` and `/d:sonar.issue.ignore.multicriteria` lines in both scripts; keep the two scripts in
sync when you change one.

## Troubleshooting

| Message / symptom | Cause and fix |
|---|---|
| `SonarQube is not reachable` | The container is not running or is still starting. `docker compose -f docker/sonarqube.compose.yml up -d`, wait for `UP` at `/api/system/status`. |
| `Docker is not running` | Start Docker Desktop / the daemon. |
| `SONAR_TOKEN is required` | Create `scripts/sonar/.env` from `.env.example` and set the token, or export the variable. |
| `401` while uploading | The token was revoked or typed wrongly; generate a new one. |
| An integration test fails to start a container | Not enough memory for Docker (SQL Server needs ~2 GB), or the image is still downloading. Re-run. MongoDB 8 does not start on Linux kernel 6.19+; the tests use `mongo:7.0`. |
| The project is not on the dashboard yet | The report is still being processed; refresh after a few seconds. |
| The *Coverage* figure is lower than the CI says | Sonar's *Coverage* counts lines **and** branches; the CI gate counts lines. Compare with *Line coverage* in Sonar (Measures > Coverage). |

## Starting from scratch

To rebuild SonarQube from nothing (this deletes all analysis history):

```bash
docker rm -f infra-sonarqube_container
docker exec infra-postgres_container psql -U postgres -c "DROP DATABASE IF EXISTS sonarqube WITH (FORCE);" -c "CREATE DATABASE sonarqube;"
rm -rf ~/docker-volumes/infra/sonarqube && mkdir -p ~/docker-volumes/infra/sonarqube/{conf,data,extensions,logs,temp}
docker compose -f docker/sonarqube.compose.yml up -d
```

Then log in with `admin` / `admin`, change the password, generate a new token and run the analysis again.
