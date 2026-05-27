<#
.SYNOPSIS
  既存 distro に wsldev-port + skill ファイルを後付けでデプロイする。

.DESCRIPTION
  Phase 5 のポート払い出しシステムは init-distro.sh が distro 作成時に行うが、
  すでに作成済の distro には wsldev-port が入っていない。本スクリプトで指定の
  distro に対して以下を行う:

    /usr/local/bin/wsldev-port           : bash wrapper
    ~/.claude/skills/wsl-ports/SKILL.md  : Claude Code skill (dir + 固定ファイル名)

  実行は管理者不要 (sudo は WSL 内で済ませる)。

.PARAMETER Distro
  対象 distro 名 (省略時は config に登録されている全 distro)。

.PARAMETER User
  distro 内のターゲットユーザー (skill ファイルの配置先 ~/.claude/skills は
  このユーザーの HOME 配下)。既定 'dev' (init-distro.sh と揃える)。
#>
[CmdletBinding()]
param(
    [string[]] $Distro,
    [string]   $User = 'dev'
)

$ErrorActionPreference = 'Continue'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

$config = Get-ValidatedDistrosConfig
$names  = if ($Distro) { $Distro } else { $config.Distros | ForEach-Object Name }

# distro 内パス (固定)
$wrapperSrc  = Join-Path $ScriptRoot 'wsldev-port'
$skillSrc    = Join-Path $ScriptRoot 'wsl-ports.skill.md'
$bashrcSrc   = Join-Path $ScriptRoot '_bashrc-source-block.sh'

if (-not (Test-Path $wrapperSrc)) { throw "wsldev-port が見つかりません: $wrapperSrc" }
if (-not (Test-Path $skillSrc))   { throw "wsl-ports.skill.md が見つかりません: $skillSrc" }
if (-not (Test-Path $bashrcSrc))  { throw "_bashrc-source-block.sh が見つかりません: $bashrcSrc" }

# /mnt/c へのパス変換 (Windows 絶対パス -> WSL の /mnt/c/...)
$drive  = $ScriptRoot.Substring(0,1).ToLower()
$rest   = $ScriptRoot.Substring(2) -replace '\\','/'
$wslDir = "/mnt/$drive$rest"

$registered = ((& cmd.exe /c "wsl.exe -l -q 2>NUL") -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }

foreach ($name in $names) {
    if ($registered -notcontains $name) {
        Write-Warning "[$name] WSL に未登録 — skip"
        continue
    }

    Write-Host ''
    Write-Host "=== Repair tooling: $name ===" -ForegroundColor Cyan

    # 1. wsldev-port を /usr/local/bin に配置。
    #    __WSLDEV_HOST_ALLOC_SCRIPT__ プレースホルダを Windows form パスに置換する。
    #    sed の区切りは | を使う (置換先に \ を含むため /)。bash 変数 $hostAllocWin は
    #    PS の here-string でインライン展開される。
    $hostAllocWin = (Join-Path $ScriptRoot 'Allocate-Port.ps1')
    # sed 内で \ をエスケープするため、PS 側で \ -> \\ にしておく。
    $hostAllocWinEsc = $hostAllocWin.Replace('\','\\')
    $cmd1 = @"
set -e
tr -d '\r' < $wslDir/wsldev-port > /tmp/wsldev-port
sed -i 's|__WSLDEV_HOST_ALLOC_SCRIPT__|$hostAllocWinEsc|g' /tmp/wsldev-port
sudo install -m 0755 /tmp/wsldev-port /usr/local/bin/wsldev-port
rm -f /tmp/wsldev-port
echo '  installed: /usr/local/bin/wsldev-port'
"@
    & wsl.exe -d $name -u $User -- bash -c $cmd1
    if ($LASTEXITCODE -ne 0) { Write-Warning "[$name] wsldev-port デプロイ失敗 (exit=$LASTEXITCODE)"; continue }

    # 2. skill を ~/.claude/skills/wsl-ports/SKILL.md に配置。
    #    Claude Code はディレクトリ + 固定ファイル名 (SKILL.md) 形式のみ対応するため、
    #    旧形式の単一 .md ファイル (wsl-ports.md) は撤去する。
    $cmd2 = @"
set -e
mkdir -p ~/.claude/skills/wsl-ports
tr -d '\r' < $wslDir/wsl-ports.skill.md > ~/.claude/skills/wsl-ports/SKILL.md
chmod 0644 ~/.claude/skills/wsl-ports/SKILL.md
rm -f ~/.claude/skills/wsl-ports.md
echo "  installed: ~/.claude/skills/wsl-ports/SKILL.md"
"@
    & wsl.exe -d $name -u $User -- bash -c $cmd2
    if ($LASTEXITCODE -ne 0) { Write-Warning "[$name] skill ファイル配置失敗 (exit=$LASTEXITCODE)"; continue }

    # 3. ~/.bashrc に ports.env auto-source ブロックを idempotent に追記
    #    (echo は single quote のみ。PS 5.1 が " を strip するため、() を含む文字列は
    #     必ず ' で囲む。$wslDir は PS の here-string でインライン展開される)
    $cmd3 = @"
set -e
if [ ! -f ~/.bashrc ]; then
  : > ~/.bashrc
fi
if grep -q '=== BEGIN WslDevTools' ~/.bashrc; then
  echo '  bashrc: already has WslDevTools block - skipped'
else
  {
    printf '\n'
    tr -d '\r' < $wslDir/_bashrc-source-block.sh
  } >> ~/.bashrc
  echo '  bashrc: appended auto-source block'
fi
"@
    & wsl.exe -d $name -u $User -- bash -c $cmd3
    if ($LASTEXITCODE -ne 0) { Write-Warning "[$name] .bashrc 追記失敗 (exit=$LASTEXITCODE)"; continue }

    # 4. 簡易確認: ファイルの存在 + .bashrc にブロックがあることを確認
    # grep パターンに空白を含む文字列を入れると PS 5.1 が " を strip して壊れるので、
    # 単一語 "WslDevTools" でマッチする (.bashrc ブロックのマーカー行に必ず含まれる)
    $verifyCmd = 'test -x /usr/local/bin/wsldev-port && test -f ~/.claude/skills/wsl-ports/SKILL.md && grep -q WslDevTools ~/.bashrc && echo OK'
    $result = (& wsl.exe -d $name -u $User -- bash -c $verifyCmd | Out-String).Trim()
    if ($result -match 'OK') {
        Write-Host "  verify: OK" -ForegroundColor Green
    } else {
        Write-Warning "  verify: NG"
    }
}

Write-Host ''
Write-Host 'Repair 完了。各 distro 内で `wsldev-port vite 5173` などを試して動作確認してください。' -ForegroundColor Green
