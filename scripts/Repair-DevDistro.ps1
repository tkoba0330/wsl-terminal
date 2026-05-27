<#
.SYNOPSIS
  既存 distro に対して init-distro.sh を再適用する (idempotent)。

.DESCRIPTION
  New-DevDistro.ps1 の中で行う init ステップだけを取り出した運用スクリプト。
  以下のような状況で使う:
    - 半端な初期化のまま終わってしまった distro を完全な状態にする
    - init-distro.sh を更新したのを既存 distro に行き渡らせる
      (apt 再インストール / wsldev-port 配置 / .bashrc ブロック追記 など)

  init-distro.sh は全ステップが idempotent なので何度流しても安全。
  ユーザー作成は `if ! id -u`、hosts 追記や bashrc 追記もマーカー guard あり。

.PARAMETER Name
  対象 distro 名 (必須)。distros.config.psd1 に登録されていることが前提。

.PARAMETER DevUser
  distro 内の dev ユーザ名。既定 'dev' (init-distro.sh と揃える)。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $DevUser = 'dev'
)

$ErrorActionPreference = 'Stop'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

# 1. config 検証 (entry 必須)
$config = Get-ValidatedDistrosConfig
$entry  = $config.Distros | Where-Object Name -eq $Name
if (-not $entry) {
    throw "$Name は distros.config.psd1 に未定義です。Repair は config に登録済の distro のみ対象。"
}

# 2. WSL に登録されているか
$registered = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
if ($registered -notcontains $Name) {
    throw "WSL に '$Name' が登録されていません。New-DevDistro.ps1 -Name $Name でクリーン作成してください。"
}

# 3. /mnt/c 経由のパスに変換
$drive          = $ScriptRoot.Substring(0,1).ToLower()
$rest           = $ScriptRoot.Substring(2) -replace '\\','/'
$wslScriptRoot  = "/mnt/$drive$rest"

# 4. init-distro.sh を /tmp にコピー (CR 除去) して root で実行
Write-Host "[1/2] init-distro.sh を /tmp に転送"
$copyCmd = "tr -d '\r' < $wslScriptRoot/init-distro.sh > /tmp/init-distro.sh && chmod +x /tmp/init-distro.sh"
& wsl.exe -d $Name -u root -- bash -c $copyCmd
if ($LASTEXITCODE -ne 0) { throw "init-distro.sh の転送に失敗しました (exit=$LASTEXITCODE)" }

Write-Host "[2/2] init-distro.sh を再実行 (dev user=$DevUser, idempotent)"
# host scripts dir を WSL form + Windows form の 2 つ渡す (任意パス対応)
& wsl.exe -d $Name -u root -- bash /tmp/init-distro.sh $Name $DevUser $wslScriptRoot $ScriptRoot
if ($LASTEXITCODE -ne 0) { throw "init-distro.sh が失敗しました (exit=$LASTEXITCODE)" }

# /etc/wsl.conf 反映のため terminate
& wsl.exe --terminate $Name | Out-Null

Write-Host ''
Write-Host "完了: '$Name' を再初期化しました (init-distro.sh idempotent re-run)。" -ForegroundColor Green
$global:LASTEXITCODE = 0
