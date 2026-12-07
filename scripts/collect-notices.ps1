param([Parameter(Mandatory)][string]$PublishRoot)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$target = Join-Path $PublishRoot 'licenses'
New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item -LiteralPath (Join-Path $project 'docs/licenses/SQLitePCLRaw-LICENSE.txt') -Destination (Join-Path $target 'SQLitePCLRaw-Apache-2.0.txt')
Copy-Item -LiteralPath (Join-Path $project 'LICENSE') -Destination (Join-Path $PublishRoot 'LICENSE')
Copy-Item -LiteralPath (Join-Path $project 'NOTICE') -Destination (Join-Path $PublishRoot 'NOTICE')
Copy-Item -LiteralPath (Join-Path $project 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $PublishRoot 'THIRD_PARTY_NOTICES.md')
