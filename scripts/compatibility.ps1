#Requires -Version 7.2
# Controller-family statistics, never a percentage of installed or working devices.
[CmdletBinding()]
param([string] $Catalog = (Join-Path $PSScriptRoot '../.tools/official/devices11.csv'), [switch] $Fetch)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_PROCESSOR_COUNT = '1'
$source = 'https://openrgb.org/data/supported_devices_1.1.csv'
$expected = 'D481F2BCB2DE970849F29AC9523401189A2AD0594BB7D478680854CBD1502E97'
$path = [IO.Path]::GetFullPath($Catalog)
if (-not [IO.File]::Exists($path)) {
    if (-not $Fetch) { throw "Supply the OpenRGB 1.1 CSV with -Catalog or explicitly choose -Fetch." }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $temp = "$path.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        Invoke-WebRequest -Uri $source -OutFile $temp -TimeoutSec 90
        if ((Get-FileHash -LiteralPath $temp).Hash -ne $expected) { throw 'The published data changed. Inspect before updating the pin.' }
        [IO.File]::Move($temp, $path, $false)
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
if ((Get-FileHash -LiteralPath $path).Hash -ne $expected) { throw 'Unrecognized catalog digest.' }
$rows = @(Import-Csv -LiteralPath $path -Encoding utf8)
function Measure-LumaFamily([string] $Category, [array] $Family) {
    $yes = $no = $warn = $blocked = $unknown = 0
    foreach ($row in $Family) {
        switch ($row.Direct.Replace([char]0xfe0f, [char]32).Trim()) {
            '✔' { $yes++ }
            '❌' { $no++ }
            '🚨' { $warn++ }
            '🚫' { $blocked++ }
            default { $unknown++ }
        }
    }
    [pscustomobject]@{Category=$Category; Entries=$Family.Count; Direct=$yes; No=$no; Warning=$warn; Blocked=$blocked; Other=$unknown}
}
Measure-LumaFamily 'All controller entries' $rows
foreach ($group in $rows | Group-Object Category | Sort-Object Count -Descending) {
    Measure-LumaFamily $group.Name $group.Group
}
