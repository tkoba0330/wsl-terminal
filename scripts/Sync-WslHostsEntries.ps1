#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Windows hosts ファイルの WslDevTools 管理ブロックを idempotent に書き換える。

.DESCRIPTION
  distros.config.psd1 に登録されている各 distro のうち、現在 WSL に登録 + running の
  ものについて eth0 IPv4 を取得し、

      <ip>\t<distro 名>

  という行を「# === BEGIN WslDevTools ===」～「# === END WslDevTools ===」のブロック内に
  書き出す。既存ブロックは置換、未存在ならファイル末尾に追記する。

  WPF アプリの "Sync hosts" ボタン (Broker 経由) と同等の機能を CLI でも提供する。
  C# 側の HostsFileManager と書式を揃えていることに注意 (タブ区切り、上記マーカー、
  改行コードはファイルに合わせる)。

.PARAMETER Only
  指定した distro 名だけを対象にする。省略時は config 内全 distro。
  ただしどちらの場合も「running でない distro はブロックから外す」のでドリフトしない。

.EXAMPLE
  PS> .\Sync-WslHostsEntries.ps1
  PS> .\Sync-WslHostsEntries.ps1 -WhatIf
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string[]] $Only
)

# wsl.exe の stderr 警告 (.wslconfig 等) を terminating error 化させない
$ErrorActionPreference = 'Continue'

$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

$BeginMarker = '# === BEGIN WslDevTools ==='
$EndMarker   = '# === END WslDevTools ==='
$HostsPath   = Join-Path $env:WINDIR 'System32\drivers\etc\hosts'

function Get-WslIp {
    param([string] $Name)
    $raw = & cmd.exe /c "wsl.exe -d $Name -- hostname -I 2>NUL"
    if ($LASTEXITCODE -ne 0 -or -not $raw) { return $null }
    $ip = (($raw -split '\s+') | Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' } | Select-Object -First 1)
    return $ip
}

# 1. 設定 + WSL state
$config  = Get-ValidatedDistrosConfig
$targets = if ($Only) { $config.Distros | Where-Object { $Only -contains $_.Name } } else { $config.Distros }

$registered = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
$running    = @{}
((& cmd.exe /c "wsl.exe -l --running -q 2>NUL") -replace "`0",'') |
    ForEach-Object { $_.Trim() } |
    Where-Object { $_ } |
    ForEach-Object { $running[$_] = $true }

# 2. 望ましい entry を計算
$desired = @{}
foreach ($d in $targets) {
    if ($registered -notcontains $d.Name) {
        Write-Verbose "[$($d.Name)] WSL 未登録 — skipping"
        continue
    }
    if (-not $running.ContainsKey($d.Name)) {
        Write-Verbose "[$($d.Name)] not running — skipping"
        continue
    }
    $ip = Get-WslIp -Name $d.Name
    if (-not $ip) {
        Write-Warning "[$($d.Name)] IP 取得失敗 — skipping"
        continue
    }
    $desired[$d.Name] = $ip
}

# 3. 既存ブロックを読み取り
if (-not (Test-Path $HostsPath)) {
    throw "hosts ファイルが見つかりません: $HostsPath"
}

$originalBytes = [System.IO.File]::ReadAllBytes($HostsPath)
$hadBom        = ($originalBytes.Length -ge 3 -and $originalBytes[0] -eq 0xEF -and $originalBytes[1] -eq 0xBB -and $originalBytes[2] -eq 0xBF)
$enc           = if ($hadBom) { [System.Text.UTF8Encoding]::new($true) } else { [System.Text.UTF8Encoding]::new($false) }
$originalText  = if ($hadBom) {
    [System.Text.Encoding]::UTF8.GetString($originalBytes, 3, $originalBytes.Length - 3)
} else {
    [System.Text.Encoding]::UTF8.GetString($originalBytes)
}
$newline = if ($originalText -match "\r\n") { "`r`n" } else { "`n" }
$lines   = $originalText -split [regex]::Escape($newline), 0

# 既存ブロックの範囲
$beginIdx = -1
$endIdx   = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    $t = $lines[$i].Trim()
    if ($beginIdx -lt 0 -and $t -eq $BeginMarker) { $beginIdx = $i; continue }
    if ($beginIdx -ge 0 -and $t -eq $EndMarker)   { $endIdx   = $i; break }
}

# 既存 entry をパース
$existing = @{}
if ($beginIdx -ge 0 -and $endIdx -gt $beginIdx) {
    for ($i = $beginIdx + 1; $i -lt $endIdx; $i++) {
        $line = $lines[$i].Trim()
        if (-not $line -or $line.StartsWith('#')) { continue }
        $tokens = $line -split '\s+', 2
        if ($tokens.Count -lt 2) { continue }
        $existing[$tokens[1]] = $tokens[0]
    }
}

# 4. diff 計算
$added = 0; $updated = 0; $removed = 0
$logLines = New-Object System.Collections.Generic.List[string]
foreach ($name in ($desired.Keys | Sort-Object)) {
    $ip = $desired[$name]
    if (-not $existing.ContainsKey($name)) {
        $added++
        $logLines.Add("+ $name -> $ip")
    } elseif ($existing[$name] -ne $ip) {
        $updated++
        $logLines.Add("~ $name : $($existing[$name]) -> $ip")
    }
}
foreach ($name in ($existing.Keys | Sort-Object)) {
    if (-not $desired.ContainsKey($name)) {
        $removed++
        $logLines.Add("- $name (was $($existing[$name]))")
    }
}
if ($logLines.Count -eq 0) { $logLines.Add('(no change)') }

# 5. 新ブロックを構築
$blockLines = New-Object System.Collections.Generic.List[string]
$blockLines.Add($BeginMarker) | Out-Null
foreach ($name in ($desired.Keys | Sort-Object)) {
    $blockLines.Add(("{0}`t{1}" -f $desired[$name], $name)) | Out-Null
}
$blockLines.Add($EndMarker) | Out-Null

# 6. 新しいテキストを構築
if ($beginIdx -ge 0 -and $endIdx -gt $beginIdx) {
    $head = if ($beginIdx -gt 0) { ($lines[0..($beginIdx - 1)] -join $newline) } else { '' }
    $tail = if ($endIdx + 1 -lt $lines.Count) { ($lines[($endIdx + 1)..($lines.Count - 1)] -join $newline) } else { '' }
    $middle = $blockLines -join $newline
    $sb = New-Object System.Text.StringBuilder
    if ($head) { [void]$sb.Append($head); [void]$sb.Append($newline) }
    [void]$sb.Append($middle)
    if ($tail) { [void]$sb.Append($newline); [void]$sb.Append($tail) }
    $newText = $sb.ToString()
} else {
    $sb = New-Object System.Text.StringBuilder $originalText
    if ($originalText.Length -gt 0 -and -not $originalText.EndsWith($newline)) { [void]$sb.Append($newline) }
    if ($originalText.Length -gt 0 -and -not $originalText.EndsWith($newline + $newline)) { [void]$sb.Append($newline) }
    [void]$sb.Append(($blockLines -join $newline))
    [void]$sb.Append($newline)
    $newText = $sb.ToString()
}

# 7. 表示 + 書き出し (or WhatIf)
Write-Host ''
Write-Host "=== Sync-WslHostsEntries ($HostsPath) ===" -ForegroundColor Cyan
Write-Host ("  +{0}  ~{1}  -{2}" -f $added, $updated, $removed)
foreach ($l in $logLines) { Write-Host "  $l" }
Write-Host ''

if ($PSCmdlet.ShouldProcess($HostsPath, 'Update WslDevTools block')) {
    $tmp = $HostsPath + '.tmp'
    try {
        [System.IO.File]::WriteAllText($tmp, $newText, $enc)
        Move-Item -LiteralPath $tmp -Destination $HostsPath -Force
        Write-Host "Updated: $HostsPath" -ForegroundColor Green
    }
    catch {
        # 失敗時は元バイト列に戻す
        [System.IO.File]::WriteAllBytes($HostsPath, $originalBytes)
        if (Test-Path $tmp) { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
        throw
    }
}
