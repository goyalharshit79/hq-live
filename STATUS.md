# HQ Live Public Edition status

## State

- Public edition v0.1.0. Windows install QA changes are in `qa/sandbox-install`.
- The PowerShell 5.1 Source install, doctor, populated and empty app launches, no-flags reinstall, Auto reinstall with a spaced data folder, and two uninstalls passed in a redirected profile.

## Next

- Run the new `install-smoke` CI job on GitHub's Windows runner to verify real Task Scheduler and HKCU startup integration.
- Choose the public repository namespace, author identity, and license before publishing.

## Due

None set.

## Blockers

- The local sandbox denies Task Scheduler access and writes to HKCU Run. The local lifecycle used a one-pass collector and skipped the Run write.
- Git metadata is stored in the protected primary worktree. QA changes are uncommitted.

## Last session

- Fixed Windows architecture detection, Python venv import paths, install rollback, exact public uninstall identities, redirected app settings, and malformed OpenCode prompt parts.
- Passed the staged-release smoke test, 61 Python tests, 83 .NET tests, and the x64 Release build. Local logs are under `.sandbox/`.
