param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Release', [switch]$Publish)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build OiGame.slnx -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    if ($Publish) {
        [xml]$project = Get-Content -LiteralPath 'src/OiGame.App/OiGame.App.csproj' -Raw
        $publishDirectory = Join-Path $PSScriptRoot ("artifacts/OiGame-{0}" -f $project.Project.PropertyGroup.Version)
        dotnet publish src/OiGame.App/OiGame.App.csproj -c $Configuration -r win-x64 --self-contained true -o $publishDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
        $resources = @('OiGame.exe', 'OiGame.dll', 'LibreHardwareMonitorLib.dll', 'PawnIO_setup.exe', 'licenses/THIRD-PARTY-NOTICES.txt',
                       'licenses/MPL-2.0.txt', 'licenses/LGPL-2.1.txt', 'licenses/PawnIO.Modules-0.2.2-source.zip',
                       'OiGame.pri', 'MainWindow.xbf', 'App.xbf', 'MonitoringView.xbf',
                       'BasicLightingView.xbf', 'LightingIcons.xbf', 'SettingsRow.xbf',
                       'WinUIEditor.dll', 'WinUIEditorCsWinRT.dll', 'WinUIEditor.pri', 'WinUIEdit.LICENSE.txt')
        foreach ($resource in $resources) {
            if (!(Test-Path -LiteralPath (Join-Path $publishDirectory $resource))) { throw "Publish resource missing: $resource" }
        }
        if (Test-Path -LiteralPath (Join-Path $publishDirectory 'Assets')) { throw 'Unexpected Assets directory in publish output.' }
        $app = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $publishDirectory 'OiGame.dll')))
        $embedded = $app.GetManifestResourceNames()
        foreach ($scale in 100, 125, 150, 175, 200, 250, 300, 400) {
            if ($embedded -cnotcontains "OiGame.scale-$scale.png") { throw "Embedded icon missing at $scale%." }
        }
        if (Get-ChildItem -LiteralPath $publishDirectory -Recurse -File | Where-Object { $_.Name -match 'HWiNFO.*\.dll$|^OiGame\.Hardware\.Monitoring\.dll$' }) {
            throw 'Obsolete monitoring files found. Publish to a clean directory.'
        }
        if ($embedded -match 'PawnIO_setup\.exe$') { throw 'The installer must be a separate file.' }
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $publishDirectory 'PawnIO_setup.exe')
        if ($signature.Status -ne 'Valid') { throw "PawnIO signature verification failed: $($signature.Status)" }
        dotnet run --no-build --project tools/OiGame.SdkCheck -c $Configuration -- $publishDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Published PawnIO installer verification failed.' }
    }
} finally { Pop-Location }
