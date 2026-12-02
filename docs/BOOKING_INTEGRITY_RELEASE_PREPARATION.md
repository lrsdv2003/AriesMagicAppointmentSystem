# Booking integrity release preparation

Prepared 27 November 2026. This records local synthetic validation; it is not approval to commit, deploy, change a production database, or remove retained test resources.

## Validated implementation

Archival and other schedule-affecting paths use the shared transaction-owned date locks and occupancy policy. Archival rechecks the affected route before removing an occupant; late-payment refund exceptions do not reoccupy a slot already secured by another booking. Existing protections for ordinary verified payments and applicable cancellations remain in place.

The successful local run used .NET 10.0.14 and SQL Server `MSSQLSERVER01` with generated test accounts, synthetic records and proofs, and loopback providers:

- OwnerRegression: 650 passed.
- ReleaseIntegration: 556 passed, plus 190 independent findings checks.
- Browser through local Kestrel and SQL: 87 passed; the host separately checked the resulting SQL records.
- Focused checks: 16 scheduling, 20 refund occupancy/SQL translation, 25 location/search, 14 mocked map-pin, and 5 availability-modal scenarios passed.
- SQL Server lock timeout and release, archival rollback, concurrent schedule changes, and synthetic backup/restore, database integrity and forward migration checks passed. A SQL deadlock in contention testing was rolled back with a controlled response; tests cannot cover every possible interleaving.
- Debug and Release solution builds and `git diff --check` passed. The portable browser test's configurable dependency launch was checked after the browser run; the full browser workflow was not repeated for that test-only change.

Successful logs, machine-readable results and synthetic screenshots have been copied outside the repository to `C:\Users\jm\Documents\Codex\work\aries-release-evidence-20261127-41b8cc20e64e4df2aac7f07c17ba039a`. The original ignored artifacts remain in `.tmp-owner-build`. These local files are supporting evidence, not a production audit record; review and sanitize any evidence before sharing. Do not include `business-host.json`: it contains generated synthetic account passwords.

## Four optional comparisons not run

OwnerRegression reported these skips because the optional delivery or published-package folders were absent:

1. Frozen-package comparison against the ignored delivery folder.
2. Proof-package comparison: `publish-net10`.
3. Proof-package comparison: `publish-net10-production-hardened`.
4. Proof-package comparison: `publish-net10-config-protected`.

These are not passing results. Local policy, HTTP and private-proof fixtures did run. The actual selected release package still needs its own packaging and security review.

## Test environment and retained resources

The opt-in `--isolated-owner-sql`, `--isolated-schedule-sql`, `--isolated-http-sql`, `--isolated-full-sql`, and `--isolated-business-browser-host` modes target `.\MSSQLSERVER01` using Windows authentication and create uniquely named synthetic databases; they retain the databases. Run only on an authorized local test instance. Other pre-existing default harness modes have their own cleanup behavior, so read their code and documentation before use.

The Playwright browser test imports `playwright` from the local Node environment by default. For a bundled module, set `ARIES_PLAYWRIGHT_MODULE` to its module specifier or file URL; set `ARIES_BROWSER_EXECUTABLE` if a specific installed browser is needed. The modal DOM test requires `jsdom`, available either through normal Node resolution or `JSDOM_MODULE`. No dependency installation is implied by this note.

The successful full suite retained its synthetic backup in the SQL Server instance's backup directory and retained the generated main, startup, restored and findings databases. Other test runs also retained their own generated databases and private fixture files. Database existence and ownership must be rechecked on the instance before any cleanup. Preserve approved evidence and backups first; remove only explicitly identified test resources after the owner's permission. Ignored `bin`, `obj`, `.tmp-owner-build`, screenshots and temporary synthetic private files are potential cleanup candidates, not an instruction to delete them.

## Production release gates

The local sprint is complete within its tested scope, but production readiness remains unverified. The older `DEPLOYMENT_RUNBOOK.md` and `RELEASE_BLOCKERS.md` include historical .NET 9 and older test-count information; consult their recovery and security guidance but verify current project settings and target-specific facts rather than treating those versions as current. The project now targets `net10.0`.

Before deployment, the release owner should:

1. Select and approve the exact artifact, target, owners, deployment window, and rollback plan. Resolve the four skipped package comparisons against that artifact.
2. Confirm historical credential revocation and affected-account recovery/invalidation with the provider and deployment owners; the repository and synthetic tests cannot establish those actions occurred.
3. Provide production-only configuration through the approved secret/configuration store: explicit hosts, remote encrypted SQL with certificate validation, email settings, durable private proof storage and protected persistent Data Protection keys. Verify origin, travel-fee policy, timezone, optional Geoapify configuration and other settings on the selected target. Never deploy local test connection settings, generated accounts, passwords or evidence.
4. Verify the selected supported .NET 10 runtime, native OCR assets, TLS/proxy behavior, file and key persistence, outbound provider access, monitoring and alerts on the actual host. Loopback fixtures do not prove external provider delivery.
5. Review the precise migration script and production migration history. Verify a production-source backup and rehearse restoration in an isolated target, including files and recovery objectives; the synthetic local restore does not establish production recovery.
6. Complete restricted staging smoke and concurrency checks with synthetic data. Verify role isolation, booking/payment flows, schedule changes and rollback. Validate background-worker behavior and scale-out for the chosen topology before enabling multiple active workers.
7. Obtain explicit approval before applying migrations, deploying or swapping slots. Keep the prior artifact and approved recovery plan available, and record the outcome without secrets.
