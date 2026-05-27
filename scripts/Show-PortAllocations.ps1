<#
.SYNOPSIS
  .port-allocations.json の現状を表形式で表示する。

.DESCRIPTION
  デバッグ / 運用確認用の閲覧スクリプト。書き換えはしない。
  -Distro 指定で対象 distro のみに絞り込める。

.PARAMETER Distro
  表示対象の distro 名 (任意)。未指定なら全 distro。
#>
[CmdletBinding()]
param(
    [string] $Distro
)

$ErrorActionPreference = 'Stop'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$path       = Join-Path $ScriptRoot '.port-allocations.json'

if (-not (Test-Path $path)) {
    Write-Host "$path はまだありません (払い出し履歴なし)" -ForegroundColor DarkGray
    return
}

$raw = [System.IO.File]::ReadAllText($path)
if ([string]::IsNullOrWhiteSpace($raw)) {
    Write-Host "$path は空です" -ForegroundColor DarkGray
    return
}

$state = $raw | ConvertFrom-Json
if (-not $state.allocations) {
    Write-Host "allocations は空です" -ForegroundColor DarkGray
    return
}

$distroProps = $state.allocations.PSObject.Properties
if ($PSBoundParameters.ContainsKey('Distro') -and -not [string]::IsNullOrWhiteSpace($Distro)) {
    $distroProps = $distroProps | Where-Object { $_.Name -eq $Distro }
    if (-not $distroProps) {
        Write-Host "${Distro}: 払い出し履歴なし" -ForegroundColor DarkGray
        return
    }
}

$rows = @()
foreach ($d in $distroProps) {
    $distroName = $d.Name
    foreach ($p in $d.Value.PSObject.Properties) {
        $entry = $p.Value
        $rows += [pscustomobject]@{
            Distro         = $distroName
            Purpose        = $p.Name
            Preferred      = [int]$entry.preferred
            Actual         = [int]$entry.actual
            Shifted        = if ($entry.preferred -ne $entry.actual) { '*' } else { '' }
            FirstAllocated = if ($entry.firstAllocatedAt) { ([datetime]$entry.firstAllocatedAt).ToString('yyyy-MM-dd HH:mm') } else { '' }
            LastAccessed   = if ($entry.lastAccessedAt)   { ([datetime]$entry.lastAccessedAt).ToString('yyyy-MM-dd HH:mm:ss') } else { '' }
        }
    }
}

if ($rows.Count -eq 0) {
    Write-Host "(no allocations)" -ForegroundColor DarkGray
    return
}

$rows | Sort-Object Distro, Purpose | Format-Table -AutoSize Distro, Purpose, Preferred, Actual, Shifted, FirstAllocated, LastAccessed
