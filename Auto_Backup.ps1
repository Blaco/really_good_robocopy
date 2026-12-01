[CmdletBinding()]
param([switch] $ShowWindow)

$ErrorActionPreference = 'Stop'
$folders = @(
    $PSScriptRoot
    (Join-Path $PSScriptRoot 'artifacts\app')
    (Join-Path $PSScriptRoot 'Backup.App\bin\Release\net10.0-windows')
)
foreach ($folder in $folders) {
    $app = Join-Path $folder 'ReallyGoodRobocopy.exe'
    if (Test-Path -LiteralPath $app -PathType Leaf) {
        if ($ShowWindow) {
            Start-Process -FilePath $app
        } else {
            Start-Process -FilePath $app -ArgumentList '--tray' -WindowStyle Hidden
        }
        return
    }
}
throw 'Build or publish ReallyGoodRobocopy.exe first. See README.md.'
