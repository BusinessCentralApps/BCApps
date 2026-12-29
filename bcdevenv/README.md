# bcdevenv

A Windows **.NET 10 tool** for building platform-matched Business Central images,
running SQL Server/BC/web containers, publishing apps, and executing app tests.
No BcContainerHelper, NAV enlistment, or host SQL installation is required.

## Install and build

Install the released NuGet tool package from its download folder:

```powershell
dotnet tool install BcDevEnv.Cli --global --add-source C:\downloads
bcdevenv --version
bcdevenv --help
```

Or build this standalone folder:

```powershell
dotnet build .\bcdevenv.slnx -c Release
dotnet test .\bcdevenv.slnx -c Release --no-build
.\bcdevenv.cmd --help
dotnet pack .\src\BcDevEnv.Cli -c Release -o .\nupkg
```

Dependencies are centrally managed and isolated within this folder. Nullable
analysis, latest .NET analyzers and warnings-as-errors apply to all projects.
`--version` prints the informational version and Git revision when building a
Git checkout; release workflows supply the exact revision explicitly.

Images and BC Server require **Windows Docker containers**. Use an OS-compatible
Windows Server Core base; `--base-image` and `--isolation process|hyperv` override
automatic selection. Provisioning requires substantial disk and memory.
Publishing/testing a remote on-premises server or SaaS environment needs no Docker.

## Quick start

```powershell
# The database is created inside Docker from these exact platform binaries.
bcdevenv image build --version 30.0.59099.0 --country w1 --apps none --tag bc:empty

# Optionally install the version/country's Microsoft applications at build time.
bcdevenv image build --version 30.0.59099.0 --country w1 --apps all --tag bc:apps

# Passwords are read from the environment or redirected stdin, never option values.
$env:BCDEVENV_PASSWORD = '<strong-password>'
bcdevenv container create --image bc:apps --name bc1 --auth UserPassword --username admin
bcdevenv app publish .\apps --container bc1
bcdevenv test run --container bc1 --app .\apps\Tests.app --company Test `
    --disabled-tests .\DisabledTests --unstable-tests .\unstable-tests.json `
    --batch-size 1 --results .\TestResults.xml --output json

bcdevenv container remove bc1 --force
bcdevenv image remove bc:apps
```

An insider **platform** build does not necessarily have a matching application
artifact. `--apps` requires the specified version/country's application packages;
the CLI does not substitute another version. A license path/HTTPS URL is
optional; when available the application artifact's CRONUS license is used.
An empty unlicensed database can be built, but BC may reject subsequent app
publication/test execution until a suitable license is imported.

## Command reference

Run `bcdevenv <group> <command> --help` for every option and default.

| Command | Options and behavior |
|---|---|
| `image build` | `--version x.y.z.w` or `--artifact-url https://...`; `--type sandbox\|onprem`, `--country w1`, `--apps none\|all\|name[,name...]`, `--license path\|url`, `--tag`, `--isolation`, `--base-image`, `--no-cache`. Resolves/downloads artifacts, SQL Express with full-text search, runtime prerequisites and T2Embed. Creates an **empty platform database**, with only explicitly requested apps. |
| `image list` | Lists bcdevenv images. |
| `image remove <tag>` | `--force` when the image is in use. |
| `container create` | `--image` required, `--name`, `--auth UserPassword\|Windows` (default UserPassword), `--username`, `--password-env`, `--password-stdin`, `--memory`, `--isolation`, repeatable `--publish host:container`, `--wait-timeout 15m`, `--license`. Waits for SQL/BC/web readiness; connection metadata is stored as labels. |
| `container start\|stop\|info <name>` | Lifecycle and connection information. |
| `container remove <name>` | `--force` when running. |
| `container list` | Lists bcdevenv containers. |
| `container logs <name>` | `--follow` for continued logs. |
| `app publish <path>...` | Files, directories or globs; deterministic dependency order; verifies missing dependencies before publishing. `--no-install`, `--sync-mode add\|forcesync\|clean\|development`, `--skip-installed false`, `--force`. Same installed ID/version is skipped by default. |
| `app list` | Lists installed apps on the selected target. |
| `test run` | Repeatable `--app path\|id`, `--codeunit` filter, repeatable `--method`, `--test-type UnitTest\|IntegrationTest\|Uncategorized\|AITest\|All`, `--required-isolation`, repeatable `--disabled-tests`/`--unstable-tests`, `--unstable-retries 1`, `--results TestResults.xml`, `--suite-name`, `--batch-size 20` (1..50), `--timeout 4h`, `--allow-failures`. Sets up the companion runner, executes tests in AL tool client sessions, and writes merged JUnit XML. |

Additional image provisioning options preserve CI use cases: repeatable
`--app-file` for custom packages, `--company`, `--evaluation-company`,
`--company-codeunit id[:method]` and `--server-setting key=value`.
Private `provision`, `serve` and `set-password` entrypoints are image internals,
not public CLI commands.

### Target selection

`app publish`, `app list` and `test run` require **exactly one**:

```powershell
# Container connection resolved from bcdevenv labels.
bcdevenv app publish .\App.app --container bc1

# Any on-premises server/container (not restricted to bcdevenv images).
bcdevenv app publish .\App.app --server https://bc.example.com `
    --server-instance BC --dev-port 7049 --auth UserPassword --username admin

# SaaS sandbox, interactive/device-code authentication through the AL tool.
bcdevenv app publish .\App.app --environment Sandbox --tenant contoso.onmicrosoft.com

# SaaS service principal. Secret is not passed on the command line.
$env:BCDEVENV_CLIENT_SECRET = '<client-secret>'
bcdevenv app publish .\App.app --environment Sandbox --tenant '<tenant-id>' `
    --client-id '<application-id>'
```

On-premises options also include `--odata-port` (default 7048); `--company`
selects the company. SaaS service principals need Business Central application
registration and sufficient permissions. SaaS request composition is unit-tested;
live SaaS authentication, tenant permissions and test execution require validation
against a real tenant and cannot be established by Windows-container CI.

The CLI acquires `Microsoft.Dynamics.BusinessCentral.Development.Tools`
**30.0.44.47290-beta** unless `--altool-version`, `--altool` or
`BCDEVENV_ALTOOL` overrides it. The older 30.0.42.60748-beta rejects the BC 30
development API. Match the tool to your BC platform.
Precedence is **`--altool` > `BCDEVENV_ALTOOL` > downloaded
`--altool-version`**. A supplied tool path bypasses acquisition/version selection;
otherwise the pinned/requested package is cached under `BCDEVENV_CACHE`.

### Test semantics

The companion runner selects tests and resets application area, permissions mock,
work date, random seed, single-instance state and last error between codeunits.
Optional integration parts are compiled against installed test libraries.
AL tool `runtests` executes in a **client session**, so TestPages work. Each batch
is a fresh client session; use `--batch-size 1` for maximum codeunit separation.
The transient batch-start HTTP 401 is retried. Company/test-category preparation
and isolation selection are handled by the CLI.

Disabled catalog files are JSON arrays of
`{ "codeunitId": 50151, "codeunitName": "...", "method": "Method" }`;
`method: "*"` disables an entire codeunit. Files or directories are accepted.
Disabled methods are excluded **before execution** and reported as skipped with
`Disabled by DisabledTests`. An executed disabled method is an infrastructure error.

Unstable catalogs are arrays, or `{ "tests": [...] }`, containing
`extensionId`, `codeunitId`, `codeunitName` and `testMethod`.
Only listed failed methods are retried, up to `--unstable-retries`. A remaining
listed failure becomes a skipped case named `Method (tolerated)` with message
`Failed (tolerated: unstable test)...`; unlisted failures are never tolerated.

JUnit contains a suite per codeunit named `<id> <name>` and properties `appName`
and `extensionId`, compatible with AL-Go AnalyzeTests and BCApps Test Tolerance.
`--allow-failures` changes the exit code for actual test failures only: it never
hides authentication, transport, incomplete-run or disabled-test integrity errors.

### Output, cancellation and exit codes

Global options work at every command level:
`-v|--verbosity quiet|minimal|normal|detailed|diagnostic`,
`-o|--output text|json`, and `--no-color` (also `NO_COLOR`).
**stdout contains only the result**; logs/errors/progress go to stderr.
JSON mode produces one JSON document. Errors are concise and actionable;
stack traces are reserved for diagnostic verbosity.

Ctrl+C/SIGTERM cancels asynchronous operations and child processes. Failed or
cancelled provisioning cleans up temporary state or identifies retained resources
in the error. Running/in-use resources require explicit `--force` for removal.

| Exit | Meaning |
|---|---|
| 0 | Success, including tolerated unstable failures. |
| 1 | Runtime/infrastructure failure. |
| 2 | Invalid usage or validation. |
| 3 | Non-tolerated test failures (`test run` only). |
| 130 | Cancellation. |

### Environment variables

| Variable | Purpose |
|---|---|
| `BCDEVENV_PASSWORD` | Default UserPassword secret. Override the variable name with `--password-env`; alternatively redirect stdin with `--password-stdin`. |
| `BCDEVENV_USERNAME` | Default username (otherwise `admin`). |
| `BCDEVENV_CLIENT_SECRET` | SaaS client secret; override with `--client-secret-env`. |
| `BCDEVENV_CACHE` | Download/tool cache location. |
| `BCDEVENV_ALTOOL` | Existing AL tool executable/DLL. |
| `BCDEVENV_VERBOSITY` | Default log detail. |
| `NO_COLOR` | Disable terminal color. |

## CI integration

`bcdevenv-ci.yml` builds with warnings-as-errors, runs the unit suite, checks help
and version, packs the .NET tool, and checks vendored pipeline consumers.
`bcdevenv-integration.yml` runs on a GitHub-hosted Windows Server 2022 runner and
exercises empty/MS-app images, UserPassword containers, dependency-ordered sample
app publication, idempotency, disabled exclusion, unstable tolerance, JUnit and
failure exit codes. The default platform follows BCApps main, **30.0.59099.0**.

In this repository, the local `bcdevenv-pipeline` action and three-job CI workflow
use the same public command surface. Compilation and AL-Go settings remain
repository-specific; image, container and test behavior stays inside the CLI.
