#Requires -Version 7.2
<#
.SYNOPSIS
    Samples an existing Luma tray process without opening the UI or talking to any device.
    Before comparing runs, check the active effect, screen mode and idle timeout.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 60)][int] $Rounds = 6,
    [ValidateRange(5, 300)][int] $Interval = 20
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows) { throw 'Requires Windows.' }

if (-not ('Luma.SampleClock' -as [type])) {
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

$owner = @(Get-Process -Name Luma)
if ($owner.Count -ne 1) { throw 'Close the Luma panel to the tray and wait for it to exit.' }
$process = $owner[0]
$logical = [int]$env:NUMBER_OF_PROCESSORS
$clock = [Diagnostics.Stopwatch]::StartNew()
function Get-LumaCounters {
    $rows = Get-CimInstance -ClassName Win32_Process -Verbose:$false -Filter "Name='Luma.exe' OR Name='OpenRGB.exe'" -Property @(
        'Name', 'ProcessId', 'KernelModeTime', 'UserModeTime', 'WriteOperationCount', 'PrivatePageCount'
    )
    $now = $clock.Elapsed.TotalSeconds
    $app = @($rows | Where-Object Name -EQ 'Luma.exe')
    $engine = @($rows | Where-Object Name -EQ 'OpenRGB.exe')
    $process.Refresh()
    if ($app.Count -ne 1 -or $app[0].ProcessId -ne $process.Id -or $process.HasExited -or
        $process.MainWindowHandle -ne 0 -or $engine.Count -gt 1) {
        throw 'Expected one Luma tray process and at most one OpenRGB process.'
    }
    [pscustomobject]@{
        Time = $now
        Cpu = $app[0].KernelModeTime + $app[0].UserModeTime
        Cycles = [Luma.SampleClock]::Cycles($process.Handle)
        Writes = $app[0].WriteOperationCount
        Private = $app[0].PrivatePageCount
        Engine = if ($engine.Count) { $engine[0].ProcessId } else { 0 }
        EngineCpu = if ($engine.Count) { $engine[0].KernelModeTime + $engine[0].UserModeTime } else { 0 }
        EngineWrites = if ($engine.Count) { $engine[0].WriteOperationCount } else { 0 }
        EnginePrivate = if ($engine.Count) { $engine[0].PrivatePageCount } else { 0 }
    }
}

function Measure-LumaInterval($Start, $End, $Label) {
    if ($End.Engine -ne $Start.Engine) { throw 'OpenRGB process changed during sampling.' }
    $seconds = $End.Time - $Start.Time
    $scale = 100 / (1e7 * $logical * $seconds)
    $luma = ($End.Cpu - $Start.Cpu) * $scale
    $openRgb = ($End.EngineCpu - $Start.EngineCpu) * $scale
    [pscustomobject]@{
        Window = $Label
        Seconds = [math]::Round($seconds, 2)
        LumaCPUPercent = [math]::Round($luma, 4)
        OpenRGBCPUPercent = [math]::Round($openRgb, 4)
        CombinedCPUPercent = [math]::Round($luma + $openRgb, 4)
        LumaMcyclesPerSec = [math]::Round(($End.Cycles - $Start.Cycles) / $seconds / 1e6, 2)
        LumaWritesPerSec = [math]::Round(($End.Writes - $Start.Writes) / $seconds, 2)
        OpenRGBWritesPerSec = [math]::Round(($End.EngineWrites - $Start.EngineWrites) / $seconds, 2)
        LumaPrivateMiB = [math]::Round($End.Private / 1MB, 2)
        OpenRGBPrivateMiB = [math]::Round($End.EnginePrivate / 1MB, 2)
        CombinedPrivateMiB = [math]::Round(($End.Private + $End.EnginePrivate) / 1MB, 2)
    }
}

try {
    $null = Get-LumaCounters
    $first = $last = Get-LumaCounters
    Write-Verbose "Logical processors $logical, Luma PID $($process.Id), OpenRGB PID $($first.Engine)"
    for ($i = 1; $i -le $Rounds; ++$i) {
        $remaining = $first.Time + $Interval * $i - $clock.Elapsed.TotalSeconds
        Start-Sleep -Milliseconds ([int][math]::Max(1, 1000 * $remaining))
        $current = Get-LumaCounters
        Measure-LumaInterval $last $current $i
        $last = $current
    }
    Measure-LumaInterval $first $last 'Overall'
} finally {
    $process.Dispose()
}
