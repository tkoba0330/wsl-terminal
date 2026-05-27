# WPF 管理ツール 実装プラン

`C:\wsl\scripts\` の PowerShell 自動化基盤に GUI を被せ、Docker Desktop ライクな「タスクトレイ常駐 + 管理コンソール」を提供する Windows 専用デスクトップアプリ。

---

## 1. 目的とスコープ

### このアプリで実現すること
- distro 一覧・状態の **可視化** (起動状態, IP, port マップ, PAT 期限)
- distro の **CRUD 操作** (create / start / stop / remove)
- portproxy の **同期・再構成** (UAC 1 回で複数操作)
- GitHub PAT の **登録・期限監視・トースト通知**
- 主要 config (`distros.config.psd1`, `github.config.psd1`) の **GUI 編集**
- 既存 PowerShell スクリプトの **再利用 (書き換えない)**

### スコープ内に追加 (決定事項)
- **インストーラー作成** (Phase 5 に組み込み)
- **Windows スタートアップ自動起動** (インストール時 ON、ユーザがタスクマネージャーから OFF にできる)

### スコープ外 (将来検討)
- distro 内シェル統合 (埋め込みターミナル)
- リモート Windows マシン管理
- portproxy の Windows 起動時自動同期 (UAC 頻発回避のため初期は手動)
- 自動アップデート (MSIX 化検討時に再検討)
- 認証情報の暗号化保管 (PAT 値そのものは扱わないため当面不要)

---

## 2. 技術スタック

| レイヤ | 採用 | バージョン / 備考 |
|---|---|---|
| ランタイム | .NET | **10.0 (LTS, EOL 2028-11)**。.NET 9 は STS で 2026-11 に EOL のため不採用 |
| UI フレームワーク | WPF | .NET 標準。Windows-only 前提なので Avalonia / MAUI は採らない |
| MVVM | `CommunityToolkit.Mvvm` | source generator で `[ObservableProperty]` / `[RelayCommand]` |
| デザイン言語 | **`WPF UI` (lepoco/wpfui)** | 9.3k★、2026-05 リリース継続、Win11 Mica/Tray ネイティブ。ModernWpf は最終リリース 2022 で停滞のため不採用 |
| トレイアイコン | `WPF UI` 標準の `NotifyIcon` コンポーネント | wpfui に内蔵。WinForms 混在不要 |
| トースト通知 | `Microsoft.Toolkit.Uwp.Notifications` | Windows 10/11 のネイティブ通知 |
| インストーラー | **Inno Setup 6** | per-user (`%LOCALAPPDATA%`) インストール、Authenticode 署名対応、`HKCU\...\Run` 登録もスクリプトで完結 |
| PowerShell 実行 | `Microsoft.PowerShell.SDK` | in-process Runspace。既存 `.ps1` を直接 invoke |
| 昇格 IPC | `System.IO.Pipes.NamedPipeServerStream` | Broker と本体間。JSON over pipe |
| シリアライズ | `System.Text.Json` | 標準ライブラリのみ |
| ロギング | `Microsoft.Extensions.Logging` + `Serilog` (file sink) | `%LOCALAPPDATA%\WslDevTools\logs\` |
| 単体テスト | `xunit` + `FluentAssertions` | Core ロジックのみ対象 |
| (オプション) Web 表示 | `Microsoft.Web.WebView2` | GitHub PAT 発行ページ埋め込み用 |

---

## 3. ソリューション構成

```
C:\wsl\app\
  WslDevTools.sln
  src/
    WslDevTools.App/             # WPF アプリ (UI + tray)
      App.xaml(.cs)              # NotifyIcon 初期化, DI コンテナ
      MainWindow.xaml(.cs)       # シェル (NavigationView)
      Views/
        DistrosView.xaml         # distro 一覧 + 操作
        PortMapView.xaml         # portproxy 一覧 + 同期
        GitHubAuthView.xaml      # PAT 状態 + 登録
        ConfigEditorView.xaml    # PSD1 GUI 編集
        LogsView.xaml            # ログ tail
      ViewModels/
      Tray/
        TrayIconHost.cs          # NotifyIcon ラッパー
      Services/                  # UI 専用サービス
      Resources/                 # アイコン, スタイル
    WslDevTools.Core/            # 業務ロジック (UI 非依存)
      Models/
        DistroDefinition.cs      # distros.config.psd1 のエンティティ
        TokenContract.cs         # github.config.psd1 のエンティティ
        TokenState.cs            # .gh-tokens.state.json
      PowerShell/
        PsHost.cs                # Runspace ラッパ
        ScriptInvoker.cs         # 既存 .ps1 を呼ぶ高レベル API
      Configs/
        DistrosConfigStore.cs    # PSD1 round-trip
        GitHubConfigStore.cs
        TokenStateStore.cs       # JSON
      Wsl/
        WslCli.cs                # wsl.exe ラッパ (list / -- exec)
      Network/
        PortProxyCli.cs          # netsh interface portproxy ラッパ
      Elevation/
        BrokerClient.cs          # Broker 起動 + 命令送信
    WslDevTools.Broker/          # 昇格ヘルパー (コンソール EXE)
      Program.cs                 # 名前付きパイプサーバー
      Handlers/
        PortProxyHandler.cs
        WslUnregisterHandler.cs
      app.manifest                # requireAdministrator
    WslDevTools.Contracts/       # Broker IPC で共有する型
      BrokerCommand.cs           # discriminated union (System.Text.Json)
      BrokerResponse.cs
  tests/
    WslDevTools.Core.Tests/
  README.md                       # ビルド・実行手順
```

ファイル配置: `C:\wsl\app\` 配下に固める。distro 自体のディレクトリ (`worepoNET10/`, `dev-N-AppStore/`) と分離。

---

## 4. アーキテクチャ

```
+----------------------------------------+
| WslDevTools.App  (WPF, 通常権限)       |
| - MainWindow / TrayIcon                |
| - DI: Microsoft.Extensions.Hosting    |
+--------------+-------------------------+
               | uses
               v
+----------------------------------------+
| WslDevTools.Core (UI 非依存)           |
| - PowerShell Runspace (in-process)    |
| - WSL CLI / netsh CLI ラッパ          |
| - Config Store (PSD1 / JSON)          |
| - Broker Client                        |
+------+------+-------------------+------+
       |      |                   |
       |      | spawn (UAC)       | (read-only ops)
       |      v                   v
       |  +---------------+   +---------------+
       |  | Broker (EXE,  |   | wsl.exe       |
       |  | Administrator)|   | netsh ...     |
       |  | NamedPipe svr |   | (一般権限可) |
       |  +---------------+   +---------------+
       |      |
       |      | json-over-pipe
       |      v
       |  netsh portproxy / wsl --unregister
       |
       v
   既存 scripts/*.ps1 (Validator / Show 系をそのまま呼ぶ)
```

### レイヤ責務

| レイヤ | 責務 | 例 |
|---|---|---|
| **App** | XAML + ViewModel + Tray + DI 配線 | `DistrosViewModel.RefreshAsync()` |
| **Core** | ビジネスロジック・外部プロセス I/O・状態管理 | `IDistroService.CreateAsync(name)` |
| **Broker** | 昇格が必要な操作のみを別プロセスで実行 | `PortProxyHandler.Add(host, distroIp, port)` |
| **Contracts** | App/Broker 間で共有する DTO | `BrokerCommand.AddPortProxy { ... }` |

---

## 5. UI 設計

### MainWindow レイアウト

WPF UI の `NavigationView` (左サイドバー) で 5 タブ:

```
[≡] WSL Dev Tools                            [_][□][×]
+------+----------------------------------+
| ▢    | Distros View                     |
| Distr|  +----+--------------+-------+   |
| os   |  |Name|State|IP      |Action|   |
| ▢    |  |...                       |   |
| Ports|  +-------------------------+   |
| ▢    |                                |
| Auth |  [Create distro] [Sync ports]  |
| ▢    |                                |
| Conf |                                |
| ▢    |                                |
| Logs |                                |
+------+--------------------------------+
```

### TrayIcon メニュー

```
WSL Dev Tools
├── Open Console
├── ─────────────────
├── dev-N-AppStore  (running, port 12080)  ▶
│   ├── Open Shell
│   ├── Stop
│   └── Browse :12080 (default browser)
├── worepoNET10  (stopped)                 ▶
│   ├── Start
│   └── Edit ports...
├── ─────────────────
├── Sync portproxy (admin)
├── Show all PAT status
├── ─────────────────
└── Exit
```

### 主要画面の interactivity

- **Distros View**: 一覧テーブル / 行クリックで詳細パネル / 各行に Start/Stop/Open Shell/Remove
- **Ports View**: distros.config.psd1 を反映した tree / Sync ボタンで Broker 経由実行
- **GitHub Auth View**: 契約 + 実績の 2 列。「Setup PAT...」ボタンで `Setup-DistroGitHub.ps1` を呼ぶダイアログ (SecureString 入力)
- **Config Editor**: フォームで編集 → Save で PSD1 書き戻し (round-trip 戦略は §7 参照)
- **Logs**: `%LOCALAPPDATA%\WslDevTools\logs\app-*.log` を tail

---

## 6. キー実装ポイント

### 6-1. PowerShell SDK で既存スクリプトを呼ぶ

```csharp
public class ScriptInvoker
{
    private readonly Runspace _rs;

    public ScriptInvoker()
    {
        var iss = InitialSessionState.CreateDefault();
        iss.ExecutionPolicy = ExecutionPolicy.Bypass;
        _rs = RunspaceFactory.CreateRunspace(iss);
        _rs.Open();
    }

    public async Task<IReadOnlyList<PSObject>> InvokeAsync(
        string scriptPath, IDictionary<string, object> parameters, CancellationToken ct)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = _rs;
        ps.AddCommand(scriptPath);
        foreach (var p in parameters) ps.AddParameter(p.Key, p.Value);
        var result = await Task.Run(() => ps.Invoke(), ct);
        if (ps.HadErrors)
            throw new PsScriptException(ps.Streams.Error.Select(e => e.ToString()));
        return result;
    }
}
```

ポイント:
- `Runspace` は **アプリ生存中 1 つ共有** (起動コスト削減)
- `Get-ValidatedDistrosConfig` は dot-source でなく **直接スクリプトファイルを invoke** する形に統一
- Streams.Information / Verbose / Warning は ViewModel から購読してログビューに流す

### 6-2. NotifyIcon を WPF App で使う

`WslDevTools.App.csproj`:
```xml
<PropertyGroup>
  <UseWPF>true</UseWPF>
  <UseWindowsForms>true</UseWindowsForms>
  <ApplicationManifest>app.manifest</ApplicationManifest>
</PropertyGroup>
```

`App.xaml.cs`:
```csharp
protected override void OnStartup(StartupEventArgs e)
{
    base.OnStartup(e);
    _tray = new TrayIconHost(_serviceProvider);
    _tray.Show();
    // MainWindow は明示クリック時のみ表示
    if (Args.Contains("--show")) ShowMainWindow();
}
```

`TrayIconHost`:
```csharp
public class TrayIconHost : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    public TrayIconHost(IServiceProvider sp) {
        _icon = new System.Windows.Forms.NotifyIcon {
            Icon = new Icon("Resources/tray.ico"),
            Visible = true,
            Text = "WSL Dev Tools"
        };
        _icon.MouseDoubleClick += (_, _) => sp.GetRequiredService<MainWindow>().Show();
        _icon.ContextMenuStrip = BuildMenu(sp);
    }
}
```

### 6-3. 昇格 Broker (UAC 1 回モデル)

**Broker 側 (`Program.cs`)**:
```csharp
var pipeName = $"WslDevTools-Broker-{Environment.UserName}-{sessionId}";
using var server = new NamedPipeServerStream(
    pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
    PipeOptions.Asynchronous, 4096, 4096,
    new PipeSecurity(...) /* 自分のみ接続許可 */);

while (!parentExited) {
    await server.WaitForConnectionAsync();
    var cmd = await JsonSerializer.DeserializeAsync<BrokerCommand>(server);
    var resp = cmd switch {
        AddPortProxy a   => RunNetsh($"add v4tov4 listenport={a.HostPort} ..."),
        DeletePortProxy d => RunNetsh($"delete v4tov4 ..."),
        UnregisterDistro u => RunWsl($"--unregister {u.Name}"),
        _ => Failure("unknown command")
    };
    await JsonSerializer.SerializeAsync(server, resp);
    server.Disconnect();
}
```

`app.manifest`:
```xml
<requestedExecutionLevel level="requireAdministrator" uiAccess="false" />
```

**Core 側 (`BrokerClient`)**:
- `EnsureRunningAsync()`: 起動済みならスキップ。未起動なら `Process.Start({ Verb = "runas" })` で UAC 表示 → 名前付きパイプの起動を待つ
- `SendAsync<TCommand, TResponse>(cmd)`: pipe 接続 → JSON 送 → 応答受
- 親プロセス終了検知: Broker は `Process.GetProcessById(parentPid)` を監視、親が消えたら自殺

### 6-4. PSD1 round-trip 戦略

`Import-PowerShellDataFile` は読めるが書き戻し標準 API はない。3 モードで対処:

| モード | 用途 | 実装 |
|---|---|---|
| **値置換モード** (デフォルト) | ポート番号変更など局所編集 | regex で対象 hashtable の特定キーだけ書き換え。コメント保持 |
| **エントリ追加モード** | distro 新規追加 | テンプレート (コメント付き hashtable) を末尾の `)` 直前に挿入 |
| **完全再生成モード** | 緊急時のリセット | コメント消失。ファイル冒頭ヘッダーは保持 |

実装:
- `DistrosConfigStore.UpdatePortAsync(distro, port, newPurpose)` → 値置換
- `DistrosConfigStore.AppendDistroAsync(definition)` → 追加
- 完全再生成は CLI 専用 (UI からは出さない)

### 6-5. 状態ポーリング設計

`StatusPollingService` (Hosted Service):
- 5 秒間隔で `wsl --list --running` と各 distro の `hostname -I` を取得
- 変更があれば `IObservable<DistroState>` で push
- 各 ViewModel は購読して UI 更新
- WSL ホスト全停止検知 → 復帰時に portproxy 自動再同期 (Broker 経由)

PAT 期限監視:
- 起動時 + 24 時間ごとに `.gh-tokens.state.json` チェック
- 残 14 日未満で BalloonTip 通知
- 期限切れで赤バッジ表示

---

## 7. フェーズ計画

各フェーズの **Done 基準** を明示。

### Phase 0: PoC (1-2 日)
- 空ソリューション・3 プロジェクト作成
- "Hello WSL" 表示の MainWindow
- NotifyIcon が起動・終了できる
- `WslCli.ListAsync()` で distro 一覧が取れる
- **Done**: アプリ起動 → トレイ表示 → ダブルクリックで Window → distro 名が出る

### Phase 1: Read-only ダッシュボード (3-5 日)
- DistrosView / PortMapView / GitHubAuthView の表示のみ
- `Show-DevDistroPorts.ps1` / `Show-DistroGitHub.ps1` を呼んで結果を表
- ステータスポーリング (5 秒)
- **Done**: 既存スクリプトの「表示」機能をすべて GUI で確認できる

### Phase 2: 操作系 (admin 不要) (3-5 日)
- New-DevDistro 呼び出し (進捗バー + ログ tail)
- Setup-DistroGitHub 呼び出し (PasswordBox で PAT 入力)
- distro Start / Stop (`wsl --terminate`, `wsl -d <name> -- true`)
- **Done**: distro の作成と PAT 登録が GUI 完結 (Sync は CLI のまま)

### Phase 3: 昇格ブローカー (5-7 日)
- WslDevTools.Broker プロジェクト作成 + manifest
- BrokerClient / NamedPipe IPC
- Sync portproxy / Remove distro を Broker 経由に
- UAC ダイアログ 1 回で複数操作実行可
- **Done**: GUI から portproxy 同期 / distro 撤去ができる

### Phase 4: 監視・通知・config エディタ (5-7 日)
- PAT 期限の BalloonTip 通知
- distros.config.psd1 の値置換編集 UI
- github.config.psd1 の権限設定 UI
- **Done**: 日常運用の 95% を GUI で完結

### Phase 5: 仕上げ (3-5 日)
- アイコン / スプラッシュ / 設定画面
- ログビューの絞り込み
- 起動時自動 portproxy 同期オプション
- README + スクリーンショット
- **Done**: 配布可能 (zip 配布レベル)

合計目安: **20-29 日 (1 名フルタイム想定)**。

---

## 8. リスクと緩和

| リスク | 影響 | 緩和策 |
|---|---|---|
| PSD1 書き戻しでコメント消失 | 編集ルール (§ CLAUDE.md) が形骸化 | 値置換モードをデフォルトに。完全再生成は明示オプトイン |
| WSL CLI 出力フォーマット変更 (Windows Update) | パース失敗 | `WslCli` クラスに集約、ユニットテストで実出力を固定 |
| Broker が UAC キャンセル / クラッシュ | admin 操作が無限待機 | タイムアウト + ハートビート (5 秒)。Broker 落ちたら再昇格を促す |
| PowerShell SDK が distros.config.psd1 (UTF-8 BOM) を誤読 | 設定読込失敗 | `Get-ValidatedDistrosConfig` を経由する (PS5.1 対策込) |
| GitHub PAT 値が WPF コンソールバッファに漏れる | 重大 | SecureString を最後まで保持、Marshal で plain → wsl pipe 直行 |
| WebView2 Runtime 未インストール | PAT 発行ページ埋め込み不可 | Phase 4 でオプション化、未導入時は外部ブラウザ起動にフォールバック |
| ロガー / クラッシュ時の PAT 値漏れ | 重大 | 全ログで PAT パターン (`github_pat_*`) を `[REDACTED]` 置換 |

---

## 9. テスト方針

| 種別 | 対象 | フレームワーク |
|---|---|---|
| 単体 | Core レイヤ (Config Store, WslCli パース, BrokerCommand JSON) | xunit + FluentAssertions |
| 統合 | 既存 .ps1 を実 Runspace で呼んで結果が期待通りか | xunit (Skip on CI; ローカル only) |
| 手動 | UI 全動作 | スクリーンショット付きチェックリスト (Phase 5 で整備) |

CI は当面なし。リポジトリ内 `app/test-checklist.md` で手動回帰。

---

## 10. キックオフ手順 (このプラン承認後の初回コマンド)

```powershell
# 1. ソリューション骨格を作る
mkdir C:\wsl\app
cd C:\wsl\app
dotnet new sln -n WslDevTools

dotnet new wpf -o src/WslDevTools.App -f net10.0
dotnet new classlib -o src/WslDevTools.Core -f net10.0
dotnet new console -o src/WslDevTools.Broker -f net10.0
dotnet new classlib -o src/WslDevTools.Contracts -f net10.0
dotnet new xunit -o tests/WslDevTools.Core.Tests -f net10.0

dotnet sln add src/WslDevTools.App/WslDevTools.App.csproj
dotnet sln add src/WslDevTools.Core/WslDevTools.Core.csproj
dotnet sln add src/WslDevTools.Broker/WslDevTools.Broker.csproj
dotnet sln add src/WslDevTools.Contracts/WslDevTools.Contracts.csproj
dotnet sln add tests/WslDevTools.Core.Tests/WslDevTools.Core.Tests.csproj

dotnet add src/WslDevTools.App reference src/WslDevTools.Core src/WslDevTools.Contracts
dotnet add src/WslDevTools.Core reference src/WslDevTools.Contracts
dotnet add src/WslDevTools.Broker reference src/WslDevTools.Contracts
dotnet add tests/WslDevTools.Core.Tests reference src/WslDevTools.Core

# 2. 主要 NuGet
dotnet add src/WslDevTools.App package CommunityToolkit.Mvvm
dotnet add src/WslDevTools.App package WPF-UI                            # lepoco/wpfui
dotnet add src/WslDevTools.App package WPF-UI.Tray                       # NotifyIcon
dotnet add src/WslDevTools.App package Microsoft.Extensions.Hosting
dotnet add src/WslDevTools.App package Microsoft.Toolkit.Uwp.Notifications
dotnet add src/WslDevTools.Core package Microsoft.PowerShell.SDK
dotnet add src/WslDevTools.Core package Microsoft.Extensions.Logging
dotnet add src/WslDevTools.Core package Serilog.Extensions.Logging
dotnet add src/WslDevTools.Core package Serilog.Sinks.File

# 3. ビルド確認
dotnet build

# 4. インストーラー (Phase 5)
#    Inno Setup 6 を choco / winget で入れる
winget install JRSoftware.InnoSetup
#    installer/WslDevTools.iss (script は Phase 5 で整備)
ISCC.exe installer/WslDevTools.iss
```

---

## 11. 決定事項 (2026-05-06)

| # | 論点 | 決定 |
|---|---|---|
| 1 | デザイン言語 | **`lepoco/wpfui`** (9.3k★、2026-05 リリース継続。ModernWpf は 2022 で停滞のため不採用) |
| 2 | インストール先 | **`%LOCALAPPDATA%\WslDevTools\`** (per-user、UAC 不要) |
| 3 | スタートアップ自動起動 | **インストール時に有効** (`HKCU\...\Run` に登録)。**ユーザがタスクマネージャー [スタートアップ アプリ] タブで OFF にできる** (Windows が `StartupApproved` キーで管理) |
| 4 | portproxy 自動同期 | **初期 OFF**。各画面 (Distros / Ports / Logs) に **Sync ボタン** を配置、ユーザが明示的に押す |
| 5 | パッケージ化 | **インストーラー Inno Setup 6 で Phase 5 に作成**。MSIX / chocolatey / winget 公開は後続検討 |
| 6 | .NET ランタイム | **.NET 10 LTS** (.NET 9 は STS で 2026-11 EOL、.NET 10 は 2028-11 まで LTS) |

---

## 12. インストーラー設計 (Inno Setup)

### 12-1. 基本方針

- **per-user install** (`%LOCALAPPDATA%\WslDevTools\` 配下、UAC 不要)
- **2 EXE 配置**: `WslDevTools.exe` (本体) と `WslDevTools.Broker.exe` (`requireAdministrator` manifest 同梱、初回 admin 操作時にユーザの選択で UAC)
- **PowerShell スクリプト同梱なし**: 既存 `C:\wsl\scripts\` のスクリプトを参照する設計のため、scripts ディレクトリは別管理
- **アンインストール対応**: `HKCU\...\Run` のスタートアップエントリ削除、ログディレクトリ削除確認、Broker プロセス停止

### 12-2. Inno Setup スクリプト骨子 (`installer/WslDevTools.iss`)

```iss
[Setup]
AppName=WSL Dev Tools
AppVersion={#GetVersionNumbersString("..\src\WslDevTools.App\bin\Release\net10.0\WslDevTools.App.dll")}
PrivilegesRequired=lowest
DefaultDirName={localappdata}\WslDevTools
DefaultGroupName=WSL Dev Tools
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=WslDevTools-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64
SetupIconFile=..\src\WslDevTools.App\Resources\app.ico

[Files]
Source: "..\src\WslDevTools.App\bin\Release\net10.0\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
Source: "..\src\WslDevTools.Broker\bin\Release\net10.0\publish\*"; DestDir: "{app}\broker"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userdesktop}\WSL Dev Tools"; Filename: "{app}\WslDevTools.exe"; Tasks: desktopicon
Name: "{userprograms}\WSL Dev Tools"; Filename: "{app}\WslDevTools.exe"

[Tasks]
Name: "desktopicon"; Description: "デスクトップにショートカットを作成"; Flags: unchecked
Name: "autostart"; Description: "Windows サインイン時に自動起動 (タスクマネージャーから無効化可能)"; Flags: checkedonce

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; \
    ValueType: string; ValueName: "WslDevTools"; \
    ValueData: """{app}\WslDevTools.exe"" --tray"; \
    Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\WslDevTools.exe"; Description: "WSL Dev Tools を起動"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM WslDevTools.exe /F"; Flags: runhidden; RunOnceId: "killApp"
Filename: "taskkill.exe"; Parameters: "/IM WslDevTools.Broker.exe /F"; Flags: runhidden; RunOnceId: "killBroker"
```

### 12-3. publish 設定 (csproj)

```xml
<PropertyGroup>
  <PublishSingleFile>true</PublishSingleFile>
  <SelfContained>true</SelfContained>
  <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
  <PublishReadyToRun>true</PublishReadyToRun>
</PropertyGroup>
```

self-contained で .NET 10 ランタイム同梱 (~70MB)。Authenticode 署名は別途。

---

## 13. 自動起動 + Sync ボタン設計

### 13-1. スタートアップ動作

- インストール時に `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\WslDevTools = "<path> --tray"` を登録
- `--tray` フラグ付き起動: MainWindow を表示せず、トレイアイコンだけ表示して常駐
- ユーザがタスクマネージャー → [スタートアップ アプリ] タブで「無効」にすると、Windows が `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run` に無効化フラグを書く。アプリ側は値の有無を変更しない (Windows の管理に任せる)
- 設定画面に「スタートアップ起動: 有効/無効」を表示 (read-only ステータスとして)。トグル操作はタスクマネージャーへ誘導するリンクを提供

### 13-2. Sync ボタン配置

各画面に文脈別の Sync ボタン:

| 画面 | ボタン | 動作 |
|---|---|---|
| Distros View | "Refresh distros" | `wsl --list --running` 再取得 (admin 不要) |
| Ports View | "Sync portproxy" (orange アクセント) | Broker 経由で `Sync-WslPortForwards.ps1` 実行 (UAC 1 回) |
| GitHub Auth View | "Refresh PAT status" | `Show-DistroGitHub.ps1` 再実行 |
| トレイメニュー | "Sync portproxy now" | 上と同じ Broker 呼び出し |

- Sync 実行時は ProgressRing 表示、完了/失敗はトーストで通知
- Broker 呼び出しが必要な操作は **ボタンに楯マーク** (Win11 admin shield アイコン) を付けて視覚的に区別
- 一度 Broker が常駐していれば 2 回目以降の Sync は UAC 不要
