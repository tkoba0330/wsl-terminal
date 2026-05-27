<#
.SYNOPSIS
  WSL Dev Tools を self-contained でビルドし、release repo に配置する。

.DESCRIPTION
  メンバー配布用の release repo を更新するスクリプト。
  - dotnet publish -c Release -r win-x64 --self-contained true で App をビルド
  - 出力を <ReleaseRepoRoot>\App\ にコピー (既存内容は上書き)
  - scripts/ も <ReleaseRepoRoot>\scripts\ にコピー (run-time に必要)
  - 既存 .git ディレクトリは温存
  - git add / commit / push は呼び出し側 (運用者) に任せる

  使い方:
    .\Publish-AppRelease.ps1 -ReleaseRepoRoot C:\wsl-release
    .\Publish-AppRelease.ps1 -ReleaseRepoRoot C:\wsl-release -SkipBuild

.PARAMETER ReleaseRepoRoot
  release repo のチェックアウト先 (必須)。例: C:\path\to\wsl-dev-tools-release\

.PARAMETER Configuration
  dotnet publish の Configuration。既定 Release。

.PARAMETER Runtime
  dotnet publish の Runtime ID。既定 win-x64。

.PARAMETER SkipBuild
  指定すると dotnet publish を skip し、既存の bin/Release/.../publish/ をそのまま使う。
  scripts/ コピーだけ更新したい時など用。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ReleaseRepoRoot,
    [string] $Configuration = 'Release',
    [string] $Runtime       = 'win-x64',
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$ScriptRoot   = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot     = Split-Path -Parent $ScriptRoot   # C:\wsl\
$AppCsproj    = Join-Path $RepoRoot 'app\src\WslDevTools.App\WslDevTools.App.csproj'
$BrokerCsproj = Join-Path $RepoRoot 'app\src\WslDevTools.Broker\WslDevTools.Broker.csproj'

if (-not (Test-Path $AppCsproj))    { throw "App.csproj が見つかりません: $AppCsproj" }
if (-not (Test-Path $BrokerCsproj)) { throw "Broker.csproj が見つかりません: $BrokerCsproj" }

if (-not (Test-Path $ReleaseRepoRoot)) {
    throw "ReleaseRepoRoot が存在しません: $ReleaseRepoRoot (先に git clone <release-repo> $ReleaseRepoRoot してください)"
}

$ReleaseAppDir     = Join-Path $ReleaseRepoRoot 'App'
$ReleaseScriptsDir = Join-Path $ReleaseRepoRoot 'scripts'
$AppPublishDir     = Join-Path $RepoRoot "app\src\WslDevTools.App\bin\$Configuration\net10.0-windows\$Runtime\publish"
$BrokerPublishDir  = Join-Path $RepoRoot "app\src\WslDevTools.Broker\bin\$Configuration\net10.0-windows\$Runtime\publish"

# --- 1. App + Broker をビルド ------------------------------------------------
if (-not $SkipBuild) {
    Write-Host ''
    Write-Host "[1/3] dotnet publish App + Broker ($Configuration, $Runtime, self-contained)" -ForegroundColor Cyan

    & dotnet publish $AppCsproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:DebugType=none `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "App の publish に失敗しました (exit=$LASTEXITCODE)" }

    & dotnet publish $BrokerCsproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:DebugType=none `
        -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "Broker の publish に失敗しました (exit=$LASTEXITCODE)" }
} else {
    Write-Host '[1/3] -SkipBuild 指定によりビルドを skip' -ForegroundColor DarkGray
}

if (-not (Test-Path $AppPublishDir))    { throw "App publish 出力が見つかりません: $AppPublishDir" }
if (-not (Test-Path $BrokerPublishDir)) { throw "Broker publish 出力が見つかりません: $BrokerPublishDir" }

# --- 2. App\ + App\broker\ にコピー -----------------------------------------
Write-Host ''
Write-Host "[2/3] App + Broker を $ReleaseAppDir にコピー" -ForegroundColor Cyan
# 既存 App\ を一旦削除して clean copy する (古い dll が残らないように)
if (Test-Path $ReleaseAppDir) {
    Remove-Item -LiteralPath $ReleaseAppDir -Recurse -Force
}
New-Item -ItemType Directory -Path $ReleaseAppDir -Force | Out-Null
Copy-Item -Path (Join-Path $AppPublishDir '*') -Destination $ReleaseAppDir -Recurse -Force

# Broker は App\broker\ サブフォルダに格納。BrokerClient.ResolveBrokerExePath が
# (1) App\WslDevTools.Broker.exe → (2) App\broker\WslDevTools.Broker.exe の順で探すので
# サブフォルダ配置の方が App\ がフラットでクリーンになる。
$ReleaseBrokerDir = Join-Path $ReleaseAppDir 'broker'
New-Item -ItemType Directory -Path $ReleaseBrokerDir -Force | Out-Null
Copy-Item -Path (Join-Path $BrokerPublishDir '*') -Destination $ReleaseBrokerDir -Recurse -Force

$appFiles = (Get-ChildItem $ReleaseAppDir -File -Recurse).Count
$appSizeMB = [math]::Round(((Get-ChildItem $ReleaseAppDir -File -Recurse | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host "  -> $appFiles files (App + broker subfolder), $appSizeMB MB" -ForegroundColor DarkGray

# --- 3. scripts\ にコピー ----------------------------------------------------
Write-Host ''
Write-Host "[3/3] scripts\ をコピー" -ForegroundColor Cyan
if (Test-Path $ReleaseScriptsDir) {
    Remove-Item -LiteralPath $ReleaseScriptsDir -Recurse -Force
}
New-Item -ItemType Directory -Path $ReleaseScriptsDir -Force | Out-Null
# .cache や .port-allocations.json など機械ローカルなものは除外する
$exclude = @('.cache', '.port-allocations.json', '.port-allocations.json.lock', '.port-allocations.json.tmp', '.gh-tokens.state.json', '.tmp-*')
Get-ChildItem -LiteralPath $ScriptRoot -Force | Where-Object {
    $name = $_.Name
    foreach ($pat in $exclude) {
        if ($name -like $pat) { return $false }
    }
    return $true
} | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $ReleaseScriptsDir -Recurse -Force
}
$scriptCount = (Get-ChildItem $ReleaseScriptsDir -File -Recurse).Count
Write-Host "  -> $scriptCount files" -ForegroundColor DarkGray

# --- まとめ ------------------------------------------------------------------
Write-Host ''
Write-Host "完了: $ReleaseRepoRoot に App\ + scripts\ を配置しました。" -ForegroundColor Green
Write-Host '次の手順 (運用者):' -ForegroundColor Yellow
Write-Host "  cd $ReleaseRepoRoot"
Write-Host "  git status"
Write-Host "  git add -A"
Write-Host "  git commit -m `"Release: $(Get-Date -Format yyyy-MM-dd-HHmm)`""
Write-Host "  git push"
