# Run only after a locked restore. Fail empty, partial or accidentally skipped suites.
[CmdletBinding()]
param([switch]$NoBuild)
$ErrorActionPreference='Stop'
$results = Join-Path $PSScriptRoot '../artifacts/test-results'

# Use TRX class and method identities. Display names vary with theory arguments and the test adapter.
function Get-WatSourceGate([string]$Suite) {
    $required=@('NativeHostTests.TestProcessMatchesTarget')
    if ($Suite -eq 'WinAutoTask.Core.Tests') {
        $minimum=373
        $required+=@(
            'AgentResultTests','CalendarExceptionTests','ClickConfirmationTests','DayOffPlanTests'
            'DisplayDelayTests','DisplayReadinessTests','DisplayRequestTests','DisplayRestoreTests'
            'ExportFileTests','HotkeyBindingsTests','ImportCalendarTests','ImportDraftTests'
            'ImportJsonReviewTests','ImportRevisionTests','PausePreviewTests','PracticeTests'
            'ReadinessTests','ResumeNotesTests','RulesTests','ScheduleChangesTests','SkipPreviewTests'
            'DayOffConsentTests','DayOffExpiryTests','DisplayHotkeyQueueTests','ImportReliabilityTests'
            'HotkeyDeliveryTests','DisplayDelaySnapshotTests'
            'ActionGuardTests','ActionInputTests','ActionProcessTests','AgentLogQueueTests'
            'DisplayBoundaryTests','DisplayPreservationTests'
            'AvailableForecastTests.NextWarningCanExpireBeforeTheFirstOccurrence'
            'AvailableForecastTests.AnEditedTimeChecksBothPastAndCurrentClockLabels'
        )
    } elseif ($Suite -eq 'WinAutoTask.Tests') {
        $minimum=1246
        $required+=@(
            'AgentLaunchTests','CalendarRegistrationTests','ClickTargetTests','CompressionTests'
            'DisplayTargetTests','DisplayWatchTests','DraftAndResumeTests','EngineProbeTests'
            'HealthNoticeFileTests','HealthPipeFaultTests','HealthRegistrarHelperTests','HealthTests'
            'MeasurementTests.MeasurementScriptsPassSyntheticChecks','OperatorAccessTests','PendingRestartTests'
            'PipeIdentityTests','PipeSessionTests','SetupProcessTests','SetupRecoveryTests','SetupRetentionTests'
            'SetupServiceTests','SetupTests','SetupTimingTests','SlowRetryTests','TransportLinkTests'
            'DisplayOffGuardTests','HealthRestartReliabilityTests','ReleaseGateTests.SourceAndPackageChecksRejectIncompleteEvidence'
            # These regression groups share a partial class. A class match alone cannot detect their loss.
            'EngineTests.DisplayProfileRunsThroughFourHundredDaysOfTicksAndCalendarOverrides'
            'EngineTests.FourHundredDaysOfMonitorSlotsAreDeduplicatedAcrossDailyMaintenance'
            'EngineTests.YearOfflineNeverReplaysOrDuplicates'
            'EngineTests.EditDuringStorageWaitSuppressesWakeBeforeValidation'
            'EngineTests.LockedPulseOmitsAllHotkeysUntilFirstUnlockedReply'
            'EngineTests.ConfirmedLogoffCannotFollowAReplacementTray'
            'EngineTests.StoredSizeIncludesRevisionDigitsAndLegacyExcessCanBeReduced'
            'EngineTests.NeitherSaveNorTickCanPreserveAWarningAcrossAGap'
            'EngineTests.IncompatibleRestoreRetriesLeaveTheLiveProfileOpenAndUntouched'
            'EngineTests.UnacceptedForwardLeapCannotExpireClaimsOnRepeatedRestore'
            'EngineTests.OnlyAcknowledgedTimedPauseCanResumeAcrossRestart'
            'EngineTests.OnlyAnAcknowledgedUnchangedBindingSetCanBeOmitted'
            'EngineTests.BlockedBootAndCalendarAreSpentBeforeTimerResume'
            'EngineTests.BlockedIdleReportedJustAfterResumeDoesNotConsumeTheNextInputPeriod'
            'EngineTests.BlockedRollbackOvershootRequiresDurableReview'
            'EngineTests.TimedPauseExposesBothDeadlinesWhileSaving'
            'EngineTests.HomeDelayAndSkipUseTheSameFutureClaimFromTheStore'
            'EngineTests.IdleBoundaryUsesTheObservedOriginDespiteRoundingAndTransit'
            'EngineTests.Hotkey29CollectedOffCannotClaimAfterSleepOrBlockScheduledOn'
            'EngineTests.Hotkey29CountsWindowsQueueAndTransportAgeAtClaim'
            'EngineTests.LegacyCombinedSettingsAndSchedulesProtectBulkRemovals'
            'EngineTests.AcceptedClockRestartBlocksANewLeapBeforeTimerResume'
            'EngineTests.OldTimerCannotReturnAfterFlushedCancellation'
            'EngineTests.TimedReleaseBusySurvivesRestartUnlessOperatorCancels'
            'EngineTests.ResumeDoesNotOutliveTheReviewedPowerWindow'
            'EngineTests.OnlyARealNextHistoryPageIsOfferedAndSummaryRemembersEviction'
            'EngineTests.Jobs29InputStaysWithTheSignInAtClaim'
            'EngineTests.Jobs29BlockedConsoleReadAllowsDisplayAndCannotUndoSwitch'
            'EngineTests.OnlyACommittedEditRecoversItsOwnSnapshotAcrossTwoRestarts'
            'EngineTests.PublicationSharingViolationRecoversWithoutRestartOrRotatingAgain'
            'EngineTests.ArchivePublicationRejectsDamagedLiveOwnerBeforeRotation'
            'EngineTests.RestoreLedgerClockCorrectionCannotAgeOutTheUnverifiedOriginal'
            'EngineTests.RestoreLedgerIncompleteLiveClaimsRequireReviewBeforeMigration'
            'SetupServiceTests.AmbiguousServiceStateLeavesPendingAndRegistrationUntouched'
            'SetupServiceTests.LaterManualStopWinsEvenBeforePolicyRestorationFinished'
            'SetupRecoveryTests.LockedVersionIsRetriedBeforePruningEvenAfterAnotherRepair'
            'SetupRecoveryTests.DamagedVersionNoteCannotRelabelNewDataAsLegacy'
            'SetupRecoveryTests.DeferredCopiesAcrossClockChangesKeepTheLastCompatibleProfile'
            'SetupRecoveryTests.PersistentMetadataLockProtectsOnlyTheUnresolvedSourceAndLatestRepair'
            'SetupServiceTests.UncommittedStartKeepsAStopAndReportsItOnce'
            'SetupRecoveryTests.InterruptedReinstallAfterRemovalKeepsTheOriginalProfile'
            'HealthObservationTests','HealthEvidenceTests'
            'EngineTests.SlowSaveKeepsElapsedTimeSleepAndClockChangesDistinct'
            'EngineTests.AFullProfileCanBeSwitchedOffInPartsAndImportedWithoutReactivation'
            'EngineTests.PausedBatchUsesBoundedCommitsAndAdvancesOnlyAfterRecording'
            'EngineTests.RepeatedIdlePulseReusesTheSamePeriodAcrossAllRules'
            'EngineTests.SchedulerClockRestartRetiresEntireInterruptedPauseBatch'
            'EngineTests.ResumeCommitIsAnIdleBoundary'
            'EngineTests.RestoredProfileCanReviewAnInterruptedPauseWithoutRestarting'
            'EngineTests.AcceptedClockRestartKeepsClaimsOnTheSameBootOnly'
            'EngineTests.StorageReviewOrphanSidecarCannotReplaceTheLastGoodBackup'
            'EngineTests.ConsoleDeadlineStartsBeforeThePowerWorkerIsQueued'
            'EngineTests.DispatchCancellationWhileReadingNeverDelivers'
            'EngineTests.TrayDeadlineReturnsEarlierWorkBeforeReadingTheConsole'
            'EngineTests.InterruptedDisplayCollisionSurvivesPartialWrites'
            'EngineTests.PostCommitBusyReportsSavedStateAndNeverReplaysBlockedSlots'
        )
    } else {throw "Unknown suite $Suite"}
    $names=@($required | ForEach-Object {"WinAutoTask.Tests.$_"})
    if ($Suite -eq 'WinAutoTask.Core.Tests') {
        $names+='WinAutoTask.Core.Tests.HealthNoticeTests','WinAutoTask.Core.Tests.ImportCapacityTests',
            'WinAutoTask.Core.Tests.TargetComparisonTests'
    }
    [pscustomobject]@{Minimum=$minimum;Required=$names}
}

function Assert-WatSourceResults([string]$Suite, [xml]$Trx) {
    $gate=Get-WatSourceGate $Suite
    $run=$Trx.TestRun
    $summary=$run.ResultSummary
    if ($summary -isnot [Xml.XmlElement] -or $summary.GetAttribute('outcome') -cne 'Completed') {throw "Incomplete $Suite"}
    $counts=$summary.Counters
    $passed=0
    if ($counts -isnot [Xml.XmlElement] -or ![int]::TryParse($counts.GetAttribute('passed'),[ref]$passed) -or
        $passed -lt $gate.Minimum -or $counts.GetAttribute('total') -cne "$passed" -or
        $counts.GetAttribute('executed') -cne "$passed") {throw "Incomplete $Suite"}
    # A contradictory summary cannot certify an otherwise green result list.
    foreach ($counter in 'failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable',
        'notExecuted','disconnected','warning','completed','inProgress','pending') {
        if ($counts.HasAttribute($counter) -and $counts.GetAttribute($counter) -ne '0') {throw "Incomplete $Suite"}
    }

    # A definition by itself proves discovery only. Require one distinct passed execution per definition.
    $definitions=@{}
    foreach ($test in $run.TestDefinitions.UnitTest) {
        if ([string]::IsNullOrWhiteSpace($test.id) -or $definitions.ContainsKey($test.id)) {throw "Incomplete $Suite"}
        $definitions.Add($test.id,$test)
    }
    $executions=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $classes=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $methods=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $rows=@($run.Results.UnitTestResult)
    if ($rows.Count -ne $passed -or $definitions.Count -ne $passed) {throw "Incomplete $Suite"}
    foreach ($row in $rows) {
        $test=$definitions[$row.testId]
        if (!$test -or [string]::IsNullOrWhiteSpace($row.executionId) -or $test.Execution.id -ne $row.executionId -or
            !$executions.Add($row.executionId) -or $row.GetAttribute('outcome') -cne 'Passed') {
            throw "Incomplete $Suite"
        }
        $definitions.Remove($row.testId)
        $method=$test.TestMethod
        if ($method -isnot [Xml.XmlElement] -or !$method.className -or !$method.name) {throw "Incomplete $Suite"}
        [void]$classes.Add($method.className)
        [void]$methods.Add("$($method.className).$($method.name)")
    }
    $missing=@($gate.Required | Where-Object {
        if ($_.EndsWith('Tests')) {!$classes.Contains($_)} else {!$methods.Contains($_)}
    })
    if ($missing.Count) {throw "Incomplete $Suite. Missing passed tests for $($missing -join ', ')"}
}

function Invoke-SourceTests([string]$Suite) {
    $option = if ($NoBuild) { '--no-build' } else { '--no-restore' }
    $log = "$Suite-$([guid]::NewGuid().ToString('N')).trx"
    dotnet test "$PSScriptRoot/../tests/$Suite" -c Release $option --logger "trx;LogFileName=$log" --results-directory $results
    if ($LASTEXITCODE) { throw "Tests failed in $Suite" }
    [xml]$trx=Get-Content -Raw -LiteralPath (Join-Path $results $log)
    Assert-WatSourceResults $Suite $trx
}
Invoke-SourceTests 'WinAutoTask.Core.Tests'
if ($PSVersionTable.PSEdition -eq 'Desktop' -or $IsWindows) {Invoke-SourceTests 'WinAutoTask.Tests'}
