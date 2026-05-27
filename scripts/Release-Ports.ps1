<#
.SYNOPSIS
  .port-allocations.json から払い出しを削除する。
  -Purpose 未指定: 指定 distro の全 purpose を削除。
  -Purpose 指定:   その (distro, purpose) のみ削除。空になった distro バケットは自動で消す。

.DESCRIPTION
  Remove-DevDistro.ps1 からは -Distro のみで呼ばれ、distro unregister 後にエントリを掃除する。
  手動メンテ用途 (__probe__ のゴミ削除など) では -Purpose を併用する。
  指定 distro / purpose が存在しない場合は no-op (warning のみ、exit 0)。

.PARAMETER Distro
  対象 distro 名 (必須)。

.PARAMETER Purpose
  個別削除する purpose 名 (任意)。指定すると distro 全削除ではなく該当 purpose のみ消す。
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory)] [string] $Distro,
    [string] $Purpose
)

$ErrorActionPreference = 'Stop'

$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$path       = Join-Path $ScriptRoot '.port-allocations.json'
$lockPath   = $path + '.lock'

if (-not (Test-Path $path)) {
    Write-Verbose "no allocations file ($path) - nothing to release"
    return
}

function ConvertTo-Hashtable {
    param($obj)
    if ($null -eq $obj) { return @{} }
    if ($obj -is [hashtable]) { return $obj }
    if ($obj -is [System.Collections.IDictionary]) {
        $h = @{}; foreach ($k in $obj.Keys) { $h[$k] = ConvertTo-Hashtable $obj[$k] }; return $h
    }
    if ($obj -is [System.Management.Automation.PSCustomObject]) {
        $h = @{}; foreach ($p in $obj.PSObject.Properties) { $h[$p.Name] = ConvertTo-Hashtable $p.Value }; return $h
    }
    return $obj
}

$lock = $null
try {
    $lock = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)

    $raw = [System.IO.File]::ReadAllText($path)
    if ([string]::IsNullOrWhiteSpace($raw)) { return }

    $state = ConvertTo-Hashtable ($raw | ConvertFrom-Json)
    if (-not $state.ContainsKey('allocations') -or $null -eq $state.allocations) { return }
    if (-not $state.allocations.ContainsKey($Distro)) {
        Write-Warning "no entries for '$Distro' - nothing to release"
        return
    }

    $bucket = $state.allocations[$Distro]
    $bucketCount = if ($bucket -is [hashtable]) { $bucket.Keys.Count } else { 0 }

    $dirty = $false

    if ($PSBoundParameters.ContainsKey('Purpose') -and -not [string]::IsNullOrWhiteSpace($Purpose)) {
        # 個別削除
        if (-not ($bucket -is [hashtable]) -or -not $bucket.ContainsKey($Purpose)) {
            Write-Warning "no entry for '$Distro/$Purpose' - nothing to release"
            return
        }
        if ($PSCmdlet.ShouldProcess("$Distro/$Purpose", "Release single port allocation")) {
            $bucket.Remove($Purpose)
            $dirty = $true
            Write-Host "Released allocation '$Distro/$Purpose'." -ForegroundColor DarkCyan

            # 空になった distro bucket は綺麗に消す
            if ($bucket.Keys.Count -eq 0) {
                $state.allocations.Remove($Distro)
                Write-Host "  (distro bucket '$Distro' was empty - removed)" -ForegroundColor DarkGray
            }
        }
    }
    else {
        # distro 全削除 (従来動作)
        if ($PSCmdlet.ShouldProcess($Distro, "Release $bucketCount port allocation(s)")) {
            $state.allocations.Remove($Distro)
            $dirty = $true
            Write-Host "Released $bucketCount allocation(s) for '$Distro'." -ForegroundColor DarkCyan
        }
    }

    if ($dirty) {
        $json = $state | ConvertTo-Json -Depth 10
        $tmp  = $path + '.tmp'
        [System.IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $tmp -Destination $path -Force
    }
}
finally {
    if ($lock) { try { $lock.Close(); $lock.Dispose() } catch {} }
    if (Test-Path $lockPath) {
        try { Remove-Item -LiteralPath $lockPath -Force -ErrorAction SilentlyContinue } catch {}
    }
}
