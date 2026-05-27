[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Distro,
    [string] $User = 'dev'
)

# wsl.exe の stderr 警告を error 化させない
$ErrorActionPreference = 'Continue'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-GitHubConfig.ps1')

$config = Get-ValidatedGitHubConfig
$entry  = $config.Tokens | Where-Object Distro -eq $Distro
if (-not $entry) {
    throw "$Distro は github.config.psd1 に未定義です。先にエントリを追記してください。"
}

# distro 登録確認
$registered = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
if ($registered -notcontains $Distro) {
    throw "$Distro が WSL に登録されていません"
}

Write-Host ""
Write-Host "=== distro: $Distro ===" -ForegroundColor Cyan
Write-Host "Description : $($entry.Description)"
Write-Host "Repos       :"
foreach ($r in $entry.Repos) { Write-Host "  - $r" }
Write-Host "Permissions :"
foreach ($k in ($entry.Permissions.Keys | Sort-Object)) {
    $disp = Get-PermDisplayName $entry.Permissions[$k]
    Write-Host ("  {0,-14} : {1}" -f $k, $disp)
}
Write-Host "Expiration  : $($entry.ExpirationDays) days"
Write-Host ""
Write-Host "上記契約に従って GitHub GUI で fine-grained PAT を発行済みであることを確認してください。" -ForegroundColor Yellow
Write-Host "未発行なら GITHUB-PAT-SETUP.md の手順を参照。"
Write-Host ""

# PAT 入力 (画面非表示)
$secureToken = Read-Host -AsSecureString -Prompt 'Fine-grained PAT を貼り付けて Enter (画面には表示されません)'
$bstr  = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureToken)
$plain = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr)
[System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)

if ([string]::IsNullOrWhiteSpace($plain)) {
    throw '空の入力です'
}
if (-not $plain.StartsWith('github_pat_')) {
    Write-Warning "fine-grained PAT は 'github_pat_' で始まります。Classic PAT (ghp_...) を貼った可能性があります。"
    $ans = Read-Host '続行しますか? [y/N]'
    if ($ans -notin 'y','Y') { throw 'aborted by user' }
}

# distro 内 gh auth login (--with-token は stdin から読む)
Write-Host ""
Write-Host "[1/3] gh auth login (distro 内)" -ForegroundColor Cyan
$plain | & wsl.exe -d $Distro -u $User -- bash -c 'gh auth login --with-token --hostname github.com 2>&1'
$loginExit = $LASTEXITCODE
# 入力済みの $plain を即破棄
$plain = $null
[System.GC]::Collect()
if ($loginExit -ne 0) {
    throw "gh auth login 失敗 (exit=$loginExit)"
}

# 認証状態
Write-Host ""
Write-Host "[2/3] gh auth status" -ForegroundColor Cyan
& wsl.exe -d $Distro -u $User -- gh auth status 2>&1

# リポジトリアクセス検証
Write-Host ""
Write-Host "[3/3] リポジトリアクセス検証" -ForegroundColor Cyan
$failed = @()
foreach ($r in $entry.Repos) {
    $name = & wsl.exe -d $Distro -u $User -- gh repo view $r --json nameWithOwner -q .nameWithOwner 2>&1
    if ($LASTEXITCODE -eq 0 -and $name) {
        Write-Host "  OK : $name" -ForegroundColor Green
    } else {
        Write-Warning "  NG : $r (出力: $name)"
        $failed += $r
    }
}
if ($failed.Count -gt 0) {
    Write-Warning "リポジトリアクセスに失敗: $($failed -join ', ')。GUI で repository access / permissions を再確認してください。"
}

# state 更新
$today   = Get-Date -Format 'yyyy-MM-dd'
$expires = (Get-Date).AddDays($entry.ExpirationDays).ToString('yyyy-MM-dd')
$state = Read-GhTokenState
if (-not $state.tokens) { $state.tokens = @{} }
$state.tokens[$Distro] = @{
    issuedOn   = $today
    expiresOn  = $expires
    verifiedOn = $today
}
Write-GhTokenState -State $state

Write-Host ""
Write-Host "完了: $Distro の PAT を登録しました。期限: $expires" -ForegroundColor Green
Write-Host "状態確認: .\Show-DistroGitHub.ps1"
$global:LASTEXITCODE = 0
