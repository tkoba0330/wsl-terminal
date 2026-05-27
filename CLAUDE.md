# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## このリポジトリの目的

`C:\wsl\` は **プロダクト単位でクリーンな WSL2 ディストロを量産・運用するインフラ**。プロダクト本体のコードは入れず、distro を作る・整える・撤去する自動化スクリプトと設定が本体。プロダクト固有の作業は各 distro 内で行う (例: `dev-N-AppStore` 内で N-AppStore の開発)。

## アーキテクチャ (big picture)

### 2 つの Single Source of Truth

| ファイル | 何を定義する | 連動するスクリプト |
|---|---|---|
| `scripts/distros.config.psd1` | distro 名 / ポートオフセット / 公開ポート / 用途メタデータ | `New-DevDistro.ps1`, `Sync-WslPortForwards.ps1`, `Show-DevDistroPorts.ps1`, `Remove-DevDistro.ps1` |
| `scripts/github.config.psd1` | distro 単位の GitHub Fine-grained PAT 契約 (対象 repo / 期待 permissions / 有効期間) | `Setup-DistroGitHub.ps1`, `Show-DistroGitHub.ps1` |

両方の `.psd1` は **必須メタデータが空ならスクリプト実行時に reject される**。バリデータは `_Validate-DistrosConfig.ps1` / `_Validate-GitHubConfig.ps1` で、各操作スクリプトが冒頭で dot-source する。

### ポート割り当ての設計思想

- distro 内の Docker コンテナは **標準ポート (80, 5432, 8080, …) のまま** 動かす (AI 駆動開発時にコンテナ側ポートを書き換えさせない)
- ホスト側ポートは `HostPortOffset + 標準ポート` で算出 (例: distro offset +12000 / 内部 80 → host 12080)
- 衝突吸収は **Windows 側 `netsh interface portproxy`** で実装 (`listenaddress=127.0.0.1` 固定 / 外部公開しない / ファイアウォール変更不要)
- WSL2 IP は再起動で変わるので、`Sync-WslPortForwards.ps1` を起動毎に管理者で実行して portproxy を再構成する idempotent 設計

### GitHub PAT の設計思想

- distro ごとに独立した fine-grained PAT
- 契約 (`.psd1`): repo / permissions / 有効日数 — トークン値は持たない
- 実績 (`.gh-tokens.state.json`): 発行日 / 期限 / 検証日 — Setup スクリプトが更新
- トークン値: **distro 内 `~/.config/gh/hosts.yml` のみ**。Windows 側には残さない
- 個人 fine-grained PAT 発行 API は GitHub に存在しないため **発行は GUI 必須**。CLI 側 (`Setup-DistroGitHub.ps1`) は登録〜検証のみ自動化
- merge 禁止は PAT permissions では不可能 (Contents:Write 必須なため) → **リポジトリ側 Branch protection で補強する前提**

### distro 作成の流れ (New-DevDistro.ps1)

1. config を validate → 対象エントリを取得
2. Ubuntu 24.04 minimal rootfs (`cdimage.ubuntu.com/ubuntu-base/...tar.gz`, ~29MB) をキャッシュ DL
3. `wsl --import` で C:\wsl\<Name>\ext4.vhdx を作成
4. `init-distro.sh` を `/mnt/c` 経由で読み (`tr -d '\r'` で CRLF 除去) `bash` 実行 — apt 最小ツール / Docker CE / Node.js LTS / Claude Code / GitHub CLI / ripgrep / dev ユーザ作成 / `/etc/wsl.conf` 配置
5. `wsl --terminate` で `/etc/wsl.conf` 反映

ベースは Docker Desktop に依存しない (cdimage 直 DL)。

## よく使うコマンド

`C:\wsl\scripts\` 配下で実行:

| 目的 | コマンド | 権限 |
|---|---|---|
| distro / ポート一覧表示 | `.\Show-DevDistroPorts.ps1` | 一般 |
| 新 distro 作成 | `.\New-DevDistro.ps1 -Name <name>` (config 追記後) | 一般 |
| portproxy 同期 | `.\Sync-WslPortForwards.ps1` | **管理者** |
| distro 撤去 | `.\Remove-DevDistro.ps1 -Name <name>` | **管理者** |
| GitHub PAT 契約一覧 / 期限警告 | `.\Show-DistroGitHub.ps1` | 一般 |
| GitHub PAT 登録 (対話) | `.\Setup-DistroGitHub.ps1 -Distro <name>` | 一般 |
| 設定 dry-run | `.\Sync-WslPortForwards.ps1 -WhatIf` | **管理者** |

管理者シェル起動:
```powershell
Start-Process powershell -Verb RunAs -ArgumentList '-NoExit','-Command',"Set-Location C:\wsl\scripts; .\Sync-WslPortForwards.ps1"
```

distro 接続: `wsl -d <name>` (例: `wsl -d dev-N-AppStore`)

## 編集時の必須ルール

### 1. PowerShell ファイル (.ps1 / .psd1) は UTF-8 BOM 必須

Windows PowerShell 5.1 は BOM 無し UTF-8 を Shift-JIS と誤認し、日本語文字列や非 ASCII 記号でパース崩壊する。Edit / Write 後は必ず BOM を付与:

```powershell
$utf8Bom = [System.Text.UTF8Encoding]::new($true)
Get-ChildItem "C:\wsl\scripts\*.ps1","C:\wsl\scripts\*.psd1" | ForEach-Object {
  $b = [System.IO.File]::ReadAllBytes($_.FullName)
  if (-not ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)) {
    $c = [System.IO.File]::ReadAllText($_.FullName)
    [System.IO.File]::WriteAllText($_.FullName, $c, $utf8Bom)
  }
}
```

### 2. 文字列リテラルでは em-dash (—) / curly quotes 等の非 ASCII 記号を使わない

代わりに `-`, `--`, ASCII の `"` を使う。BOM があっても、表示位置によっては入力パスでエンコードが揺れて事故る。

### 3. PowerShell 5.1 で wsl.exe の stderr を吸収する

`.wslconfig` 警告などで wsl.exe が stderr に出力すると `$ErrorActionPreference = 'Stop'` が terminating error 化する。回避策:

- スクリプト先頭は `$ErrorActionPreference = 'Continue'` にし、明示 `throw` と `$LASTEXITCODE` チェックで失敗を捕捉する
- どうしても native エラーを抑止したい箇所は `& cmd.exe /c "wsl.exe ... 2>NUL"` で cmd 経由ラップ

### 4. WSL 内へ Windows 側スクリプトを渡す時は CRLF 除去

PS から native pipe で渡すと CRLF が混入する。`/mnt/c/wsl/scripts/<file>.sh` を `tr -d '\r'` してから実行するパターン (`New-DevDistro.ps1` 参照)。

### 5. config エントリは「ヘッダーコメント + 必須構造化フィールド」の二段構え

- `distros.config.psd1`: 各エントリ前に `対象システム / 主な用途 / 関連リポジトリ` のコメント + `TargetSystem` / `Purpose` フィールド
- `github.config.psd1`: `対象 distro / 対象システム / 主な利用シーン` のコメント + `Description` フィールド

未記入は validator が reject する。コメントだけだと運用で形骸化するため両立必須。

## ネットワーク前提

- `C:\Users\tkobayashi\.wslconfig` は `networkingMode=NAT` が前提 (mirrored だと portproxy が成立しない)
- `dnsTunneling=true` / `autoProxy=true` は VPN/プロキシ環境での AWS API (Cognito / CDK) 解決安定化のため有効。安易に外さない
- `worepoNET10` / `N-AppStore` の backend は AWS Cognito / CDK を使うため、`.wslconfig` 変更時は AWS 疎通 (`getent hosts cognito-idp.<region>.amazonaws.com` / `aws sts get-caller-identity`) を回帰確認すること

## ディレクトリ別の意味

- `scripts/` — 自動化基盤本体
- `<distro名>/` (例: `worepoNET10/`, `dev-N-AppStore/`) — 各 distro の `ext4.vhdx` 格納先 (vhdx は `.gitignore` で除外)
- `worepoNET10/old.codebase/` — `.NET 6 → .NET 10` 移行プロジェクトの **移行元参照ソース**。バイナリ (bin/obj) は除外、ソースは追跡対象
- `手順書/` — 日本語ドキュメント (Amazon Linux 2023 の WSL 化など、関連手順)
- `scripts/GITHUB-PAT-SETUP.md` — PAT 発行〜認証の検索キーワード付き手順書

## 既知の運用上の前提

- 既存の `N-AppStore` (Running) は今回の方針より前に作られた dirty な環境で、移行完了次第撤去予定
- `dev-N-AppStore` (HostPortOffset=12000) は N-AppStore のクリーン再構築先
- `worepoNET10` (HostPortOffset=11000) は使用中 (旧環境)、新方針への移行対象
- `tp-tkobayashi/N-AppStore` の Branch protection は **未設定** — PAT 配布前に GitHub UI で `main` 保護を有効化することが運用前提
