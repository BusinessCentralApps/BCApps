# Vendored source

Repository: https://github.com/BusinessCentralApps/bcdevenv

Commit: `44e7de16c2d075d1371a3c4ac570d304006cd84a`

Copied directory: `bcdevenv/`

CI builds this source copy; it does not require access to the source repository.

No local CLI modifications. This checkpoint orders app publishing by the implicit Microsoft Application dependency declared through a manifest's `Application` attribute. Its predecessor (`490ec5e`) passed full Windows integration (https://github.com/BusinessCentralApps/bcdevenv/actions/runs/52608293732): empty-database UserPassword container, modern-permission SUPER bootstrap, DEV publish, disabled/unstable tests, and a public Microsoft-app image. Unit CI for this commit: https://github.com/BusinessCentralApps/bcdevenv/actions/runs/52719571014.