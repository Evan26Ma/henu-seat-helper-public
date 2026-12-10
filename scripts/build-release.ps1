#requires -Version 5.1
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\HenuSeatTurbo\HenuSeatTurbo.csproj'
$buildTmp = if ($env:HENU_BUILD_TMP) { $env:HENU_BUILD_TMP } else { Join-Path $repo '.build-tmp' }
$buildTmp = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($buildTmp)
$publishDirectory = Join-Path $buildTmp 'henu-publish-out'
$artifactsDirectory = Join-Path $buildTmp 'henu-publish-artifacts'
$tempDirectory = Join-Path $buildTmp 'temp'
$distDirectory = Join-Path $repo 'dist'
$exeName = '河大座位助手.exe'

$directoryVariables = [ordered]@{
    DOTNET_CLI_HOME = Join-Path $buildTmp 'dotnet-home'
    NUGET_PACKAGES = Join-Path $buildTmp 'nuget-packages'
    NUGET_HTTP_CACHE_PATH = Join-Path $buildTmp 'nuget-http-cache'
    NUGET_PLUGINS_CACHE_PATH = Join-Path $buildTmp 'nuget-plugins-cache'
    TEMP = $tempDirectory
    TMP = $tempDirectory
    DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $buildTmp 'bundle-extract'
}
$variables = [ordered]@{}
foreach ($entry in $directoryVariables.GetEnumerator()) {
    $variables[$entry.Key] = $entry.Value
}
$variables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
$variables['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = '1'
$variables['MSBUILDDISABLENODEREUSE'] = '1'
$previous = @{}

try {
    foreach ($entry in $variables.GetEnumerator()) {
        $previous[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key, 'Process')
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    }
    foreach ($directory in $directoryVariables.Values | Select-Object -Unique) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
    New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
    $publishArgs = @(
        'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true'
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true'
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-p:DebugSymbols=false'
        '-p:UseSharedCompilation=false'
        '--artifacts-path', $artifactsDirectory, '-o', $publishDirectory
    )
    & $dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "发布失败，dotnet 退出码 $LASTEXITCODE。" }

    $sourceExe = Get-Item -LiteralPath (Join-Path $publishDirectory 'HenuSeatTurbo.exe')
    if ($sourceExe.PSIsContainer -or $sourceExe.Length -le 0) { throw '发布目录中没有有效的 HenuSeatTurbo.exe。' }

    New-Item -ItemType Directory -Path $distDirectory -Force | Out-Null
    $output = Join-Path $distDirectory $exeName
    $acceptance = Join-Path $publishDirectory $exeName
    Copy-Item -LiteralPath $sourceExe.FullName -Destination $acceptance -Force

    # Stage beside the destination so replacement works with a build directory on another drive.
    $staging = Join-Path $distDirectory ('.' + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        Copy-Item -LiteralPath $acceptance -Destination $staging
        $sha256 = (Get-FileHash -LiteralPath $staging -Algorithm SHA256).Hash
        if ($sha256 -ne (Get-FileHash -LiteralPath $sourceExe.FullName -Algorithm SHA256).Hash) {
            throw '发布副本的 SHA256 校验失败。'
        }
        if ([IO.File]::Exists($output)) {
            [IO.File]::Replace($staging, $output, [NullString]::Value)
        } else {
            [IO.File]::Move($staging, $output)
        }
    } finally {
        if (Test-Path -LiteralPath $staging -PathType Leaf) { Remove-Item -LiteralPath $staging -Force }
    }

    $sizeMb = (Get-Item -LiteralPath $output).Length / 1MB
    Write-Host ('成品 {0} （{1:F2} MB）' -f $output, $sizeMb)
    Write-Host "验收副本 $acceptance"
    Write-Host "SHA256 $sha256"
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
}
