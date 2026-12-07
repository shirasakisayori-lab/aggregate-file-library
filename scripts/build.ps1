[CmdletBinding()]
param([string]$PublishRoot = '')
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$app = Join-Path $project 'src/FileLibrary.App.csproj'
$config = Join-Path $project 'NuGet.Config'
Push-Location -LiteralPath $project
try {
    if ((& dotnet --version) -ne '10.0.401' -or $LASTEXITCODE -ne 0) {
        throw 'Install the .NET SDK version pinned by global.json before building.'
    }
    if (-not $PublishRoot) { $PublishRoot = Join-Path $project 'publish/win-x64' }
    & dotnet restore $app -r win-x64 -p:SelfContained=true --configfile $config --locked-mode
    if ($LASTEXITCODE -ne 0) { throw "Restore failed ($LASTEXITCODE)." }
    & dotnet publish $app -c Release -r win-x64 --self-contained true --no-restore -p:DebugType=none -p:DebugSymbols=false -p:Deterministic=true -p:ContinuousIntegrationBuild=true -o $PublishRoot
    if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
    & (Join-Path $PSScriptRoot 'collect-notices.ps1') -PublishRoot $PublishRoot
} finally { Pop-Location }
