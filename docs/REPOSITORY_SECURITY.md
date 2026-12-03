# Repository publication safeguards

This repository contains application source, approved public marketing photography, dependencies/licenses, secret-free settings templates and synthetic **test source**. It must not contain actual users' media, private proofs/refunds, database files/backups, production settings/credentials, PFX/private keys, Data Protection envelopes, runtime logs or generated test-account/state files.

`.gitignore` is preventive only. `scripts/Test-RepositorySafety.py` checks the actual Git index, including files already tracked before ignore rules were added. Gitleaks checks reachable Git history; an additional redacted `git --pre-commit --staged` scan checks additions before publication. Scan indexed source rather than directories containing generated synthetic keys or account state. Review metadata-only findings privately; do not paste matched values into issues, PRs or logs.

The 28 October 2026 pre-publication Gitleaks 8.30.1 audit reported no findings across the existing reachable history (94 commits). This is scanner evidence, not a guarantee that every possible credential type is detectable. Previously tracked `appsettings.Development.json` contained no detected SQL-auth or SMTP credentials and is removed from tracking without deleting the local file. Safe development and empty Production templates remain available under `Properties/Deployment`.

Operational hosting reports, backup manifests, machine-specific preview guides, generated passwords, publish output and test state remain local/ignored. Approved static performance photos under `wwwroot/images/client` are application content; private client uploads are never moved there for publication. Publication permission for the supplied performance photography was explicitly confirmed by the owner.

If a real previously committed secret is discovered later: notify the owner privately using only affected path/commit/rule metadata; revoke/rotate it through the issuing provider, assess access, remove the active value from source and use protected secret storage. Removing the latest file or adding an ignore rule does not remove old commits. Preserve existing Git history unless the owner separately authorizes a coordinated history rewrite and collaborator recovery plan; never force-push as an automatic remediation.

## Historical documentation false positive

[CI run 46933031190](https://github.com/lrsdv2003/AriesMagicAppointmentSystem/actions/runs/46933031190) scanned 174 commits and reported one `generic-api-key` finding. The matching text on line 104 of `THREE_ROLE_MIGRATION_REPORT_20261111.md` at commit `1c8962d4331339a90f897d8701076f2c34aa62ea` is the label for the Personnel/Staff enrollment check in a prose deployment checklist. The redacted log places the match between “Staff/Client authentication” and “enrollment with an”. The source at that exact revision confirms the label is ordinary documentation with no credential assignment or value.

The root `.gitleaksignore` records the exact commit, file, rule and line fingerprint. The detector and scan scopes remain configured as before. The exception applies only to this historical finding and should be reviewed if its fingerprint or rationale changes.
