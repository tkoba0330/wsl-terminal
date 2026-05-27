<#
.SYNOPSIS
  WSL distro が必要なポートをホスト側に問い合わせ、衝突回避済みの実ポートを払い出す。

.DESCRIPTION
  WSL2 NAT モードでは全 distro が同じ network namespace を共有するため、
  saisan で :5173 を bind すると dev-N-AppStore で同じ :5173 が bind 失敗する。
  そこで「希望ポート Preferred を申告 → 既に使われていれば +1, +2, ... と
  ずらす」というシンプルな衝突回避を、ホスト側 (Windows) の集中管理 JSON
  ファイルで実装する。

  保存先: <ScriptDir>\.port-allocations.json (.gitignore 対象、機密情報なし)

  仕様:
    1. (Distro, Purpose) で idempotent — 再実行は同じ actual を返す
    2. 既存エントリ再要求でも lastAccessedAt は更新する (= heartbeat)
    3. 衝突探索範囲: Preferred から +MaxOffset まで線形、見つからなければ throw
    4. JSON I/O は <path>.lock の FileStream(FileShare::None) で簡易排他

.PARAMETER Distro
  申告者の distro 名。通常 distro 内で `hostname` の値。

.PARAMETER Purpose
  この distro 内でのポートの用途識別子。`vite` / `api` / `db` など短い英数。

.PARAMETER Preferred
  希望ポート。空きならそのまま、衝突したらシフトされる。

.PARAMETER MaxOffset
  Preferred からの探索上限 (0..MaxOffset)。既定 100。

.OUTPUTS
  払い出された実ポートを stdout に 1 行で出力 (改行 LF)。

.EXAMPLE
  PS> .\Allocate-Port.ps1 -Distro saisan -Purpose vite -Preferred 5173
  5173

.EXAMPLE
  # 別 distro が 5173 を取得済の場合
  PS> .\Allocate-Port.ps1 -Distro dev-N-AppStore -Purpose vite -Preferred 5173
  5174
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Distro,
    [Parameter(Mandatory)] [string] $Purpose,
    [Parameter(Mandatory)] [int]    $Preferred,
    [int] $MaxOffset = 100
)

$ErrorActionPreference = 'Stop'

# 入力検証
if ($Distro   -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$') { throw "invalid Distro name: '$Distro'" }
if ($Purpose  -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,30}$') { throw "invalid Purpose: '$Purpose'" }
if ($Preferred -lt 1 -or $Preferred -gt 65535)               { throw "Preferred out of range: $Preferred" }
if ($MaxOffset -lt 0 -or $MaxOffset -gt 10000)               { throw "MaxOffset out of range: $MaxOffset" }

$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$path       = Join-Path $ScriptRoot '.port-allocations.json'
$lockPath   = $path + '.lock'

# PSCustomObject -> Hashtable (PS 5.1 互換: ConvertFrom-Json -AsHashtable は PS 6+)
function ConvertTo-Hashtable {
    param($obj)
    if ($null -eq $obj) { return @{} }
    if ($obj -is [hashtable]) { return $obj }
    if ($obj -is [System.Collections.IDictionary]) {
        $h = @{}
        foreach ($k in $obj.Keys) { $h[$k] = ConvertTo-Hashtable $obj[$k] }
        return $h
    }
    if ($obj -is [System.Management.Automation.PSCustomObject]) {
        $h = @{}
        foreach ($p in $obj.PSObject.Properties) {
            $h[$p.Name] = ConvertTo-Hashtable $p.Value
        }
        return $h
    }
    return $obj
}

function Save-State {
    param([string] $Path, $State)
    $json = $State | ConvertTo-Json -Depth 10
    # tmp -> Move-Item でアトミック置換
    $tmp = $Path + '.tmp'
    [System.IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

# 排他ロック (簡易): 同じパスに対して PS 多重起動が発生しても直列化される
$lock = $null
try {
    # SemaphoreSlim 風: lock ファイルを書込専有で開く (FileShare::None)
    $lock = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)

    # 状態読込
    $state = $null
    if (Test-Path $path) {
        $raw = [System.IO.File]::ReadAllText($path)
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $state = ConvertTo-Hashtable ($raw | ConvertFrom-Json)
        }
    }
    if (-not $state) {
        $state = @{
            version = 1
            comment = 'WSL Dev Tools - port allocations. Auto-managed by Allocate-Port.ps1.'
            allocations = @{}
        }
    }
    if (-not $state.ContainsKey('allocations') -or $null -eq $state.allocations) {
        $state.allocations = @{}
    }

    $now = (Get-Date).ToString('o')

    # 既存 (Distro, Purpose) なら touch して返す
    if ($state.allocations.ContainsKey($Distro) -and
        $state.allocations[$Distro] -is [hashtable] -and
        $state.allocations[$Distro].ContainsKey($Purpose)) {

        $entry = $state.allocations[$Distro][$Purpose]
        if (-not ($entry -is [hashtable])) { $entry = ConvertTo-Hashtable $entry }
        $entry['lastAccessedAt'] = $now
        $entry['preferred']      = $Preferred
        if (-not $entry.ContainsKey('firstAllocatedAt')) { $entry['firstAllocatedAt'] = $now }
        $state.allocations[$Distro][$Purpose] = $entry
        Save-State -Path $path -State $state
        Write-Output ([int]$entry['actual'])
        return
    }

    # 他 distro が使っている actual を集計
    $used = @{}
    foreach ($d in $state.allocations.Keys) {
        $purposes = $state.allocations[$d]
        if (-not ($purposes -is [hashtable])) { continue }
        foreach ($pk in $purposes.Keys) {
            $entry = $purposes[$pk]
            if (-not ($entry -is [hashtable])) { continue }
            if ($entry.ContainsKey('actual')) {
                $used[[int]$entry['actual']] = "${d}:${pk}"
            }
        }
    }

    # 線形探索
    $found = $null
    for ($offset = 0; $offset -le $MaxOffset; $offset++) {
        $candidate = $Preferred + $offset
        if ($candidate -gt 65535) { break }
        if (-not $used.ContainsKey($candidate)) { $found = $candidate; break }
    }
    if ($null -eq $found) {
        throw "No port available within +$MaxOffset of $Preferred (used: $($used.Count) port(s))"
    }

    if (-not $state.allocations.ContainsKey($Distro)) {
        $state.allocations[$Distro] = @{}
    }
    $state.allocations[$Distro][$Purpose] = @{
        preferred        = $Preferred
        actual           = $found
        firstAllocatedAt = $now
        lastAccessedAt   = $now
    }
    Save-State -Path $path -State $state
    Write-Output ([int]$found)
}
finally {
    if ($lock) {
        try { $lock.Close(); $lock.Dispose() } catch {}
    }
    if (Test-Path $lockPath) {
        try { Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue } catch {}
    }
}
