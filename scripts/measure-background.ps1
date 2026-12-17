#Requires -Version 7.2
<#
.SYNOPSIS
    Samples an existing Luma tray process without opening the UI or talking to any device.
    Before comparing runs, check the active effect, screen mode and idle timeout.
.PARAMETER CountersOnly
    Use Windows performance counters without requesting a process handle for cycle counts.
    This is also the automatic fallback when Luma runs at a higher privilege level.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 60)][int] $Rounds = 6,
    [ValidateRange(5, 300)][int] $Interval = 20,
    [switch] $CountersOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'Requires Windows.' }

$owner = @(Get-Process -Name Luma)
if ($owner.Count -ne 1) { throw 'Close the Luma panel to the tray and wait for it to exit.' }
$process = $owner[0]
$logical = [int]$env:NUMBER_OF_PROCESSORS
if ($logical -lt 1) { throw 'Logical processor count unavailable.' }
$cycleHandle = [IntPtr]::Zero
if (-not $CountersOnly) {
    try {
        $handle = $process.Handle
        if ($null -ne $handle) { $cycleHandle = $handle }
    } catch [System.ComponentModel.Win32Exception], [System.UnauthorizedAccessException], [System.Management.Automation.GetValueInvocationException] {
        Write-Verbose 'Process handle unavailable. Using public performance counters.'
    }
}
if ($cycleHandle -ne [IntPtr]::Zero -and -not ('Luma.SampleClock' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace Luma {
    public static class SampleClock {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool QueryProcessCycleTime(IntPtr handle, out ulong value);
        public static ulong Cycles(IntPtr handle) {
            if (!QueryProcessCycleTime(handle, out ulong count))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return count;
        }
    }
}
'@
}

$clock = [Diagnostics.Stopwatch]::new()
$fields = @('IDProcess','ElapsedTime','Timestamp_Sys100NS','PercentProcessorTime','IOWriteOperationsPersec',
    'PrivateBytes','WorkingSet','WorkingSetPrivate')
function Get-LumaCounters {
    $rows = Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -Verbose:$false -Filter "Name LIKE 'Luma%' OR Name LIKE 'OpenRGB%'" -Property (@('Name') + $fields)
    $app = @($rows | Where-Object Name -Match '^Luma(#\d+)?$')
    $engine = @($rows | Where-Object Name -Match '^OpenRGB(#\d+)?$')
    $process.Refresh()
    if ($app.Count -ne 1 -or $app[0].IDProcess -ne $process.Id -or
        $process.MainWindowHandle -ne 0 -or $engine.Count -gt 1) {
        throw 'Expected one Luma tray process and at most one OpenRGB process.'
    }
    foreach ($p in ($app + $engine)) {
        foreach ($key in $fields) {
            if ($null -eq $p.$key) { throw "Unavailable performance counter $key" }
        }
    }
    # These are raw cumulative values despite the percent/per-second names.
    [pscustomobject]@{
        Time = $app[0].Timestamp_Sys100NS
        Started = $app[0].ElapsedTime
        Cpu = $app[0].PercentProcessorTime
        Cycles = if ($cycleHandle -ne [IntPtr]::Zero) { [Luma.SampleClock]::Cycles($cycleHandle) }
        Writes = $app[0].IOWriteOperationsPersec
        Private = $app[0].PrivateBytes
        Working = $app[0].WorkingSet
        ResidentPrivate = $app[0].WorkingSetPrivate
        Engine = if ($engine.Count) { $engine[0].IDProcess } else { 0 }
        EngineStarted = if ($engine.Count) { $engine[0].ElapsedTime } else { 0 }
        EngineCpu = if ($engine.Count) { $engine[0].PercentProcessorTime } else { 0 }
        EngineWrites = if ($engine.Count) { $engine[0].IOWriteOperationsPersec } else { 0 }
        EnginePrivate = if ($engine.Count) { $engine[0].PrivateBytes } else { 0 }
        EngineWorking = if ($engine.Count) { $engine[0].WorkingSet } else { 0 }
        EngineResidentPrivate = if ($engine.Count) { $engine[0].WorkingSetPrivate } else { 0 }
    }
}

function Measure-LumaInterval($Start, $End, $Label) {
    if ($End.Started -ne $Start.Started -or $End.Engine -ne $Start.Engine -or $End.EngineStarted -ne $Start.EngineStarted) {
        throw 'Process changed during sampling.'
    }
    if ($End.Time -le $Start.Time -or $End.Cpu -lt $Start.Cpu -or $End.EngineCpu -lt $Start.EngineCpu -or
        $End.Writes -lt $Start.Writes -or $End.EngineWrites -lt $Start.EngineWrites) { throw 'Performance counters reset.' }
    $seconds = ($End.Time - $Start.Time) / 1e7
    $scale = 100 / (1e7 * $logical * $seconds)
    $luma = ($End.Cpu - $Start.Cpu) * $scale
    $openRgb = ($End.EngineCpu - $Start.EngineCpu) * $scale
    [pscustomobject]@{
        Window = $Label
        Seconds = [math]::Round($seconds, 2)
        LumaCPUPercent = [math]::Round($luma, 4)
        OpenRGBCPUPercent = [math]::Round($openRgb, 4)
        CombinedCPUPercent = [math]::Round($luma + $openRgb, 4)
        LumaMcyclesPerSec = if ($null -ne $End.Cycles) { [math]::Round(($End.Cycles - $Start.Cycles) / $seconds / 1e6, 2) }
        LumaWritesPerSec = [math]::Round(($End.Writes - $Start.Writes) / $seconds, 2)
        OpenRGBWritesPerSec = [math]::Round(($End.EngineWrites - $Start.EngineWrites) / $seconds, 2)
        LumaPrivateMiB = [math]::Round($End.Private / 1MB, 2)
        OpenRGBPrivateMiB = [math]::Round($End.EnginePrivate / 1MB, 2)
        CombinedPrivateMiB = [math]::Round(($End.Private + $End.EnginePrivate) / 1MB, 2)
        CombinedWorkingSetMiB = [math]::Round(($End.Working + $End.EngineWorking) / 1MB, 2)
        CombinedPrivateWorkingSetMiB = [math]::Round(($End.ResidentPrivate + $End.EngineResidentPrivate) / 1MB, 2)
        MeanCombinedPrivateMiB = [math]::Round($privateTotal / $sampleCount / 1MB, 2)
        MeanCombinedWorkingSetMiB = [math]::Round($workingTotal / $sampleCount / 1MB, 2)
        MeanCombinedPrivateWorkingSetMiB = [math]::Round($residentPrivateTotal / $sampleCount / 1MB, 2)
    }
}

try {
    $first = $last = Get-LumaCounters
    $clock.Restart()
    $sampleCount = 1
    $privateTotal = $first.Private + $first.EnginePrivate
    $workingTotal = $first.Working + $first.EngineWorking
    $residentPrivateTotal = $first.ResidentPrivate + $first.EngineResidentPrivate
    Write-Verbose "Logical processors $logical, Luma PID $($process.Id), OpenRGB PID $($first.Engine)"
    for ($i = 1; $i -le $Rounds; ++$i) {
        $remaining = $Interval * $i - $clock.Elapsed.TotalSeconds
        Start-Sleep -Milliseconds ([int][math]::Max(1, 1000 * $remaining))
        $current = Get-LumaCounters
        $sampleCount++
        $privateTotal += $current.Private + $current.EnginePrivate
        $workingTotal += $current.Working + $current.EngineWorking
        $residentPrivateTotal += $current.ResidentPrivate + $current.EngineResidentPrivate
        Measure-LumaInterval $last $current $i
        $last = $current
    }
    Measure-LumaInterval $first $last 'Overall'
} finally {
    $process.Dispose()
}
