using System.Diagnostics;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class ReleaseGateTests
{
    [Fact]
    public async Task SourceAndPackageChecksRejectIncompleteEvidence()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "WinAutoTask.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            WorkingDirectory = Path.Combine(root.FullName, "scripts"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Remove("PSModulePath");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", Checks }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        Assert.True(process.ExitCode == 0, await output + await error);
        Assert.Contains("PASS release gates", await output);
    }

    // Load just the pure validators. Never invoke dotnet test recursively or build or start a package.
    const string Checks = """
        $ErrorActionPreference='Stop'
        Set-StrictMode -Version Latest
        $wanted='Get-WatSourceGate','Assert-WatSourceResults','Assert-WatCountdown','Assert-WatUiChecks'
        foreach($file in 'Test-Source.ps1','Test-Package.ps1'){
            $tokens=$errors=$null
            $tree=[Management.Automation.Language.Parser]::ParseFile((Join-Path $pwd $file),[ref]$tokens,[ref]$errors)
            if($errors){throw $errors[0]}
            if($file -eq 'Test-Package.ps1'){
                # Bind the public parameters without executing the package script.
                $bind=[scriptblock]::Create($tree.ParamBlock.Extent.Text + [Environment]::NewLine + '$Screens')
                foreach($arch in 'x64','arm64'){
                    if((& $bind -Arch $arch) -ne 'artifacts/screens'){throw "Unexpected default screens path on $arch"}
                    if((& $bind -Arch $arch -Screens 'alternate [test] folder') -ne 'alternate [test] folder'){throw "Invalid screens override on $arch"}
                }
            }
            foreach($fn in $tree.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $wanted -contains $n.Name},$true)){
                . ([scriptblock]::Create($fn.Extent.Text))
            }
        }
        function Expect-Rejection([scriptblock]$check,[string]$message){
            try{& $check}catch{if($_.Exception.Message -like "$message*"){return};throw}
            throw "Expected rejection: $message"
        }
        foreach($suite in 'WinAutoTask.Core.Tests','WinAutoTask.Tests'){
            $gate=Get-WatSourceGate $suite
            $core=$suite -eq 'WinAutoTask.Core.Tests'
            $baseline=if($core){373}else{1246}
            if($gate.Minimum -ne $baseline){throw "Unexpected baseline for $suite"}
            foreach($count in ($baseline-1),$baseline,($baseline+1)){
                $definitions=for($i=0;$i -lt $count;$i++){
                    $class='WinAutoTask.Tests.ExtraTests';$method="Extra$i"
                    if($i -lt $gate.Required.Count){
                        $class=$gate.Required[$i]
                        if($class -match '^(.+\.[^.]+Tests)\.([^.]+)$'){$class=$Matches[1];$method=$Matches[2]}
                    }
                    "<UnitTest id='$i'><Execution id='e$i'/><TestMethod className='$class' name='$method'/></UnitTest>"
                }
                $rows=for($i=0;$i -lt $count;$i++){"<UnitTestResult testId='$i' executionId='e$i' outcome='Passed'/>"}
                [xml]$trx="<TestRun><ResultSummary outcome='Completed'><Counters total='$count' executed='$count' passed='$count'/></ResultSummary>
                    <TestDefinitions>$definitions</TestDefinitions><Results>$rows</Results></TestRun>"
                if($count -lt $baseline){Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite";continue}
                Assert-WatSourceResults $suite $trx
            }
            # Completed, counters and individual executions must agree.
            $summary=$trx.TestRun.ResultSummary
            foreach($status in 'Aborted','Failed','Pending',''){
                $summary.outcome=$status
                Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite"
            }
            $summary.outcome='Completed'
            foreach($counter in 'failed','timeout','notExecuted','inconclusive','aborted','pending'){
                $summary.Counters.SetAttribute($counter,'1')
                Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite"
                $summary.Counters.SetAttribute($counter,'0')
            }
            Assert-WatSourceResults $suite $trx
            # A skip, a duplicate result or unrelated new tests cannot replace the missing group.
            $row=$trx.TestRun.Results.UnitTestResult[1]
            $row.outcome='NotExecuted'
            Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite"
            $row.outcome='Passed';$row.testId='0';$row.executionId='e0'
            Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite"
            $row.testId='1';$row.executionId='e1'
            $groups=if($core){
                'ImportCalendarTests','DayOffConsentTests','DayOffExpiryTests','DisplayHotkeyQueueTests','ImportReliabilityTests'
                'DisplayDelaySnapshotTests','HotkeyDeliveryTests'
                'AvailableForecastTests.NextWarningCanExpireBeforeTheFirstOccurrence'
                'AvailableForecastTests.AnEditedTimeChecksBothPastAndCurrentClockLabels'
            }else{
                'DisplayOffGuardTests','HealthRestartReliabilityTests','ReleaseGateTests.SourceAndPackageChecksRejectIncompleteEvidence'
                'EngineTests.DisplayProfileRunsThroughFourHundredDaysOfTicksAndCalendarOverrides'
                'EngineTests.FourHundredDaysOfMonitorSlotsAreDeduplicatedAcrossDailyMaintenance'
                'EngineTests.YearOfflineNeverReplaysOrDuplicates'
                'EngineTests.LockedPulseOmitsAllHotkeysUntilFirstUnlockedReply'
                'EngineTests.OnlyAnAcknowledgedUnchangedBindingSetCanBeOmitted'
                'EngineTests.BlockedBootAndCalendarAreSpentBeforeTimerResume'
                'EngineTests.AcceptedClockRestartBlocksANewLeapBeforeTimerResume'
                'EngineTests.IdleBoundaryUsesTheObservedOriginDespiteRoundingAndTransit'
                'EngineTests.Hotkey29CountsWindowsQueueAndTransportAgeAtClaim'
                'SetupRecoveryTests.DamagedVersionNoteCannotRelabelNewDataAsLegacy'
                'SetupRecoveryTests.DeferredCopiesAcrossClockChangesKeepTheLastCompatibleProfile'
                'SetupRecoveryTests.PersistentMetadataLockProtectsOnlyTheUnresolvedSourceAndLatestRepair'
                'EngineTests.OldTimerCannotReturnAfterFlushedCancellation'
                'EngineTests.TimedReleaseBusySurvivesRestartUnlessOperatorCancels'
                'EngineTests.Jobs29InputStaysWithTheSignInAtClaim'
                'EngineTests.PublicationSharingViolationRecoversWithoutRestartOrRotatingAgain'
                'EngineTests.ArchivePublicationRejectsDamagedLiveOwnerBeforeRotation'
                'EngineTests.RestoreLedgerIncompleteLiveClaimsRequireReviewBeforeMigration'
                'SetupServiceTests.AmbiguousServiceStateLeavesPendingAndRegistrationUntouched'
                'SetupRecoveryTests.LockedVersionIsRetriedBeforePruningEvenAfterAnotherRepair'
            }
            foreach($group in $groups){
                $index=[array]::IndexOf($gate.Required,"WinAutoTask.Tests.$group")
                if($index -lt 0){throw "Unprotected group $group"}
                $test=$trx.TestRun.TestDefinitions.UnitTest[$index].TestMethod
                $field=if($group.Contains('.')){'name'}else{'className'}
                $original=$test.$field
                $test.$field+='Other'
                Expect-Rejection {Assert-WatSourceResults $suite $trx} "Incomplete $suite. Missing passed tests for WinAutoTask.Tests.$group"
                $test.$field=$original
            }
        }
        Assert-WatCountdown 'PASS countdown check: 540 layouts, 8 decisions' 0
        Expect-Rejection {Assert-WatCountdown 'PASS countdown check: 540 layouts, 7 decisions' 0} 'Offline countdown'
        $ui=@('PASS pause queue-ko','PASS edit journey-ko: verified','PASS holiday and skip expiry-ko','PASS (ko): finished')
        Assert-WatUiChecks $ui 0 ko
        foreach($omit in $ui){
            Expect-Rejection {Assert-WatUiChecks @($ui | Where-Object { $_ -ne $omit }) 0 ko} 'UI checks'
        }
        Expect-Rejection {Assert-WatUiChecks 'PASS (ko): finished' 0 en} 'UI checks'
        Expect-Rejection {Assert-WatUiChecks 'PASS (en): finished' 1 en} 'UI checks'
        'PASS release gates'
        """;
}
