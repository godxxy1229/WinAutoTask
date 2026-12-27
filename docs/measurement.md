# Idle cost measurement (O2)

`starts.csv` records start notifications and whether the observer acquired a process handle. `MatchedHelperStarts` counts matches to self-reports by PID and start time. `CompletedObservations` counts external exit samples. If `ShortLivedMissed` is high, short jobs without self-reports may cost more than the recorded total.

Run `-TraceGc` and `-ObserveSeconds` separately on the sandbox service. Observations of 300 seconds or more enforce a default 0.2% CPU limit, adjustable with `-MaxIdleCpuPercent`.

Measurement is opt-in. Nothing is recorded unless an administrator creates `%ProgramData%\WinAutoTask\Data\measure`. Service logs hold only times, process IDs, exit codes, event names and counters. They contain no schedule names, paths, command lines, display IDs, user names or keys. Nothing is sent over the network.

## What is measured

| Source | File | Content |
| --- | --- | --- |
| Health task (every minute) | `measure\health.csv` | Exit code, wall time, CPU time, peak working set, handles. One row per finished run. |
| Reconcile helper | `measure\reconcile.csv` | The same columns. Written after Windows schedules are compared and the result is returned. |
| Display helper | `measure\display.csv` | The same columns. Records neither the screen nor the on or off direction. |
| Service | `measure\service.csv` | Startup to listener ready, CPU, private memory, handles, threads, GC counts, pipe connections accepted, served and failed, peak concurrent connections. At most one row per minute, plus rows at start and stop. |
| `scripts/Measure-Idle.ps1` | `runs.csv` | Self-reported and observed runs combined. Each run appears once. Use this file for totals. |
| `scripts/Measure-Idle.ps1` | `short-lived.csv` | The outside view only. The observer opens a handle when a process starts and reads it after exit. |
| `scripts/Measure-Idle.ps1` | `samples.csv` | Samples of the service, the agent and an open settings window, one per minute. GDI and USER objects are recorded for the agent and settings window only. |
| `scripts/Measure.ps1` | CSV | Long-running service, agent and desktop samples for 24 h, 72 h and 30 day trends. |
| `scripts/Measure-Report.ps1` | Console, optional JSON | Memory, handles, CPU, restarts and service state per process instance from a long CSV. |
| `scripts/Measure-Budget.ps1` | Console, optional JSON | Combined idle CPU and private working set of the service and agent, checked against the target. |

The health task and both helpers check the folder once per run. The service reads it once at start, so restart the service (`-Restart`) to collect service counters. If the folder is removed, each process stops writing after its next failed write.

When disabled, each process checks for the folder once and pipe counters stay off. When enabled, a helper writes one row as it exits and waits at most 250 ms for the write. The exit code stays the same if the write fails. No timer or extra process is added. Each file stops growing at 32 MiB.

When sampling for at least two minutes after a restart, the first 60 seconds are excluded from the steady-state service CPU and handle baseline.

## Commands

Run `Measure-Idle.ps1` from an elevated PowerShell 7.4 or later on x64 or ARM64. `Measure-Report.ps1` needs no elevation and works on any PC.

```powershell
# CI smoke after installation. Briefly restarts the service. Requests no schedule, power or display action.
.\scripts\Measure-Idle.ps1 -Minutes 3 -Restart -Smoke -Output "$env:RUNNER_TEMP\wat-idle"

# Profile comparison on the same machine (no schedules, 9 monitor schedules, hotkey and idle schedules)
.\scripts\Measure-Idle.ps1 -Minutes 1440 -Profile empty -Restart
.\scripts\Measure-Idle.ps1 -Minutes 1440 -Profile monitors-9 -Restart
.\scripts\Measure-Idle.ps1 -Minutes 1440 -Profile hotkey-idle -Restart

# Long trend for the resident processes, then the report
.\scripts\Measure.ps1 -Hours 72 -Profile monitors-9 -Output .\trend.csv
.\scripts\Measure-Report.ps1 -Path .\trend.csv -Json .\trend.json

# Combined idle target of the service and agent, optionally with the health log of the same PC and period
.\scripts\Measure-Budget.ps1 -Path .\trend.csv -HealthPath .\health.csv

# Checks the scripts with synthetic data. Does not touch an installed service.
.\scripts\Test-Measurement.ps1
```

`-Smoke` fails (exit 1) when the service PID changes during the run, the service is not responsive within 30 s after restart, service counters are missing after a restart, no health run is seen in a run of two minutes or more, a settled health run exits non-zero, idle service CPU exceeds 1500 ms per minute, health CPU p95 exceeds 3000 ms, handles grow by more than 500, or the observer sees no process start although health runs were logged. The limits catch regressions such as busy loops. They are not targets. Health runs that overlap the requested restart are excluded from the exit check.

`-Keep` leaves the measurement folder in place. Without it, the script removes the folder only if it created it, including after an error or Ctrl+C. A warning appears if the folder could not be removed.

## Reading the results

- `summary.json` holds the run summary and any smoke failures. `RunsByRole` separates health, reconcile, display and other short processes.
- A run is matched by PID and start time. The self-report wins, and an observed run is added only when no self-report exists. `ObservedOnly` therefore shows runs that were killed, crashed or could not write their row.
- `ShortLivedCpuMsTotal` counts each helper run once and leaves out the agent and settings window. `ShortLivedCpuMsObserved` is the outside view alone. Do not add the two.
- A nonzero `ShortLivedMissed` means the observer lost some starts. Self-reported runs are still complete. A lost run that was also killed appears in neither source.
- Self-reported CPU ends just before exit, so it is slightly lower than the observed value for the same run.
- Compare `ServiceCpuMsPerMinute` with `CpuMsPerMinute` per role to separate resident cost from helper cost. Both are CPU time and say nothing about resident memory.
- `ResidentByRole` shows the first and last values and the CPU time per minute of the agent and settings window. It describes the process with the most samples. If `GuiSamples` is lower than `Samples`, some GDI and USER counts could not be read.
- Daily health cost ≈ `HealthCpuMsP50 × 1440`. Compare profiles on the same hardware.
- Pipe counters are cumulative since service start. `accepted − served − request_faults` equals rejected peers plus connections still active.
- Keep the 100 s failure window in mind before changing the health interval. Compare hang recovery time, hotkey latency and operator access revocation before and after any change.

## Long-run report

`Measure-Report.ps1` compares the median of the first and last quarter within one process instance, after a 60 minute warm-up. A PID and its start time identify an instance. Check the service and agent results separately.

| Result | Meaning |
| --- | --- |
| `Stable` | One uninterrupted instance covers `-MinimumHours` (72 by default) and lasts until the recording ends. Every required value was measured throughout and none grew past a limit. |
| `Growing` | An instance grew by more than 10 MiB of private memory, 100 handles, or 50 GDI or USER objects. `Growing` lists which. |
| `Interrupted` | The process restarted or ended before the recording did, or the service was missing from a sample. A restart resets memory, so this never counts as a leak pass. |
| `Incomplete` | No instance ran long enough, or a required value is missing for too long or too often. |
| `NoData` | The process never appeared. |

### What `Stable` does not cover

`Result` describes the trend, restarts and completeness of the recording. A rise in the last few hours or a high but even CPU load can still be `Stable`. The following checks are reported separately and do not change `Result`.

| Field | Values | Meaning |
| --- | --- | --- |
| `RecentMemory` | `Steady`, `Step`, `Rising` | Compares the median private memory of the last hour with the lower of two earlier medians, the 24 hours before it and everything before it. A difference above `-MaxPrivateGrowthMiB` (10) is a `Step`. It is `Rising` if memory also climbed in each of the last three hours. |
| `CpuBudget` | `Within`, `Over` | Compares CPU time per minute with `-MaxCpuMsPerMinute`, over the whole instance and over the last hour. |
| `ServiceState` | `Running`, `NotRunning` | The state Windows reported in each sample. Service only. |
| `Restarts`, `LastRestartUtc` | Count, time | The number of restarts and, for the service, the first sample after the latest one. |

A check without enough data is `NotAssessed`. Recent memory needs seven hours after the warm-up and at least three valid values per hour, so samples must be no more than 20 minutes apart. One of the six hours before the last may be missing. CPU needs one hour after the warm-up and a `CpuMs` column, which older CSV files lack.

`Assessment` combines all of them. `Notices` explains what was found and what could not be assessed.

| Assessment | Meaning |
| --- | --- |
| `Pass` | `Result` is `Stable` and every check was assessed without a finding. |
| `Attention` | Growth, an interruption, a recent rise, CPU over the budget or a service that was not running. |
| `Incomplete` | Nothing was found, but part of the recording could not be assessed. |
| `NoData` | The process never appeared. |

- A `Step` can be a one-time allocation. Keep recording for another day before treating it as a leak. Short peaks do not trigger it.
- The default CPU budget of 480 ms per minute is 0.2% of a PC with four logical processors. Set 120 for each logical processor. The budget applies to each process. `Measure-Budget.ps1` checks the combined target.
- `ServiceState` does not show whether the service answered. A service that hangs is still `Running` in Windows. Check the exit codes in `health.csv` for that.

### Required values

| Role | Required values |
| --- | --- |
| Service | Private memory, handles |
| Agent, settings window | Private memory, handles, GDI objects, USER objects |

Each required value is checked from the end of the 60 minute warm-up to the last sample. At least 90% of the samples must have a valid value, and no gap may exceed 60 minutes. The time before the first valid value and after the last one counts as a gap. Change the gap limit with `-MaxGapMinutes`. If samples are more than 40 minutes apart, the limit rises to 1.5 intervals, up to 90 minutes. Time the PC spent asleep is a gap as well.

Blank values and failed readings count as missing. If GDI and USER objects are both 0, Windows refused the query, so they count as missing too. When several users are signed in, the required values of every session are checked.

- `Reasons` explains why a role is not `Stable` and names the PID.
- `Unmeasured` lists required values without a single valid reading.
- `Metrics` holds the number and share of valid samples, the longest gap and the UTC time of the last valid value.
- `EndGapMinutes` is the time between the last sample of the instance and the end of the recording.

Run `Measure.ps1` in the session of the signed-in user. It warns once if GDI and USER objects cannot be read. The agent and settings window can then never be `Stable`, so check with `-Once` before starting a long run.

Use `-MinimumHours 720` for a 30 day run. The growth limits are starting points for review and can be changed with parameters. The settings window opens and closes in normal use, and the agent restarts at sign-in, so `Interrupted` is expected for them unless the session stays signed in. CSV files made before beta.14 have no start time, so a reused PID cannot be told apart. A `samples.csv` from an earlier version has no GDI and USER objects, so its agent result is `Incomplete`.

## Combined idle target

`Measure-Budget.ps1` is optional. It adds the service and every signed-in agent in each sample of a `Measure.ps1` CSV and leaves out the settings window. The target is an average CPU share of at most 0.2% of the PC and at most 100 MiB of private working set.

| Result | Meaning |
| --- | --- |
| `Pass` | Both targets were met in one uninterrupted, complete recording of `-MinimumHours` (72 by default). |
| `Over` | The CPU average or the median memory of at least one hour is above its target. |
| `Interrupted` | The service or an agent restarted, started, ended or was not running. |
| `Unhealthy` | The health task ended with an error during the recording. |
| `Incomplete` | The recording is too short, a role or value is missing, or there is no complete pair for more than 10 minutes. |

- `Measure.ps1` records the number of logical processors. For an older CSV, pass `-LogicalProcessors` with the number of the recorded PC. Without it the result cannot be `Pass`. The script never uses the number of the PC it runs on.
- Restarts, gaps and health errors count from the first sample. Only resource costs exclude the first 60 minutes. Compare the observed intervals (`ObservedHours`) with the valid CPU intervals (`CpuMinutes`). A pass requires at least 60 minutes of CPU data. At least 95% of the later samples need every value. Sample more often than every 10 minutes, or raise `-MaxGapMinutes`.
- A short memory peak does not count as `Over` and appears in `PeakMiB`.
- A user who signs in or out changes the processes that are added, so the result is `Interrupted`.
- `-HealthPath` takes a copy of `measure\health.csv`, which exists only while measurement is enabled. `HealthCpuPercent` is shown separately and is not part of the target. Without this file `Health` is `NotProvided`, and a `Pass` says nothing about whether the service answered.

## Idle behavior

Once a boot-only rule has fired, it no longer forces a 250 ms polling interval. The service returns to the normal 1 s idle limit unless another condition or deadline needs a faster check. Changing the boot delay re-arms it. Health and recovery thresholds stay unchanged. Unavailable memory samples are blank.

## beta.32 continuity checks

The expected count comes from `CaptureStartUtc` and `IntervalSeconds`. At least 95% of scheduled slots must be complete both overall and after warm-up, with at least 90% in each of the final six hours. Multiple samples in one slot count once. Older CSV files can still be read. Missing timing metadata yields `NotAssessed` for `SampleCoverage` and prevents a continuity pass.

`RecentGrowth` compares hourly medians over the final six hours. When it reports `Growing`, review the affected resource and workload before concluding there is a leak.

Add private working sets for the service and tray at the same instant. After warm-up, use the highest median over **complete rolling hours**, including windows across clock-hour boundaries. Inspect brief peaks separately in `PeakMiB`. Limits are evaluated before rounding. Review sample completeness for the entire capture and after warm-up, elapsed time actually observed and process continuity. A gap or an external process exit cannot count as uninterrupted operation.

Use PowerShell 7.4+ on an isolated Windows test installation with the service and tray running. Keep the PC awake and signed in. Record the installed version separately. Each output must be a new file.

```powershell
./scripts/Test-Soak.ps1 -Capture -Path ./resident.csv -Hours 720 -Json ./month.json -RequirePass
```

After 72 hours, a second shell can assess a copy of the ongoing recording.

```powershell
Copy-Item -LiteralPath ./resident.csv -Destination ./day3.csv
./scripts/Test-Soak.ps1 -Path ./day3.csv -Hours 72 -Json ./day3.json -RequirePass
```

The script samples once a minute without changing service, session, schedule or power state. It checks combined CPU and private working set plus per-process memory, handles and tray GDI/USER trends. It excludes the first hour from resource comparisons and checks continuity from the beginning. Supply a matching health CSV via `-HealthPath` when available.

`-RequirePass` fails on both `Incomplete` and `Attention`. Resource continuity does not establish physical display state, correct dispatch or successful recovery. Run those checks separately. Synthetic 72-hour and 720-hour CI inputs exercise reporting logic only.
