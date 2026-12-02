# Payment priority: implementation in progress

The verified-transaction priority policy is **not active**. The application must
not enable the draft Owner verification branch until receipt admission, schedule
occupancy, allocation and payment resolution are integrated and tested together.
The current runtime retains its existing first-upload behavior and 24-hour proof
cutoff. The additive migrations and unregistered planners are preparation only.

## Approved policy

For new claims, the GCash transaction must occur within the existing 24-hour
Staff-approval payment window. The server-recorded successful receipt submission
must be no later than the verified transaction instant plus the configured receipt
window (initially 30 minutes); equality is eligible. The receipt may therefore
arrive after the existing 24-hour cutoff. Owner review can occur later.

The first accepted potentially eligible claim opens a fixed competition window
(initially 30 minutes). A claim must arrive before that window closes. A linked
component freezes when its first window closes; later conflicting claims require
payment resolution, even while a linked window or manual review remains open.
Additional submissions and replacements cannot extend a window or reset the
original receipt deadline.

The Owner must verify the transaction against official GCash history; OCR and
client-provided timestamps do not establish the verified time. Once all relevant
windows have closed and their claims have been resolved, process eligible claims
in ascending order by (1) verified transaction instant, (2) server-recorded receipt
acceptance instant, and (3) payment ID. Apply the existing schedule, travel,
calendar and date-capacity rules as each claim is considered. Previously secured
or confirmed bookings are protected. For a new-policy winner, the Client's
24-hour cancellation window starts at final slot allocation.

## Required before activation

- Retain the original private receipt key and hash at successful submission;
  verify the retained bytes and never transfer the original timestamp to a
  different receipt.
- Admit claims and persist immutable windows and memberships atomically under
  all applicable transaction-owned, deterministically ordered SQL schedule locks.
  Recheck the full conflict footprint, including travel and higher-order daily
  capacity, after acquiring locks.
- Integrate the submission grace period into upload and expiration, distinguish
  provisional claims from existing secured occupancy, and prevent concurrent
  calendar, schedule or verification changes from bypassing a competition.
- Finalize closed, fully reviewed components idempotently under the same locks;
  preserve receipt and audit records, notify affected Clients, and create only
  the appropriate existing refund or payment-resolution obligations.
- Provide a controlled Owner investigation path for unresolved or duplicate
  evidence. A finding that no additional funds were received must not erase or
  forfeit evidence or legitimate funds.
- Exercise fresh and upgraded isolated SQL databases, concurrent requests and
  workers, restart recovery, rollback, legacy records, and real browser flows.

The schema and helpers are not a substitute for these integration checks. The
application's existing database readiness checks require any included migrations
to be applied; this draft is not a deployment package.

## Continuation — 2026-11-29 (source-only, not activated)

- Shared eligibility now requires a verified payment in the original 24-hour
  Staff-approval window (inclusive cutoff) and receipt acceptance within the
  individual window (inclusive). An after-cutoff but timely receipt is eligible
  only if the transaction was on time. The planner now needs authoritative
  booking deadlines keyed by payment ID for reviewed eligible/late claims.
- The dormant Owner verification branch checks the original private receipt
  bytes against the immutable accepted key/hash before recording verified funds.
- Added an unregistered `PaymentCompetitionAdmissionWriter` which stages receipt
  evidence, fixed window/membership records or a standalone pending resolution
  claim in a caller-owned serializable SQL transaction. The caller must obtain
  and recheck the full transitive schedule lock footprint before invoking it;
  the writer checks target locks, not the entire transitive footprint. The
  standalone outcome still needs an integrated review/refund-resolution path.
- Removed two redundant client wizard message repetitions without changing
  validation or CSS. Added deterministic deadline, planner and hash-capture tests.
- JavaScript syntax and existing CSS bundle verification passed in the editing
  environment. C# compilation, policy tests, SQL and browser execution were not
  available (no .NET SDK or configured Windows SQL Server). No migration added.

**Do not enable the feature yet.** The live upload action still uses the original
24-hour proof cutoff and first-upload priority. Remaining work: wire full
locked conflict discovery and admission, grace-aware expiration/payable views,
provisional occupancy and mutation guards, durable allocation and standalone
resolution/refund processing, and end-to-end concurrency, restart, migration and
browser regression checks. The hard-coded integration gate remains false.
