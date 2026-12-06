# Changelog

## 0.2.0

First stable release; package versions no longer carry a preview suffix.

### Upstream

- Upgraded to the published `stampeded-ffi` 0.11.0 and `stampeded` 0.11.0 core. The C header is unchanged, so every existing P/Invoke signature still applies.
- **Requires schema version 9.** Existing databases must be migrated with a 0.11.x upstream daemon's `--migrate` before this version connects to them. Fresh installs use the regenerated `schema.sql` with nine migrations.
- Queues can be paused upstream. A paused queue hands out no leases to pullers or the hosted worker; enqueueing continues and held leases finish.
- Schedules carry their own `max_attempts`, `max_interruptions` and `expire_seconds`, which reach .NET leases on scheduled jobs.
- A schedule in a time zone PostgreSQL does not know fires in UTC instead of stopping every schedule.
- Concurrent `stampeded_create_queue` calls for the same queue no longer fail.
- Multi-queue pullers take turns between their queues in each claim round.

### Added

- `JobLifecycle` and `JobEvents`: the upstream state machine from the C ABI, including the new `resurrect` event.
- `StampededCron.Check` and `DstPolicy`: validate a cron expression and time zone as the daemon reads them.
- `Job.Interruptions`, `MaxInterruptions`, `Deferrals` and `MaxDeferrals`.
- Lifecycle, cron, pause/resume, schedule-limit, time-zone, queue-provisioning, cancel/resurrect and multi-queue tests.

## 0.1.0

- Add C# bindings to Stampeded through its C ABI, with explicit UTF-8 marshalling and SafeHandle ownership.
- Expose typed enqueue requests, pullers, consuming leases, checkpoints and upstream-backed named steps.
- Add dependency injection, scoped C# handlers and a hosted worker with cooperative cancellation.
- Build native runtime assets for NuGet with the matching upstream header, schema and BSD license.
- Add native ABI, PostgreSQL integration, hosting and package verification, with platform CI builds.

### 0.1.1

- Removed the upstream Git submodule. The C ABI connector and header now live in `native/stampeded-ffi/`, while Cargo downloads the published `stampeded` engine crate. Its resolved version and checksum are recorded in `native/Cargo.lock`.
- Updated the native build, Compose setup, tests and NuGet packaging to use the schema from that same resolved crate. Package provenance records the engine version, crate checksum and connector source revision; verification rejects stale or changed native inputs.
- Added `build-native.sh --update` to refresh compatible `0.4.x` engine releases and weekly Cargo dependency update PRs. Existing NuGet packages receive updates when rebuilt and released.
- Validated the Linux x64 native build, four Rust connector checks, nine .NET tests and both NuGet packages.
### 0.1.2-preview.1

- Switched the native binding to the published `stampeded-ffi` 0.4.1 crate and removed the repository's copied Rust C ABI connector. C# P/Invoke now loads a shared library built directly from that crate; its exported signatures remain compatible with the binding.
- Pinned the published FFI archive by SHA-256 and its core/dependencies in `native/Cargo.lock`. Preparation stages the crate's C header, the core's numbered SQL migrations, a fresh-install script with migration records, and package provenance.
- Updated native builds, CI, database setup, compatibility documentation and package verification for the published FFI and schema version 5. Existing databases still require the matching upstream daemon's `--migrate`.
- Validated the Linux x64 native build, four database-free FFI checks, nine .NET tests, formatting and both NuGet packages. The upstream C/database test is now assigned to the PostgreSQL CI job.
- GitHub Actions run 40982104354 passed Linux x64, Windows x64 and macOS ARM64 native jobs, the upstream C ABI/database tests, all 29 .NET tests with no skips, and three-platform NuGet package verification.
- Prepared manual NuGet.org publishing through GitHub Trusted Publishing. The release workflow reruns cross-platform and PostgreSQL validation before publishing both packages.
- Published `Stampeded.NET` and `Stampeded.NET.Hosting` `0.1.2-preview.1` through GitHub Actions run 41068764576 after all native and integration jobs passed. NuGet.org accepted both packages.
