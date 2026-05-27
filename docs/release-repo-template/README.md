# WSL Dev Tools — Release Build

このリポジトリは [wsl (source)](https://github.com/tp-tkobayashi/wsl) からビルドされた
WSL Dev Tools の **配布用バイナリ** を保管しています。
ソースの修正・ビルドは元 repo 側で行います。

## クイックスタート

### 1. 任意のパスに git clone

```powershell
# 例: C:\wsl-tools\ にチェックアウトする場合
git clone <release-repo-url> C:\wsl-tools
cd C:\wsl-tools
```

> `git clone` で取得したファイルには Mark-of-the-Web (`Zone.Identifier`) が付かないため、
> SmartScreen / 多くの社内 AV による「発行元不明」警告を回避できます。
> 一方、ブラウザから .zip をダウンロードして解凍した場合は警告が出る可能性があります。

### 2. アプリ起動

```powershell
.\App\WslDevTools.App.exe
```

初回起動時にタスクトレイにアイコンが表示されます。

self-contained build なので **.NET runtime のインストールは不要** です。

### 3. 設定 (初回)

メインウィンドウ右下の Settings から:

- **WSL Root Directory** — distro の vhdx 格納先。既定 `C:\wsl`。
  使い慣れたパス (空きディスク容量がある場所) に変更してください。
- **Scripts Directory** — このリポジトリの `scripts\` の絶対パス。
  通常は **空のままで OK**: アプリが `App\` の親から自動検出します。

### 4. 新しい distro を作る

メインウィンドウの Distros パネル → **Create distro** ボタン:

- Name (例: `myapp-dev`)
- TargetSystem (= 開発対象のシステム名)
- Purpose (= 何のための環境か)
- Repository (任意、Git URL)

→ Create を押すと数分で Ubuntu 24.04 minimal + Docker CE + Node.js LTS +
Claude Code + GitHub CLI が入った distro が作られます。

### 5. distro でポートを使う

distro に入り、ポートを払い出す:

```bash
wsl -d myapp-dev
# 新しい shell の中で:
wsldev-port --env-key VITE_PORT vite 5173
wsldev-port --env-key API_PORT  api  8000
```

`~/.bashrc` の auto-source ブロックが `~/.config/wsldev/ports.env` を毎回読み込むので、
新しい shell では `$VITE_PORT` / `$API_PORT` が自動で export されます。

`http://myapp-dev:5173` のように **distro 名でブラウザから直接アクセス可能** です
(初回のみ Ports パネルから「Sync hosts」を実行して Windows hosts に entry 追加が必要)。

## トラブルシューティング

| 症状 | 対処 |
|---|---|
| アプリが起動しない (.NET runtime エラー) | self-contained build なので runtime は不要。再 clone を試す。 |
| `wsldev-port: command not found` | distro 内で `Repair-DistroPortTooling.ps1` を実行 (Distros パネルの Repair ボタンでも可) |
| ブラウザから `http://<distro>` が引けない | Ports パネル → Sync hosts (管理者プロンプト承認が必要) |
| アプリで設定変更を保存しても反映されない | `%LOCALAPPDATA%\WslDevTools\settings.json` を直接編集してアプリ再起動 |
| Distros 一覧に出ない distro がある | Refresh ボタン / WSL 側で `wsl -l -v` で登録状況を確認 |

## 更新方法

新しい release が push されたら:

```powershell
cd C:\wsl-tools
git pull
# アプリが起動中なら一度終了してから再起動
```

## 既知の制限事項

- **Windows 10/11 x64 専用** (`win-x64` self-contained build)
- **管理者権限**: Sync hosts (hosts ファイル書込) と `Remove distro` (Remove-DevDistro.ps1)
  でだけ UAC プロンプトが出ます。それ以外はすべて非 admin で動作します。
- **`.wslconfig`**: `networkingMode=NAT` を前提に設計されています (既定値)。
  `mirrored` は未検証。

## ドキュメント

- `docs\port-allocation.md` — 動的ポート払い出しの設計 (Mermaid 図解)
- `docs\verify-phase7.md` — リリース時の動作確認チェックリスト

## ライセンス / 配布範囲

このリポジトリは **社内利用のみ** を想定しています。外部配布は禁止です。
不具合・要望は元 source repo の issue に投げてください。
