[CmdletBinding()]
param(
    [switch] $RefreshSpecs
)

$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$specsRoot = Join-Path $projectRoot 'Specs'
$clientRoot = Join-Path $projectRoot 'Client'

$v2Official = Join-Path $specsRoot 'clickup-api-v2.official.json'
$v3Official = Join-Path $specsRoot 'clickup-api-v3.official.json'
$v2Prepared = Join-Path $specsRoot 'clickup-api-v2.kiota.json'
$v3Prepared = Join-Path $specsRoot 'clickup-api-v3.kiota.json'
$preparerProject = Join-Path $PSScriptRoot 'ClickUp.OpenApiPrep\ClickUp.OpenApiPrep.csproj'
$preparerDll = Join-Path $PSScriptRoot 'ClickUp.OpenApiPrep\bin\Release\net10.0\ClickUp.OpenApiPrep.dll'

New-Item -ItemType Directory -Path $specsRoot -Force | Out-Null

$needsSpecDownload = $RefreshSpecs
if (-not $needsSpecDownload) {
    foreach ($description in @($v2Official, $v3Official)) {
        if (-not (Test-Path -LiteralPath $description -PathType Leaf)) {
            $needsSpecDownload = $true
            break
        }
    }
}

if ($needsSpecDownload) {
    Invoke-WebRequest `
        -Uri 'https://developer.clickup.com/openapi/clickup-api-v2-reference.json' `
        -OutFile $v2Official
    Invoke-WebRequest `
        -Uri 'https://developer.clickup.com/openapi/ClickUp_PUBLIC_API_V3.yaml' `
        -OutFile $v3Official
}

foreach ($description in @($v2Official, $v3Official)) {
    if (-not (Test-Path -LiteralPath $description -PathType Leaf)) {
        throw "Failed to obtain OpenAPI description: $description."
    }
}

dotnet build $preparerProject `
    --configuration Release `
    --nologo `
    --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Failed to build the ClickUp OpenAPI preparation tool.' }

dotnet $preparerDll `
    $v2Official $v2Prepared `
    --resolve-path-refs `
    --strip-path-prefix '/v2' `
    --base-url 'https://api.clickup.com/api/v2'
if ($LASTEXITCODE -ne 0) { throw 'Failed to prepare the ClickUp v2 description.' }

dotnet $preparerDll `
    $v3Official $v3Prepared `
    --strip-path-prefix '/api/v3' `
    --base-url 'https://api.clickup.com/api/v3'
if ($LASTEXITCODE -ne 0) { throw 'Failed to prepare the ClickUp v3 description.' }

New-Item -ItemType Directory -Path $clientRoot -Force | Out-Null

$previousKiotaOffline = $env:KIOTA_OFFLINE_ENABLED
$env:KIOTA_OFFLINE_ENABLED = 'true'
try {
    kiota generate `
        --openapi $v2Prepared `
        --language CSharp `
        --output (Join-Path $clientRoot 'V2') `
        --class-name ClickUpV2Client `
        --namespace-name ClickUpAPI.Client.V2 `
        --additional-data `
        --exclude-backward-compatible `
        --clean-output `
        --log-level Warning
    if ($LASTEXITCODE -ne 0) { throw 'Kiota failed to generate the ClickUp v2 client.' }

    kiota generate `
        --openapi $v3Prepared `
        --language CSharp `
        --output (Join-Path $clientRoot 'V3') `
        --class-name ClickUpV3Client `
        --namespace-name ClickUpAPI.Client.V3 `
        --additional-data `
        --exclude-backward-compatible `
        --clean-output `
        --log-level Warning
    if ($LASTEXITCODE -ne 0) { throw 'Kiota failed to generate the ClickUp v3 client.' }
}
finally {
    if ($null -eq $previousKiotaOffline) {
        Remove-Item Env:KIOTA_OFFLINE_ENABLED -ErrorAction SilentlyContinue
    }
    else {
        $env:KIOTA_OFFLINE_ENABLED = $previousKiotaOffline
    }
}

Write-Host 'ClickUp v2 and v3 clients generated successfully.'
