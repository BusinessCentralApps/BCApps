# bcdevenv pipeline actions

`_BuildALGoProject.yaml` uses five focused local actions after AL-Go `CompileApps`:

1. `SetupBcDevEnv` builds the pinned `bcdevenv` source using .NET 10, downloads the AL tool and generates a masked per-job password.
2. `NewBcDevEnvContainer` builds an empty database image from `build/Packages.json`'s `BCPlatform.Version` and the project's country, then creates a healthy SQL/BC/web container.
3. `PublishBcDevEnvApps` stages the downloaded dependency apps and compiled Apps/TestApps, excluding the native publish exclusions. The CLI orders and installs them.
4. `RunBcDevEnvTests` uses BCApps' country metadata and `TestConfiguration.json` buckets, passes the repository's `DisabledTests` folders and upstream `microsoft/BCApps` `unstable-tests-main` artifact to the CLI, and writes `.buildartifacts/TestResults.xml`.
5. `RemoveBcDevEnvContainer` always attempts to remove the job's container and image, including on failure.

No BC insider SAS token or license secret is required. The workflow token is used only to download the upstream unstable-tests artifact. If that artifact cannot be downloaded, a warning is emitted and upstream failures are **not** tolerated.

`doNotPublishApps` retains compile-only behavior; `doNotRunTests` suppresses testing. Dependency test apps wrapped in parentheses are installed but are not selected unless `runTestsInAllInstalledTestApps` is enabled. Legacy buckets and RU execution explicitly fail because their native company/data initialization is not supported; they are never silently skipped.

Settings:

| Setting | Default | Purpose |
| --- | --- | --- |
| `bcdevenvAlToolVersion` | `30.0.44.47290-beta` | AL tool NuGet package version |
| `bcdevenvAlToolBatchSize` | `1` | Fresh AL tool session per test codeunit |
| `bcdevenvAppTestTimeoutMinutes` | `240` | CLI test-run timeout |
| `bcdevenvUnstableTests` | `[]` | Additional repository-relative unstable-test JSON files |
| `enableTaskScheduler` | `false` | AL-Go setting; baked into the image as the `EnableTaskScheduler` server setting so job queue and background sessions cannot commit outside test isolation |
| `memoryLimit` | `16G` | AL-Go setting; container memory limit |

`src/UnstableTests/unstable-tests.json`, if present, is also passed. The CLI applies disabled-test filtering before execution, retries listed unstable failures, preserves unlisted failures, and produces the JUnit report used by existing artifact uploads and `AnalyzeTests`.

Run the action-glue tests with:

```powershell
Invoke-Pester -Path build\scripts\tests\BcDevEnvActions.Test.ps1
```
