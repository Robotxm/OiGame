$ErrorActionPreference = 'Stop'
[xml]$project = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src/OiGame.App/OiGame.App.csproj') -Raw
$executable = Join-Path $PSScriptRoot ("artifacts/OiGame-{0}/OiGame.exe" -f $project.Project.PropertyGroup.Version)
if (!(Test-Path -LiteralPath $executable)) {
    & (Join-Path $PSScriptRoot 'build.ps1') -Publish
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
}
Start-Process -FilePath $executable
