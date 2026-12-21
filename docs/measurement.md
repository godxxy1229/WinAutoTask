# Idle cost measurement (O2)

Measurement is opt-in. Nothing is recorded unless an administrator creates `%ProgramData%\WinAutoTask\Data\measure`. Only numbers are written. No schedule names, paths, user names or keys.

## What is measured

| Source | File | Content |
| --- | --- | --- |
| Health task (every minute) | `measure\health.csv` | Exit code, wall time, CPU time, peak working set, handles. One row per run, written just before exit. |
| Service | `measure\service.csv` | Startup to listener ready, CPU, private memory, handles, threads, GC counts, pipe connections accepted, served and failed, peak concurrent connections. At most one row per minute, plus rows at start and stop. |
| `scripts/Measure-Idle.ps1` | `short-lived.csv` | CPU and peak memory of observed processes (health, reconcile helper, display helper). The observer opens a handle on arrival of the start event and reads it after exit. |
| `scripts/Measure.ps1` | CSV | Long-running service, agent and desktop samples for 24 h, 72 h and 30 day trends. |

The health task reads the folder on its next run. The service reads it once at start, so restart the service (`-Restart`) to collect service counters. If the folder is removed, each process stops writing after its next failed write.

When disabled, each service or health process checks for the folder once. Pipe counters stay off. When sampling for at least two minutes after a restart, the first 60 seconds are excluded from the steady-state service CPU and handle baseline. When enabled, the service writes at most one line per minute. Each file stops growing at 32 MiB.

## Commands

Run from an elevated PowerShell.

```powershell
# CI smoke after installation. Briefly restarts the service. Requests no schedule, power or display action.
.\scripts\Measure-Idle.ps1 -Minutes 3 -Restart -Smoke -Output "$env:RUNNER_TEMP\wat-idle"

# Profile comparison on the same machine (no schedules, 9 monitor schedules, hotkey and idle schedules)
.\scripts\Measure-Idle.ps1 -Minutes 1440 -Profile empty -Restart
.\scripts\Measure-Idle.ps1 -Minutes 1440 -Profile monitors-9 -Restart

# Long trend for the resident processes
.\scripts\Measure.ps1 -Hours 72 -Profile monitors-9
```

`-Smoke` fails (exit 1) when the service PID changes during the run, the service is not responsive within 30 s after restart, no health run is seen in a run of two minutes or more, a settled health run exits non-zero, idle service CPU exceeds 1500 ms per minute, health CPU p95 exceeds 3000 ms, or handles grow by more than 500. The limits catch regressions such as busy loops. They are not targets. Health runs that overlap the requested restart are excluded from the exit check.

`-Keep` leaves the measurement folder in place. Without it, the script removes the folder only if it created it.

## Reading the results

- `summary.json` holds the run summary and any smoke failures.
- Daily health cost ≈ `HealthCpuMsP50 × 1440`. Compare profiles on the same hardware.
- `ShortLivedCpuMsObserved` totals only observed processes. A nonzero `ShortLivedMissed` means some samples were lost. Prefer self-reported health costs in `health.csv` and avoid counting them twice.
- Pipe counters are cumulative since service start. `accepted − served − request_faults` equals rejected peers plus connections still active.
- A growing `handles` or `private_mib` trend over 72 h is the leak signal. A single sample is not.
- Keep the 100 s failure window in mind before changing the health interval. Compare hang recovery time, hotkey latency and operator access revocation before and after any change.

## Idle behavior

Once a boot-only rule has fired, it no longer forces a 250 ms polling interval. The service returns to the normal 1 s idle limit unless another condition or deadline needs a faster check. Changing the boot delay re-arms it. Health and recovery thresholds stay unchanged. The observer can miss very short processes, so check the missed count and compare the health log. Unavailable memory samples are blank.
