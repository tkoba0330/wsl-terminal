# 共通バリデーション: github.config.psd1 の必須フィールド検査。
# 他スクリプトから dot-source して使う。
function Get-ValidatedGitHubConfig {
    [CmdletBinding()]
    param(
        [string] $ConfigPath
    )
    if (-not $ConfigPath) {
        $ConfigPath = Join-Path (Split-Path -Parent $PSCommandPath) 'github.config.psd1'
    }
    if (-not (Test-Path $ConfigPath)) {
        throw "config 不在: $ConfigPath"
    }
    $config = Import-PowerShellDataFile -LiteralPath $ConfigPath

    if (-not $config.Tokens) {
        throw "${ConfigPath}: 'Tokens' キーが見つかりません"
    }

    $errors  = @()
    $names   = @{}
    $allowedPermValues = @('read','write','none')
    $allowedPermKeys   = @('Contents','Issues','PullRequests','Metadata',
                           'Actions','Administration','Codespaces','Deployments',
                           'Environments','Pages','Secrets','Variables','Webhooks',
                           'Workflows','RepositoryAdvisories','RepositoryProjects')

    foreach ($t in $config.Tokens) {
        $label = if ($t.Distro) { $t.Distro } else { '<無名>' }

        foreach ($req in 'Distro','Description','Repos','Permissions','ExpirationDays') {
            if (-not $t.ContainsKey($req)) {
                $errors += "[$label] 必須フィールド '$req' が未設定です"
            }
        }

        if ($t.Distro) {
            if ($names.ContainsKey($t.Distro)) {
                $errors += "[$($t.Distro)] Distro が重複しています"
            }
            $names[$t.Distro] = $true
        }

        if (-not $t.Description) {
            $errors += "[$label] Description が空です"
        }

        if (-not $t.Repos -or $t.Repos.Count -eq 0) {
            $errors += "[$label] Repos が空です"
        } else {
            foreach ($r in $t.Repos) {
                if ($r -notmatch '^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$') {
                    $errors += "[$label] Repos の '$r' は 'owner/repo' 形式ではありません"
                }
            }
        }

        if (-not $t.Permissions -or $t.Permissions.Count -eq 0) {
            $errors += "[$label] Permissions が空です"
        } else {
            foreach ($k in $t.Permissions.Keys) {
                if ($allowedPermKeys -notcontains $k) {
                    $errors += "[$label] Permissions に未知のキー '$k' があります (許可: $($allowedPermKeys -join ', '))"
                }
                $v = $t.Permissions[$k]
                if ($allowedPermValues -notcontains $v) {
                    $errors += "[$label] Permissions['$k']='$v' は許可値外 (許可: $($allowedPermValues -join ', '))"
                }
            }
            if (-not $t.Permissions.ContainsKey('Metadata')) {
                $errors += "[$label] Permissions.Metadata は必須 (GitHub が自動付与)"
            }
        }

        if ($t.ExpirationDays) {
            if ($t.ExpirationDays -lt 1 -or $t.ExpirationDays -gt 366) {
                $errors += "[$label] ExpirationDays=$($t.ExpirationDays) は 1-366 の範囲で設定してください"
            }
        }
    }

    if ($errors.Count -gt 0) {
        $msg = "github.config.psd1 検証エラー:`n  - " + ($errors -join "`n  - ")
        throw $msg
    }

    return $config
}

function Get-PermDisplayName {
    param([string] $Value)
    switch ($Value) {
        'read'  { return 'Read-only' }
        'write' { return 'Read and write' }
        'none'  { return 'No access' }
        default { return $Value }
    }
}

function Read-GhTokenState {
    param([string] $StatePath)
    if (-not $StatePath) {
        $StatePath = Join-Path (Split-Path -Parent $PSCommandPath) '.gh-tokens.state.json'
    }
    if (-not (Test-Path $StatePath)) {
        return @{ comment = ''; tokens = @{} }
    }
    $raw = Get-Content -Raw -LiteralPath $StatePath
    if (-not $raw) { return @{ comment = ''; tokens = @{} } }
    return ($raw | ConvertFrom-Json -AsHashtable)
}

function Write-GhTokenState {
    param(
        [Parameter(Mandatory)] $State,
        [string] $StatePath
    )
    if (-not $StatePath) {
        $StatePath = Join-Path (Split-Path -Parent $PSCommandPath) '.gh-tokens.state.json'
    }
    ($State | ConvertTo-Json -Depth 10) | Set-Content -LiteralPath $StatePath -Encoding UTF8
}
