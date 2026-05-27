# WSL Dev Tools

プロダクト単位でクリーンな WSL2 ディストロを量産・運用するためのインフラと、それを GUI で管理するデスクトップアプリです。AI 駆動開発で「複数プロダクトの作業環境がだんだん混ざって汚れる」のを避けるため、プロダクトごとに使い捨て可能な Ubuntu 24.04 ベース distro を立て、Docker / Node.js / Claude Code / GitHub CLI などをあらかじめ仕込んだ状態で渡せるようにしています。

---

## 同梱されているもの

| コンポーネント | 役割 | パス |
|---|---|---|
| **scripts/** | distro 作成 / hosts 同期 / GitHub PAT 管理の PowerShell 自動化スクリプト群 | `C:\wsl\scripts\` |
| **app/** | デスクトップ (WPF / .NET 10) の管理 GUI。トレイ常駐、distro 一覧、hosts 同期、PAT 期限通知、設定など | `C:\wsl\app\` |
| **distros.config.psd1** | distro 名 / 公開ポート / 用途メタの SSOT | `scripts\distros.config.psd1` |
| **github.config.psd1** | distro 単位の Fine-grained PAT 契約 (対象 repo / 期待 permissions / 有効期間) の SSOT | `scripts\github.config.psd1` |

GUI と CLI は同じ config ファイルを参照するので、どちらから操作しても結果は同じです。GUI を入れずに PowerShell だけで完結する運用も可能です。

---

## 主要コンセプト

### Hosts mapping by Sync (distro 名で直接アクセス)

WSL2 NAT モードでは distro の eth0 IP は Windows から **直接ルーティング可能** なので、Windows の hosts ファイルに `<distro 名> -> <eth0 IPv4>` を登録してしまえば、`http://saisan:5173` のようなホスト名 URL でブラウザから到達できる。WSL2 IP は再起動で変わるため、起動毎に **`Sync hosts`** (GUI) または `Sync-WslHostsEntries.ps1` (管理者 CLI) を流して hosts ファイルの管理ブロックを書き換える設計。

```
Windows ブラウザ
   ↓ http://saisan:5173
Windows hosts ('saisan' -> 172.x.x.x)   ← Sync で書換
   ↓
saisan distro の eth0:5173 (vite が 0.0.0.0 で listen 必須)
```

ポイント:
- distro 内サービスは **`0.0.0.0` で bind 必須**。`127.0.0.1` 限定だと Windows から直接 IP 経由で届かない。
- 複数 distro が同じポート (例 :80) を使っても **衝突しない**。各 distro が独立した名前空間 (= ホスト名) を持つため。
- Cookie / Origin が distro ごとに自然に分離される (`Domain=saisan` で本番に近い動作)。
- 新しいポートを増やしても hosts ブロックは触らない (ホスト名解決だけが必要、ポート番号はそのまま)。

> 旧 portproxy + offset 方式 (`localhost:11080` 等) は Phase 5 で廃止しました。

### config = Single Source of Truth

`distros.config.psd1` と `github.config.psd1` は必須メタデータが空ならスクリプト実行時に reject されます (validator で強制)。GUI もこれら同じファイルを round-trip writer で編集するため、ヘッダーコメントや BOM は保たれます。

### GitHub PAT (Fine-grained) の契約 / 実績分離

| ファイル | 役割 |
|---|---|
| `github.config.psd1` (契約) | distro / repo / permissions / 有効日数 — トークン値は持たない |
| `.gh-tokens.state.json` (実績) | 発行日 / 期限 / 検証日 — Setup スクリプトが更新 |
| distro 内 `~/.config/gh/hosts.yml` | トークン値の唯一の保管先 — Windows 側には残さない |

個人 fine-grained PAT 発行 API は GitHub に存在しないため発行は GUI 必須ですが、CLI 側 (`Setup-DistroGitHub.ps1` または GUI の Setup ボタン) で登録 → 検証は自動化されています。契約が編集されると state に `contractEditedOn` が立ち、GUI 上は `再登録要` ステータスで Re-setup を促します。

---

## 前提条件

| 項目 | 推奨 |
|---|---|
| OS | Windows 11 Pro 22H2 以上 (Windows 10 でも可) |
| WSL | バージョン 2 (`wsl --version` で確認) |
| `.wslconfig` | `networkingMode=NAT` (mirrored だと distro 個別 IP 不可) |
| .NET | アプリ実行時は **不要** (self-contained ビルド時)。ソースビルドには .NET 10 SDK |
| 管理者権限 | hosts 同期 / distro 撤去のときだけ必要 (GUI の Broker 経由で 1 度の UAC で済ます) |

`.wslconfig` の例:
```ini
[wsl2]
networkingMode=NAT
dnsTunneling=true
autoProxy=true
```

---

## ポート払い出し (`wsldev-port`)

> 図解付きの詳細ドキュメント: [`docs/port-allocation.md`](docs/port-allocation.md)

WSL2 NAT モードでは全 distro が同じ network namespace を共有するため、別 distro と同じポートを bind すると **netns レベルで衝突** します (saisan が :5173 を取ると dev-N-AppStore は :5173 を bind 失敗)。これを回避するため、distro から Windows ホストの `Allocate-Port.ps1` に「このポート使いたい」と問い合わせ、衝突回避済みの実ポートを払い出す仕組みを用意しています。

### 仕組み

```
distro (saisan)
  $ wsldev-port vite 5173
   ↓ powershell.exe interop
Windows  C:\wsl\scripts\Allocate-Port.ps1
   ↓ ファイル lock + idempotent allocation
C:\wsl\scripts\.port-allocations.json
   ↓ 戻り値 (例: 5173)
distro
  → ~/.config/wsldev/ports.env に書き出して compose.yml / .env から参照
```

- 同じ `(distro, purpose)` の再要求は **常に同じ値** を返す (idempotent)
- 他 distro と衝突したら **`Preferred + 1, +2, …`** と線形にずらす (`MaxOffset=100` で十分)
- `lastAccessedAt` を毎回更新 → GUI Ports パネルに `updated 5m ago` 等で表示
- 状態ファイル `.port-allocations.json` は `.gitignore` 対象 (マシン依存)

### distro 内の使い方 (`~/.claude/skills/wsl-ports.md` でも案内)

```bash
# 1. 払い出し
mkdir -p ~/.config/wsldev
cat > ~/.config/wsldev/ports.env <<EOF
VITE_PORT=$(wsldev-port vite 5173)
API_PORT=$(wsldev-port api  8000)
DB_PORT=$(wsldev-port  db   5432)
EOF

# 2. 起動 (dev compose)
set -a; source ~/.config/wsldev/ports.env; set +a
docker compose up

# 3. ブラウザ (hosts 同期済み前提)
# http://saisan:${VITE_PORT}
# http://saisan:${API_PORT}
```

`vite.config.ts` / `package.json` の dev script は **`process.env.VITE_PORT` を読む** ように書く:
```ts
server: { host: true, port: parseInt(process.env.VITE_PORT || '5173') }
```

### 既存 distro への後付け (Repair)

`init-distro.sh` で deploy しているのは新規 distro 作成時のみ。既存 distro へ `wsldev-port` と skill ファイルを後付けするには:

```powershell
# 全 distro
C:\wsl\scripts\Repair-DistroPortTooling.ps1

# 特定 distro
C:\wsl\scripts\Repair-DistroPortTooling.ps1 -Distro saisan
```

### 状態確認 / 解放

```powershell
# 一覧 (CLI)
C:\wsl\scripts\Show-PortAllocations.ps1

# distro 撤去時の解放 (Remove-DevDistro.ps1 から自動的に呼ばれる)
C:\wsl\scripts\Release-Ports.ps1 -Distro <name>
```

GUI 側 Ports パネルでも distro ごとに preferred / actual / 最終更新時刻が表示されます。

---

## サービス側必須設定: `0.0.0.0` で bind する

distro 内のサービスは **すべて `0.0.0.0` (any アドレス) で listen** する必要があります。`127.0.0.1` 限定だと Windows から直接 IP で届かず、hosts 経由の URL もエラーになります。AI に渡すテンプレ:

| サービス | 設定 |
|---|---|
| Vite | `package.json` の `"dev": "vite --host"` または `vite.config.ts` で `server.host = true` |
| FastAPI / uvicorn | `uvicorn app.main:app --host 0.0.0.0 --port 8000` |
| Next.js | `next dev -H 0.0.0.0` |
| Express / Node | `app.listen(port, '0.0.0.0')` (引数省略でも 0.0.0.0) |
| PostgreSQL (生) | `postgresql.conf` の `listen_addresses = '*'` |
| Docker compose | `ports: - "0.0.0.0:5173:5173"` |

確認:
```bash
ss -tln | grep -E ':(5173|8000)'
# 期待: 0.0.0.0:5173 / 0.0.0.0:8000
```

---

## SPA + backend の `.env` 設定例

```env
# saisan distro 内 .env
VITE_API_URL=http://saisan:8000
DATABASE_URL=postgres://user:pass@localhost:5432/saisan_dev
CORS_ORIGINS=http://saisan:5173
```

ブラウザ → `http://saisan:5173` (Vite) → JS bundle が `fetch('http://saisan:8000')` → Windows hosts で `saisan` 解決 → distro:8000 (FastAPI) という流れ。同 distro 内のプロセス間呼び出しは `localhost:8000` で OK。

---

## デスクトップアプリ (app/)

### 起動と常駐

ビルド後の `WslDevTools.App.exe` を実行するとトレイに常駐します (メインウィンドウは初回非表示)。トレイアイコンをダブルクリックするとコンソールが開きます。

![Tray context menu](docs/screenshots/tray-menu.png)

### Distros パネル

`distros.config.psd1` 登録済みの distro と、WSL に存在するが config 未登録の distro を区別表示します。Start/Stop / Edit / (オプションで) Remove ができます。Refresh ボタンで各 distro の running 状態と eth0 IPv4 を即時取り直します。

![Distros panel](docs/screenshots/distros.png)

### Ports パネル

distro ごとに展開できる Expander 形式。各ポート行には **「IP で開く」**(`http://<eth0 ip>:<port>`) と **「ホスト名で開く」**(`http://<distroName>:<port>`) の 2 つのボタンがあり、デフォルトブラウザで即時開けます。

**Sync hosts** ボタンで Windows hosts ファイルの管理ブロックを書き換えます (UAC 1 回)。

![Ports panel](docs/screenshots/ports.png)

### GitHub Auth パネル

PAT 契約を一覧表示し、**Setup PAT** で発行ページを開く → 貼り付け → 認証 → repo アクセス検証を流します。

- `期限切れ` / `期限間近` / `再登録要` でステータスに色付け
- Edit で契約 (`github.config.psd1`) を round-trip 編集
- 24 時間ごとに期限チェックして閾値以下ならトレイ通知

![GitHub Auth panel](docs/screenshots/github-auth.png)
![Setup PAT dialog](docs/screenshots/setup-pat.png)

### Logs パネル

In-memory リングバッファ (直近 500 件) + 日次ロールのファイル `%LOCALAPPDATA%\WslDevTools\logs\app-YYYYMMDD.log` (14 日保持) を組み合わせ。Level / Source / Search の 3 軸でフィルタ、Open folder で保存先を Explorer に渡します。

![Logs panel](docs/screenshots/logs.png)

### Settings パネル

| 設定 | 概要 |
|---|---|
| Auto-sync hosts on startup | 起動直後に自動で hosts 同期を流す |
| PAT warning threshold | 残日数がこの値を下回ったら「期限間近」(1-90, 既定 14) |
| WSL root directory | distro vhdx と config ファイル群の格納先 (既定 `C:\wsl`) |
| Enable distro revoke | Distros パネルに撤去ボタンを表示 (誤操作防止のため既定 OFF) |

設定値は `%LOCALAPPDATA%\WslDevTools\settings.json` に保存され、変更は次回操作から即時反映 (アプリ再起動不要)。

![Settings panel](docs/screenshots/settings.png)

> スクリーンショットは順次差し替え予定 (`docs/screenshots/` 配下、placeholder)。

---

## CLI (scripts/) のよく使うコマンド

`C:\wsl\scripts\` 配下で実行:

| 目的 | コマンド | 権限 |
|---|---|---|
| distro / ポート一覧表示 | `.\Show-DevDistroPorts.ps1` | 一般 |
| 新 distro 作成 | `.\New-DevDistro.ps1 -Name <name>` (config 追記後) | 一般 |
| hosts 同期 | `.\Sync-WslHostsEntries.ps1` | **管理者** |
| distro 撤去 | `.\Remove-DevDistro.ps1 -Name <name>` (hosts 再同期 + ポート解放) | **管理者** |
| ポート払い出し状況表示 | `.\Show-PortAllocations.ps1` | 一般 |
| ポート払い出し解放 (個別) | `.\Release-Ports.ps1 -Distro <name>` | 一般 |
| 既存 distro に wsldev-port 配置 | `.\Repair-DistroPortTooling.ps1 [-Distro <name>]` | 一般 |
| GitHub PAT 契約一覧 / 期限警告 | `.\Show-DistroGitHub.ps1` | 一般 |
| GitHub PAT 登録 (対話) | `.\Setup-DistroGitHub.ps1 -Distro <name>` | 一般 |
| 設定 dry-run | `.\Sync-WslHostsEntries.ps1 -WhatIf` | **管理者** |

管理者シェル起動例:
```powershell
Start-Process powershell -Verb RunAs -ArgumentList '-NoExit','-Command',`
  "Set-Location C:\wsl\scripts; .\Sync-WslHostsEntries.ps1"
```

distro 接続: `wsl -d <name>` (例: `wsl -d saisan`)

---

## クイックスタート

新しい distro を 1 つ作るまで。

1. `scripts\distros.config.psd1` に新エントリを追記 (`Name` / `TargetSystem` / `Purpose` / `Ports` / `Repository`)
2. ```powershell
   cd C:\wsl\scripts
   .\New-DevDistro.ps1 -Name <name>
   ```
3. ```powershell
   # 管理者で
   .\Sync-WslHostsEntries.ps1
   ```
4. `wsl -d <name>` で入って動作確認 + 各サービスを `0.0.0.0` で起動
5. ブラウザで `http://<name>:<port>` で疎通確認
6. (任意) `github.config.psd1` に PAT 契約を追記し、GUI から **Setup PAT** で発行 → 認証

---

## アーキテクチャ概略

```
┌─────────────────────────────────────────────────────────┐
│  WslDevTools.App  (WPF / WinExe, .NET 10)               │
│  ─ Distros / Ports / GitHubAuth / Logs / Settings 各 VM  │
│  ─ TrayIconHost (H.NotifyIcon.Wpf) + SplashScreen        │
│  ─ PatExpirationNotifier (BackgroundService, 24h)        │
└──────┬─────────────────────────┬────────────────────────┘
       │ DI                      │ Named pipe (UAC 1 回)
       ▼                         ▼
┌────────────────────────┐  ┌──────────────────────────┐
│  WslDevTools.Core      │  │  WslDevTools.Broker.exe  │
│  ─ DistrosConfigStore  │  │  (admin manifest)        │
│  ─ GitHubConfigStore   │  │  ─ HostsFileManager 経由  │
│  ─ TokenStateStore     │  │    %WINDIR%\...\hosts 書換│
│  ─ DistroStatusPoller  │  │  ─ Remove-DevDistro      │
│  ─ HostsFileManager    │  └──────────────────────────┘
│  ─ AppSettingsStore    │
│  ─ InMemoryAppLog +    │
│    FileAppLogSink      │
└──────┬─────────────────┘
       │ PowerShell SDK / wsl.exe
       ▼
┌─────────────────────────────────────────────────────────┐
│  scripts\*.ps1                                           │
│  ─ New-DevDistro.ps1 / Remove-DevDistro.ps1              │
│  ─ Sync-WslHostsEntries.ps1 / Show-DevDistroPorts.ps1    │
│  ─ Setup-DistroGitHub.ps1 / Show-DistroGitHub.ps1        │
│  ─ _Validate-*Config.ps1 (validator 共通モジュール)      │
└─────────────────────────────────────────────────────────┘
```

- アプリは **Microsoft.Extensions.Hosting** の DI を採用、ViewModel は `CommunityToolkit.Mvvm` の `[ObservableProperty]` / `[RelayCommand]` ベース
- 管理者操作は `WslDevTools.Broker.exe` (requireAdministrator manifest) を named pipe で起動するため、UAC ダイアログを 1 つの管理タスクで使い回せる
- PSD1 は **値置換編集** (round-trip writer) でコメント / BOM / 改行コードを保つ。validate-then-rollback で書き戻し失敗時はバイト列を巻き戻す
- hosts ファイルは管理ブロック (`# === BEGIN WslDevTools ===` ～ `# === END WslDevTools ===`) を idempotent に置換し、ブロック外のユーザー設定は触らない

詳細プランは [`plans/wpf-management-app.md`](plans/wpf-management-app.md) を参照。

---

## トラブルシューティング

| 症状 | 対処 |
|---|---|
| `http://<distro>:<port>` で繋がらない | (1) サービスが `0.0.0.0` で listen しているか `ss -tln` で確認, (2) **Refresh** で IPv4 を最新化 → **Sync hosts** をやり直す, (3) hosts ファイル末尾の BEGIN/END ブロックの内容を直接確認 |
| `localhost:<port>` は繋がるが `<distro>:<port>` は NG | サービスが `127.0.0.1` 限定 listen している。distro 並走方式では使えないので `0.0.0.0` で bind しなおす |
| `localhost:<port>` でも繋がるが、複数 distro 同時運用したら 1 台しか見えなくなった | WSL2 自動 localhost 転送は同名ポートで衝突する。`<distro>:<port>` に切り替える |
| `Sync-WslHostsEntries.ps1` で文字化け / パース失敗 | `.ps1` / `.psd1` を **UTF-8 BOM** で保存。non-ASCII 記号 (em-dash / curly quotes) を文字列リテラルに含めない |
| GitHub Auth ページで永遠に Loading | `gh-tokens.state.json` が壊れている可能性。アプリ終了後にファイルを削除して再起動すれば再生成される (実績は失われるので Setup PAT で再登録) |
| トレイ通知が出ない | Windows の通知設定でアプリの通知が許可されているか確認。`%LOCALAPPDATA%\WslDevTools\logs\` に PAT 期限評価のログが残るので併せて確認 |
| アプリ起動失敗 | `WslDevTools.App.exe` を直接起動して例外ダイアログを確認。`AppDomain.UnhandledException` がスタックを表示する |

---

## ソースからのビルド

```powershell
# 必須: .NET 10 SDK
winget install Microsoft.DotNet.SDK.10

cd C:\wsl\app
dotnet build              # 開発ビルド (bin/Debug/net10.0-windows/)
dotnet publish src\WslDevTools.App\WslDevTools.App.csproj `
    -c Release -r win-x64 --self-contained true `
    -o publish              # 配布用 (Inno Setup の入力にも使う)
```

---

## ライセンス

社内ツール (WIP)。ライセンスは別途決定予定。
