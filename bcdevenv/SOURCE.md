# Vendored source

Repository: https://github.com/BusinessCentralApps/bcdevenv

Commit: `7999af2bad669718a8e4d56e62c49d5634007e55`

Copied directory: `bcdevenv/`

CI builds this source copy; it does not require access to the source repository.

No local CLI modifications. This checkpoint orders app publishing by the implicit Microsoft Application dependency declared through a manifest's `Application` attribute (`44e7de1`), reads image app metadata from NAVX manifests (`05e5a56`), generates the companion test runner with a major-version platform minimum so its symbols resolve when the published System Application build differs from the platform build (`6ff5193`), and runs the test isolation phases across all selected apps, so every app's isolated tests run before any RequiredTestIsolation = Disabled tests, as BCApps' ParallelTestExecution does (`7999af2`). Earlier checkpoint `490ec5e` passed full Windows integration (https://github.com/BusinessCentralApps/bcdevenv/actions/runs/52608293732): empty-database UserPassword container, modern-permission SUPER bootstrap, DEV publish, disabled/unstable tests, and a public Microsoft-app image. Unit CI for this commit: https://github.com/BusinessCentralApps/bcdevenv/actions/runs/52731367068.