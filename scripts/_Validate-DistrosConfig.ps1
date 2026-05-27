# 共通バリデーション: distros.config.psd1 の必須フィールド検査。
# 他のスクリプトから dot-source して使う。
function Get-ValidatedDistrosConfig {
    [CmdletBinding()]
    param(
        [string] $ConfigPath
    )
    if (-not $ConfigPath) {
        $ConfigPath = Join-Path (Split-Path -Parent $PSCommandPath) 'distros.config.psd1'
    }
    if (-not (Test-Path $ConfigPath)) {
        throw "config 不在: $ConfigPath"
    }
    $config = Import-PowerShellDataFile -LiteralPath $ConfigPath

    if (-not $config.Distros) {
        throw "${ConfigPath}: 'Distros' キーが見つかりません"
    }

    $errors = @()
    $names  = @{}

    # hosts に書ける範囲だけ受け付ける (英数 + '-' + '_' + '.', 先頭は英数)。
    # WSL のディストロ名と一致するように WSL の制約も意識した形。
    $nameRegex = '^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$'

    foreach ($d in $config.Distros) {
        $label = if ($d.Name) { $d.Name } else { '<無名>' }

        # Ports は Phase 6+ で .port-allocations.json (動的払い出し) に移行したため
        # ここでは検証しない。エントリ側に残っていても無視する。
        foreach ($req in 'Name','TargetSystem','Purpose') {
            if (-not $d.ContainsKey($req) -or [string]::IsNullOrWhiteSpace([string]$d[$req])) {
                $errors += "[$label] 必須フィールド '$req' が未設定または空文字です"
            }
        }

        if ($d.Name) {
            if ($d.Name -notmatch $nameRegex) {
                $errors += "[$label] Name '$($d.Name)' が hosts ファイルで使える形式ではありません (英数 + '-' '_' '.' のみ、先頭は英数、63 文字以内)"
            }
            if ($names.ContainsKey($d.Name)) {
                $errors += "[$($d.Name)] Name が重複しています"
            }
            $names[$d.Name] = $true
        }
    }

    if ($errors.Count -gt 0) {
        $msg = "distros.config.psd1 検証エラー:`n  - " + ($errors -join "`n  - ")
        throw $msg
    }

    return $config
}
