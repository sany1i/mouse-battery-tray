param([string]$OutputPath)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if ($OutputPath) {
    $outFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
} else {
    $outputDirectory = $PSScriptRoot
    if ((Split-Path -Leaf $PSScriptRoot) -eq '源码' -and
        !(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'README.md') -PathType Leaf)) {
        $outputDirectory = Split-Path -Parent $PSScriptRoot
    }
    $outFile = Join-Path $outputDirectory '外设电量.exe'
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $options = '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
        ("/out:$outFile"), '/win32manifest:app.manifest', '/win32icon:app.ico',
        '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
    & $compiler $options MouseBatteryTray.cs TaskbarLabel.cs Receiver.cs StandardHid.cs VendorHid.cs CustomRules.cs DeviceInventory.cs BatteryHistory.cs BatteryRenderer.cs FluentMenu.cs HistoryWindow.cs
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
}
finally {
    Pop-Location
}


