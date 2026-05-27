[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $WslRoot     = 'C:\wsl',
    [string] $DevUser     = 'dev',
    # Ubuntu 24.04 (noble) 公式 minimal rootfs (~29MB)。新リリース版が出たら更新。
    [string] $RootfsUrl   = 'https://cdimage.ubuntu.com/ubuntu-base/releases/noble/release/ubuntu-base-24.04.4-base-amd64.tar.gz',
    [string] $RootfsCache = 'C:\wsl\scripts\.cache'
)

$ErrorActionPreference = 'Stop'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $ScriptRoot '_Validate-DistrosConfig.ps1')

# 1. 設定検証 + 対象 entry 取得
$config = Get-ValidatedDistrosConfig
$entry  = $config.Distros | Where-Object Name -eq $Name
if (-not $entry) {
    throw "$Name は distros.config.psd1 に未定義です。先にエントリを追記してください (TargetSystem / Purpose 必須)。"
}

# 2. 既存チェック
$DistroDir = Join-Path $WslRoot $Name
if (Test-Path $DistroDir) {
    throw "$DistroDir が既に存在します。Remove-DevDistro.ps1 -Name $Name で撤去してから実行してください。"
}
$existingDistros = ((& wsl.exe -l -q) -replace "`0",'') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
if ($existingDistros -contains $Name) {
    throw "WSL ディストロ '$Name' は既に登録されています。"
}

# 3. rootfs 取得 (キャッシュ利用)
if (-not (Test-Path $RootfsCache)) {
    New-Item -ItemType Directory -Path $RootfsCache | Out-Null
}
$rootfsName = Split-Path $RootfsUrl -Leaf
$rootfsPath = Join-Path $RootfsCache $rootfsName

if (Test-Path $rootfsPath) {
    Write-Host "[1/4] rootfs キャッシュ使用: $rootfsPath"
} else {
    Write-Host "[1/4] rootfs ダウンロード: $RootfsUrl"
    $oldPp = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    try {
        Invoke-WebRequest -Uri $RootfsUrl -OutFile $rootfsPath -UseBasicParsing
    } finally {
        $ProgressPreference = $oldPp
    }
    $size = [math]::Round((Get-Item $rootfsPath).Length / 1MB, 1)
    Write-Host "  -> $rootfsPath ($size MB)"
}

# 4. wsl --import
Write-Host "[2/4] wsl --import $Name -> $DistroDir"
New-Item -ItemType Directory -Path $DistroDir -Force | Out-Null
& wsl.exe --import $Name $DistroDir $rootfsPath --version 2
if ($LASTEXITCODE -ne 0) { throw "wsl --import に失敗しました (exit=$LASTEXITCODE)" }

# 5. init-distro.sh をディストロ内で実行 (/mnt/c 経由で参照、tr で CR 除去)
Write-Host "[3/4] init-distro.sh を実行 (dev user=$DevUser)"
$drive          = $ScriptRoot.Substring(0,1).ToLower()
$rest           = $ScriptRoot.Substring(2) -replace '\\','/'
$wslScriptRoot  = "/mnt/$drive$rest"
$copyCmd        = "tr -d '\r' < $wslScriptRoot/init-distro.sh > /tmp/init-distro.sh && chmod +x /tmp/init-distro.sh"
& wsl.exe -d $Name -u root -- bash -c $copyCmd
if ($LASTEXITCODE -ne 0) { throw "init-distro.sh の転送に失敗しました (exit=$LASTEXITCODE)" }
# init-distro.sh に host scripts dir を渡す:
#   $3 = WSL form (/mnt/<drive>/path/to/scripts)
#   $4 = Windows form (C:\path\to\scripts) → wsldev-port の Allocate-Port.ps1 path 置換に使う
& wsl.exe -d $Name -u root -- bash /tmp/init-distro.sh $Name $DevUser $wslScriptRoot $ScriptRoot
if ($LASTEXITCODE -ne 0) { throw "init-distro.sh が失敗しました (exit=$LASTEXITCODE)" }

# 6. 終了 (/etc/wsl.conf を反映)
Write-Host "[4/4] $Name を再起動 (/etc/wsl.conf 反映)"
& wsl.exe --terminate $Name | Out-Null

Write-Host ''
Write-Host "完了: ディストロ '$Name' を作成しました。" -ForegroundColor Green
Write-Host "次の手順: 管理者 PowerShell で .\Sync-WslHostsEntries.ps1 を実行して Windows hosts に '$Name' のエントリを反映してください。" -ForegroundColor Yellow
$global:LASTEXITCODE = 0
