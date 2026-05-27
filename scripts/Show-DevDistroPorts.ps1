[CmdletBinding()]
param()

# distro 一覧 + 動的払い出し中ポートをまとめて表示する。
# Phase 6+ で静的 Ports 定義を廃止 (.port-allocations.json に動的払い出し集約)
# したため、本スクリプトは config (Name/Target/Purpose/Repo) と
# .port-allocations.json の (purpose:actual) を組み合わせて表示する。
# wsl.exe stderr で fail しないように Continue
$ErrorActionPreference = 'Continue'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

$config = Get-ValidatedDistrosConfig

# 動的払い出し JSON を読込 (無ければ空)
$allocPath = Join-Path $ScriptRoot '.port-allocations.json'
$allocByDistro = @{}
if (Test-Path $allocPath) {
    try {
        $raw = [System.IO.File]::ReadAllText($allocPath)
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $obj = $raw | ConvertFrom-Json
            if ($obj.allocations) {
                foreach ($prop in $obj.allocations.PSObject.Properties) {
                    $allocByDistro[$prop.Name] = $prop.Value
                }
            }
        }
    } catch {
        Write-Warning ".port-allocations.json の読み込みに失敗: $($_.Exception.Message)"
    }
}

$registeredAll = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
$runningAll    = ((& cmd.exe /c "wsl.exe -l --running -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }

foreach ($d in $config.Distros) {
    $registered = $registeredAll -contains $d.Name
    $running    = $runningAll    -contains $d.Name
    $ip = ''
    if ($running) {
        $raw = & cmd.exe /c "wsl.exe -d $($d.Name) -- hostname -I 2>NUL"
        if ($LASTEXITCODE -eq 0 -and $raw) {
            $ip = ($raw -split '\s+' | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' } | Select-Object -First 1)
        }
    }
    $ipDisp = if ($ip) { $ip } elseif ($running) { '(no-ip)' } elseif ($registered) { '(stopped)' } else { '(not-registered)' }

    Write-Host ''
    Write-Host "[$($d.Name)] $($d.TargetSystem) - $($d.Purpose)" -ForegroundColor Cyan
    Write-Host ("  wsl-ip={0}" -f $ipDisp)
    if ($d.Repository) { Write-Host "  repo=$($d.Repository)" -ForegroundColor DarkGray }

    if ($allocByDistro.ContainsKey($d.Name)) {
        $purposes = $allocByDistro[$d.Name].PSObject.Properties | Sort-Object Name
        foreach ($p in $purposes) {
            $entry = $p.Value
            $marker = if ($entry.preferred -ne $entry.actual) { ' *shifted' } else { '' }
            Write-Host ("  http://{0,-24} ({1}){2}" -f "$($d.Name):$($entry.actual)", $p.Name, $marker)
        }
    } else {
        Write-Host '  (no port allocations yet — call wsldev-port inside the distro to allocate)' -ForegroundColor DarkGray
    }
}
Write-Host ''
Write-Host 'hosts ファイルへの反映状態を確認するには Sync-WslHostsEntries.ps1 を管理者で実行してください。' -ForegroundColor DarkGray
Write-Host '払い出し全体の一覧は Show-PortAllocations.ps1 を参照してください。' -ForegroundColor DarkGray
