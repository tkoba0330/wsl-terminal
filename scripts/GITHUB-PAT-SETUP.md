# GitHub PAT (Fine-grained) 発行 〜 distro 認証 手順書

distro ごとに専用の Fine-grained Personal Access Token (以下 PAT) を発行し、当該 distro 内 `gh` CLI に登録するまでの公式手順。

- **契約**: `C:\wsl\scripts\github.config.psd1` に「distro → 対象リポジトリ・期待権限・有効期間」を宣言。
- **実績**: `C:\wsl\scripts\.gh-tokens.state.json` に発行日・期限を Setup スクリプトが記録。
- **トークン値**: 各 distro 内 `~/.config/gh/hosts.yml` のみに保存 (Windows 側には残さない)。

---

## 全体フロー

```
[GUI で発行] -> [Setup-DistroGitHub.ps1 で登録] -> [自動検証] -> [state.json 記録]
```

| Step | 場所 | 手段 |
|------|-----|------|
| 1. 契約確認 | Windows | `Show-DistroGitHub.ps1` で対象 distro の期待権限を確認 |
| 2. PAT 発行 | GitHub.com (ブラウザ) | 後述 GUI 手順 |
| 3. distro 登録 | Windows PowerShell | `Setup-DistroGitHub.ps1 -Distro <name>` で対話登録 |
| 4. 動作確認 | Windows or distro | `gh auth status` / `gh repo view` |

---

## Step 1. 契約確認 (作業前に必須)

```powershell
cd C:\wsl\scripts
.\Show-DistroGitHub.ps1
```

対象 distro の出力を読み、**Repos / Permissions / Expiration** を控える。これがそのまま GUI で設定する内容になる。

例 (dev-N-AppStore):

```
[dev-N-AppStore] N-AppStore のクリーン開発環境用 PAT
  契約:
    repo  : tp-tkobayashi/N-AppStore
    perm  : Contents       = Read and write
    perm  : Issues         = Read and write
    perm  : Metadata       = Read-only
    perm  : PullRequests   = Read and write
    days  : 90
```

---

## Step 2. GitHub GUI で PAT を発行

### 2-1. 発行ページを開く

ブラウザで:

```
https://github.com/settings/personal-access-tokens/new
```

(GitHub Settings → Developer settings → Personal access tokens → **Fine-grained tokens** → "Generate new token")

### 2-2. 基本情報

| 項目 | 設定値 |
|---|---|
| **Token name** | `wsl-<distro名>` (例: `wsl-dev-N-AppStore`) |
| **Resource owner** | 自アカウント (個人 repo の場合) / 該当 organization |
| **Expiration** | "Custom..." を選択し、`Show-DistroGitHub.ps1` の `days` と一致する日数 |
| **Description** | `Show-DistroGitHub.ps1` の `Description` をコピペ |

### 2-3. Repository access

1. `Only select repositories` をクリック
2. ドロップダウンを開き、`Show-DistroGitHub.ps1` の `repo` 行を**全て**選択
   - 例: `tp-tkobayashi/N-AppStore` を検索ボックスで絞って選択

> **重要**: `All repositories` や `Public Repositories` は選ばない (権限を限定する目的が崩れる)。

### 2-4. Repository permissions (核心部分)

`Repository permissions` セクションを展開し、**ブラウザの検索 (Ctrl+F)** で以下のキーワードを順に探して設定する。各項目の右側にあるドロップダウンで値を選ぶ。

| 検索キーワード | 設定値 | 用途 |
|---|---|---|
| `Contents` | **Read and write** | git push / pull / branch 作成 |
| `Issues` | **Read and write** | Issue 作成・編集・コメント |
| `Pull requests` | **Read and write** | PR 作成・編集・コメント |
| `Metadata` | **Read-only** | 自動付与 (上記 3 つを設定すると下部に表示される) |

> `Metadata` はユーザが手動で `Read-only` を選ばなくても、他の Repository permissions を設定すると自動的に有効になる。表示が出ているのを確認するだけで OK。

#### 設定しない (= No access のままにする) 項目

`Show-DistroGitHub.ps1` の `perm` 行に出てこない権限は **`No access` のまま** にすること。具体的には以下に**手を出さない**:

- `Actions` (CI/CD ワークフロー操作)
- `Administration` (リポジトリ削除・設定変更)
- `Codespaces`, `Deployments`, `Environments`, `Pages`, `Secrets`, `Variables`, `Webhooks`, `Workflows` 等

### 2-5. Account permissions

**全項目 No access のまま**。アカウント全体への操作権限は不要。

### 2-6. Generate

1. ページ最下部 `Generate token` をクリック
2. 表示される `github_pat_xxxxxxxxxxxxxxxxxxxxxxxxxxx` を**クリップボードにコピー**
3. **この画面を閉じるとトークン値は二度と取得できない**。Step 3 が完了するまでブラウザは開いたままにする

---

## Step 3. distro へ登録

```powershell
cd C:\wsl\scripts
.\Setup-DistroGitHub.ps1 -Distro dev-N-AppStore
```

スクリプトが対話で動く:

1. **契約の再表示** — Step 2 で設定したはずの権限を画面に再掲。GUI 側と一致しているか目視確認。
2. **PAT 入力プロンプト** — `Fine-grained PAT を貼り付けて Enter (画面には表示されません)` と表示されたらクリップボードからペースト → Enter。画面には何も表示されない (SecureString)。
3. **`gh auth login --with-token` を distro 内で実行** — 成功すれば `Logged in as <ユーザ名>` が出る。
4. **`gh auth status`** — 認証情報の確認出力。
5. **リポジトリアクセス検証** — 契約に書かれた各 repo に対し `gh repo view` を実行。`OK` が出れば repository access が正しい。`NG` の場合は GUI で repository access を見直す。
6. **`.gh-tokens.state.json` を更新** — `issuedOn` / `expiresOn` を記録。

---

## Step 4. 動作確認

distro に入って:

```bash
wsl -d dev-N-AppStore

# 認証
gh auth status

# リポジトリ操作 (試し読み)
gh repo view tp-tkobayashi/N-AppStore
gh issue list --repo tp-tkobayashi/N-AppStore --limit 3

# clone
git clone https://github.com/tp-tkobayashi/N-AppStore.git
```

`git clone` 時にユーザ名・パスワードを聞かれない (PAT が credential helper に保存される) のが正常。

---

## トラブルシューティング

| 症状 | 原因 | 対処 |
|---|---|---|
| `gh auth login` で `HTTP 401` | PAT が無効 / repository access に対象 repo が含まれていない | GUI で PAT の repository access を確認 |
| `gh repo view` が `Resource not accessible by personal access token` | Metadata 権限が無い、または対象 repo が許可されていない | GUI で Metadata=Read-only と repository access を確認 |
| `gh issue list` で 403 | Issues 権限が `No access` | GUI で Issues=Read and write に変更 |
| Setup 中に `fine-grained PAT は 'github_pat_' で始まります` 警告 | Classic PAT (ghp_...) を貼った | GUI の URL が `personal-access-tokens` (Fine-grained 側) になっているか確認して再発行 |
| state.json に書かれない | スクリプトの最後でエラー終了している | スクリプト出力末尾のエラーを修正 |

---

## ローテーション (期限更新)

`Show-DistroGitHub.ps1` の `expires` が **残 14 日**を切ると黄色、**期限切れ**で赤字になる。

1. Step 2 から再実施 (新しい PAT を発行)
2. GitHub の `Settings → Developer settings → Personal access tokens → Fine-grained tokens` で**旧トークンを Revoke**
3. Step 3 を再実行 (`Setup-DistroGitHub.ps1`)、state.json が上書き更新される

---

## merge 禁止の補強 (リポジトリ側設定)

PAT の権限だけでは merge を禁止できない (`Pull requests: Write` だけでなく `Contents: Write` を持つトークンは merge 可能)。リポジトリ側で **Branch protection** を有効化することで補強する:

1. GitHub の対象 repo → `Settings` → `Branches`
2. `Add classic branch protection rule` で対象 branch (例: `main`) を保護:
   - `Require a pull request before merging` ✅
   - `Require approvals` (1 以上) ✅
   - `Do not allow bypassing the above settings` ✅
3. これで PAT が `Contents: Write` を持っていても、保護 branch への直 push / 自己 merge が拒否される
