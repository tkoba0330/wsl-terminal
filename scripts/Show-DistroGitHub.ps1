[CmdletBinding()]
param()

$ErrorActionPreference = 'Continue'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-GitHubConfig.ps1')

$config = Get-ValidatedGitHubConfig
$state  = Read-GhTokenState
$now    = Get-Date

$registeredAll = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }

foreach ($t in $config.Tokens) {
    $isReg = $registeredAll -contains $t.Distro
    Write-Host ""
    Write-Host "[$($t.Distro)] $($t.Description)" -ForegroundColor Cyan

    # 契約 (期待権限)
    Write-Host "  契約:"
    foreach ($r in $t.Repos)            { Write-Host "    repo  : $r" }
    foreach ($k in ($t.Permissions.Keys | Sort-Object)) {
        $disp = Get-PermDisplayName $t.Permissions[$k]
        Write-Host ("    perm  : {0,-14} = {1}" -f $k, $disp)
    }
    Write-Host "    days  : $($t.ExpirationDays)"

    # 実績
    $tokState = $null
    if ($state.tokens -and $state.tokens.ContainsKey($t.Distro)) {
        $tokState = $state.tokens[$t.Distro]
    }

    if (-not $tokState) {
        Write-Host "  実績: (未登録) Setup-DistroGitHub.ps1 -Distro $($t.Distro) を実行" -ForegroundColor Yellow
        continue
    }

    $expiresOn = [datetime]::ParseExact($tokState.expiresOn, 'yyyy-MM-dd', $null)
    $daysLeft  = [int]([math]::Floor(($expiresOn - $now).TotalDays))
    $color     = if ($daysLeft -lt 0) { 'Red' } elseif ($daysLeft -lt 14) { 'Yellow' } else { 'Green' }
    $status    = if ($daysLeft -lt 0) { '期限切れ' } elseif ($daysLeft -lt 14) { '期限間近' } else { '有効' }

    Write-Host "  実績:"
    Write-Host "    issued     : $($tokState.issuedOn)"
    Write-Host ("    expires    : {0}  ({1}, 残 {2} 日)" -f $tokState.expiresOn, $status, $daysLeft) -ForegroundColor $color
    Write-Host "    verifiedOn : $($tokState.verifiedOn)"

    # gh auth status (distro 起動中かつ登録済みのみ)
    if ($isReg) {
        $running = ((& cmd.exe /c "wsl.exe -l -q --running 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        if ($running -contains $t.Distro) {
            $authOut = & wsl.exe -d $t.Distro -- gh auth status 2>&1 | Out-String
            $loggedIn = $authOut -match 'Logged in to github.com'
            $mark = if ($loggedIn) { 'OK' } else { 'NG' }
            Write-Host "    gh auth    : $mark"
        }
    } else {
        Write-Host "    distro     : (WSL 未登録)" -ForegroundColor DarkGray
    }
}
Write-Host ""
$global:LASTEXITCODE = 0
