$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    foreach ($project in @('Sdk', 'Monitoring', 'Lighting', 'Configuration')) {
        dotnet run --project "tests/OiGame.$project.Tests/OiGame.$project.Tests.csproj" -c Release
        if ($LASTEXITCODE -ne 0) { throw "$project tests failed." }
    }
} finally { Pop-Location }
