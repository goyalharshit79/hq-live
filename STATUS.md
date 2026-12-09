# HQ Live Public Edition status

## State

- Public edition v0.1.0 on `main`, with QA fixes and source discovery merged.
- The PowerShell 5.1 Source install, doctor, populated and empty app launches, no-flags reinstall, Auto reinstall with a spaced data folder, and two uninstalls passed in a redirected profile.

## Next

- Run the new `install-smoke` CI job on GitHub's Windows runner to verify real Task Scheduler and HKCU startup integration.
- Choose the public repository namespace, author identity, and license before publishing.

## Due

None set.

## Blockers

- The local sandbox denies Task Scheduler access and writes to HKCU Run. The local lifecycle used a one-pass collector and skipped the Run write.

## Last session
- Merged QA fixes (architecture detection, venv import path, rollback, exact uninstall identities, shared LOCALAPPDATA, malformed OpenCode parts) and source discovery (per-source table, `hqlive sources`, install exit 20, AGENTS.md data-location runbook).
- Sandboxed PS 5.1 install cycle passed except Task Scheduler/HKCU Run, which the CI `install-smoke` job covers.
