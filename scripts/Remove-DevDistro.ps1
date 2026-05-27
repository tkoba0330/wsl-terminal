#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $WslRoot = 'C:\wsl',
    [switch] $KeepVhdx
)

$ErrorActionPreference = 'Continue'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

# 1. WSL unregister (vhdx 削除も Wsl が自動で行うが、念のため後で確認)
$registered = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | Where-Object { $_.Trim() -eq $Name }
if ($registered) {
    if ($PSCmdlet.ShouldProcess("WSL distro $Name", 'unregister')) {
        & cmd.exe /c "wsl.exe --terminate $Name 2>NUL" | Out-Null
        & wsl.exe --unregister $Name
    }
} else {
    Write-Host "$Name は WSL に未登録"
}

# 2. vhdx 残骸削除
$dir = Join-Path $WslRoot $Name
if ((Test-Path $dir) -and -not $KeepVhdx) {
    if ($PSCmdlet.ShouldProcess($dir, 'remove directory')) {
        Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 3. hosts ブロックを再同期 (= unregister された distro エントリが落ちる)
$syncScript = Join-Path $ScriptRoot 'Sync-WslHostsEntries.ps1'
if (Test-Path $syncScript) {
    Write-Host ''
    Write-Host "Re-syncing hosts entries..." -ForegroundColor DarkCyan
    & $syncScript
}

# 4. ポート割り当てを解放
$releaseScript = Join-Path $ScriptRoot 'Release-Ports.ps1'
if (Test-Path $releaseScript) {
    Write-Host ''
    Write-Host "Releasing port allocations for $Name..." -ForegroundColor DarkCyan
    & $releaseScript -Distro $Name
}

Write-Host ''
Write-Host "$Name 撤去完了。" -ForegroundColor Green
