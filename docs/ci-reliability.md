# CI reliability

What made CI fail on GitHub-hosted runners without any code change, what was changed, and how to tell a runner problem
from a genuine failure. Nothing here retries a test, skips a test or weakens an assertion.

## Failures seen (2026-12-05 to 2026-12-11)

Collected from every failed attempt of the CI, Release and Docker smoke workflows in both repositories.

| Class | Where | Examples | Cause |
|---|---|---|---|
| inotify limit | Linux | `DeployDeleteThroughGatewayTests`, `HttpForwardingTests`, `BillingTests`, `RegistryJanitorTests`, `DbBackupScriptTests` ... (a different set every time, failing in 1-5 ms) | Configuration file watchers, see below |
| Starved test process | Windows | `QuickTunnelCliTests.An_explicit_token_that_is_rejected...` (54 s), `RegistryCliComponentsTests.A_404_status...` (46 s), `EntitlementLookupFailureTests...(401)` (30 s), `ProtocolAbuseTests.Connection_without_registration_times_out` (17 s), both `CapacityTests` races (10 s) | Thread pool, see below |
| Too-tight timeout | Windows (Release workflow) | `DeployUpdateCliTests.A_timeout_is_a_controlled_error...(logs)` | 300 ms did not cover connecting under load |
| Genuine, already fixed | Windows | `InfrastructureSkillTests.Skill_has_the_frontmatter...` (2026-12-07) | CRLF checkout; fixed in `0f4d852` |
| Timing-sensitive, not reproduced | Linux | `UsageReporterTests.A_request_that_times_out...` (once, 2026-12-10) | Watch with the new summary (below) |

### Linux: "The configured user limit (128) on the number of inotify instances has been reached"

Every `WebApplication.CreateBuilder`, `WebApplication.CreateSlimBuilder` and generic host adds `appsettings.json` with
`reloadOnChange: true`, which starts a `FileSystemWatcher`. On Linux each is an inotify instance, and the hosted Ubuntu
runners allow 128 per user. The suite builds hundreds of short-lived in-process hosts (fake gateways, fake Deploy APIs, the
real gateway), so whichever test built the 129th host at a given moment failed. That is why the failing tests changed on every
run and each failed within a few milliseconds.

Raising the runner's limit (`sysctl fs.inotify.max_user_instances`) would only move the threshold, and it would not help
developers who run the tests on their own Linux machine. No AWID service reloads configuration from a file at run time, and
no test relies on it. The test process therefore turns the reload off through the documented host setting
`hostBuilder:reloadConfigOnChange` (`DOTNET_hostBuilder__reloadConfigOnChange=false`). This is a test-process setting only;
production hosts are unchanged.

### Windows: the test process starves

The failing tests talk to in-process servers that do no work: a fake Deploy API that answers 404, and a fake Core that
answers 401. These did not answer for 30 to 46 seconds. The `CapacityTests` control failed because the second of two
`Task.Run` calls did not start within 10 seconds. Nothing in the product can make an idle in-process server take 30 seconds.
This is .NET thread-pool starvation. The suite runs dozens of Kestrel servers and clients in parallel. The pool starts with
one worker per core (4 on a hosted runner) and, once it is exhausted, adds about one thread every half second.

The test process now sets a higher minimum (at least 64, or 8 per core). That lets the pool create threads at once instead of
slowly. It does not change any timeout or assertion.

### The one timeout that was changed

`DeployUpdateCliTests.A_timeout_is_a_controlled_error_that_says_the_platform_did_not_answer_and_repeats_nothing` gave the CLI
300 ms, then asserted that the fake gateway saw the request exactly once. On a loaded runner the request timed out before it
had been sent, so "exactly once" saw zero. The timeout is now 2 s, while the gateway still holds its answer for 10 s, so the
test still proves that a timeout is reported and never repeated.

## Where it is

| What | File |
|---|---|
| Test-process settings (no config watchers, thread-pool minimum) | `Awid.Tests/Infrastructure/TestProcessSetup.cs` |
| Guards that fail first if those settings stop applying | `Awid.Tests/Infrastructure/TestProcessSetupTests.cs` |
| Per-job summary: failures with duration and first error line, slowest 15 tests | `.github/scripts/trx-summary.py`, CI Linux and Windows jobs |
| TRX of a failed run, kept 14 days | CI artifacts `test-results-linux` / `test-results-windows` |

## Genuine failure or runner problem?

Read the job summary of the failed run.

* **Genuine:** an assertion message about behaviour, a normal duration, and it fails again on re-run. Fix the code or the
  test. Do not re-run it until it passes.
* **Runner:** several unrelated tests fail together, all with timeouts and long durations, or an OS resource limit appears.
  Record it here with the run id, then look for the shared cause.

Re-running a failed job stays a manual decision. The workflows have no automatic retry, and none should be added: it would
hide the next genuine race.
