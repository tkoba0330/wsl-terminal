# Phase 7 動作確認チェックリスト

`acff68f Phase 7` の動作確認項目。distro 内 / ホスト PowerShell / GUI の 3 系統を順に確認する。

凡例: `[ ]` 未確認 / `[x]` OK / `[!]` NG (要修正)

---

## A. distro 内 — `wsldev-port` の新機能

`wsl -d saisan -u dev` などで対象 distro に入り、ホームディレクトリで実行する。

### A-1. `--help` (詳細日本語化)

- [ ] `wsldev-port --help` で 60 行程度の日本語 help が stdout に出る
- [ ] `wsldev-port -h` でも同じ内容が出る
- [ ] help に **書式 / 引数 / オプション / 出力 / 終了コード / 例 / 注意 / 仕組み / 関連** の各セクションが揃っている
- [ ] 例セクションに `--env-key VITE_PORT vite 5173` の 1 行運用が載っている
- [ ] 引数なしで実行すると `Usage:` と `詳しくは: wsldev-port --help` が **stderr** に出て exit 2
- [ ] 引数が 1 個や 3 個だと `引数の数が不正です` が stderr に出て exit 2
- [ ] 未知オプション `--foo` を渡すと `未知のオプション '--foo'` が stderr に出て exit 2

### A-2. `--env-key` (ports.env idempotent 更新)

事前に `rm -f ~/.config/wsldev/ports.env` で初期化推奨。

- [ ] `wsldev-port --env-key VITE_PORT vite 5173` → stdout に `5173`
- [ ] `cat ~/.config/wsldev/ports.env` で `VITE_PORT=5173` だけが見える
- [ ] `wsldev-port --env-key API_PORT api 8000` → stdout に `8000`
- [ ] `cat ~/.config/wsldev/ports.env` で `VITE_PORT=5173` と `API_PORT=8000` の 2 行
- [ ] `wsldev-port --env-key VITE_PORT vite 5173` (同じ呼出) → stdout `5173`、`ports.env` の行数も値も不変
- [ ] `wsldev-port --env-key=DB_PORT db 5432` (= 形式) も動く
- [ ] `wsldev-port --env-key 1BAD vite 5173` で KEY が数字始まりだと `環境変数名として不正` で exit 2
- [ ] `ls -la ~/.config/wsldev/` に `ports.env.lock` が残っている (flock 用、空ファイル)

### A-3. `.bashrc` auto-source ブロック (新 shell)

- [ ] `grep -A8 "BEGIN WslDevTools" ~/.bashrc` でマーカーで囲まれたブロックが表示される
- [ ] **新しい terminal タブ / Windows Terminal で `wsl -d saisan` を開き直す**
- [ ] 新 shell で `echo $VITE_PORT` が `5173` を出す (= auto-source が効いた)
- [ ] 新 shell で `echo $API_PORT` が `8000` を出す

### A-4. wsldev-port の再呼出 (lastAccessedAt 更新の挙動)

- [ ] `wsldev-port vite 5173` を実行 → 同じ値 `5173` (idempotent)
- [ ] ホスト側 `Show-PortAllocations.ps1` で `LastAccessed` が更新されている

---

## B. ホスト PowerShell — 新パラメータ

`C:\wsl\scripts\` 配下、一般権限で実行。

### B-1. `Show-PortAllocations.ps1 -Distro`

- [ ] `.\Show-PortAllocations.ps1` で全 distro が表形式で出る
- [ ] `.\Show-PortAllocations.ps1 -Distro saisan` で saisan の行のみ表示
- [ ] `.\Show-PortAllocations.ps1 -Distro nonexistent` で `nonexistent: 払い出し履歴なし` が出る
- [ ] テーブル列に `Preferred` / `Actual` / `Shifted (*)` / `FirstAllocated` / `LastAccessed` がある

### B-2. `Release-Ports.ps1 -Purpose` (個別削除)

事前に distro 内で `wsldev-port __probe__ 65000` を実行してゴミエントリを作る。

- [ ] `.\Release-Ports.ps1 -Distro saisan -Purpose __probe__` で
      `Released allocation 'saisan/__probe__'.` が出る
- [ ] `.\Show-PortAllocations.ps1 -Distro saisan` で `__probe__` 行が消えている
- [ ] 他 purpose (`vite`, `api` 等) は残っている
- [ ] 存在しない purpose を指定すると `no entry for 'saisan/nonex' - nothing to release` warning、exit 0
- [ ] `-WhatIf` を付けると実際の削除をしない (dry-run)

### B-3. `Release-Ports.ps1` の従来動作 (regression)

- [ ] `-Purpose` 未指定 (`.\Release-Ports.ps1 -Distro saisan -WhatIf`) は distro 全削除の挙動
- [ ] saisan のエントリを全部消す → `Show-PortAllocations.ps1` で saisan 自体が消える
- [ ] (本確認後は `wsldev-port` を呼んで restore)

### B-4. `Repair-DistroPortTooling.ps1` (idempotent 再実行)

- [ ] `.\Repair-DistroPortTooling.ps1` を 2 回連続で実行しても両方 `verify: OK`
- [ ] 2 回目は `bashrc: already has WslDevTools block - skipped` が出て **行を追記しない**
- [ ] `wsl.exe -d saisan -u dev -- bash -c 'wc -l ~/.bashrc'` で `.bashrc` の行数が 2 回目以降変わらない
- [ ] `.\Repair-DistroPortTooling.ps1 -Distro dev-N-AppStore` で 1 distro のみ対象に絞れる

---

## C. WslDevTools.App (GUI)

### C-1. 起動 / Ports パネル

- [ ] アプリが起動してメインウィンドウが見える
- [ ] 左ナビの **Ports** を選択 → Ports ページが表示
- [ ] `Refresh` ボタンで `.port-allocations.json` を再読込
- [ ] 各 distro が Expander として展開可
- [ ] 展開すると `Purpose` / `Port` / `URL プレビュー` / `Open` 列の DataGrid

### C-2. Ports パネルの値 (Phase 6 から維持)

- [ ] `Purpose` に `vite`, `api` 等が表示
- [ ] `Port` 列で `5174 (preferred 5173)` のように **シフト時** に preferred 付きで表示
- [ ] シフト行 (`IsShifted=True`) の `Port` 列が **オレンジ系** で着色されている
- [ ] Expander ヘッダに **TotalCountText** (`N 件` 等) と **LastAccessedDisplay** (`updated 5m ago` 等)
- [ ] running distro バッジ / IP が更新されて表示される

### C-3. Open ボタン (Phase 6)

- [ ] `IP で開く` ボタンを押す → 既定ブラウザで `http://<distroIP>:<actualPort>` が開く
- [ ] `ホスト名で開く` ボタンを押す → `http://<distroName>:<actualPort>` が開く (Sync hosts 後)
- [ ] サービスが立っていなくてもボタンは押せる (URL が遷移しても "接続失敗" は OS の挙動でよい)

### C-4. Sync hosts (Phase 6)

- [ ] `Sync hosts` ボタン押下で管理者プロンプト → 承認
- [ ] Windows `C:\Windows\System32\drivers\etc\hosts` に `=== BEGIN WslDevTools ===` ブロックが書かれる
- [ ] running distro の IPv4 が `<ip>\t<distroName>` で並ぶ
- [ ] StatusMessage 領域 (画面下部) に Added/Updated/Removed のサマリが出る

---

## D. ドキュメント / skill (目視確認)

### D-1. `wsl-ports.skill.md`

- [ ] distro 内 `cat ~/.claude/skills/wsl-ports.md` で最新版が見える (`--env-key` が セクション 1)
- [ ] セクション 5 が `bulk 生成パターン` で `cat > ports.env <<EOF` 例
- [ ] frontmatter `description` に `--env-key` の言及がある

### D-2. `docs/port-allocation.md`

- [ ] Section 8 のシーケンス図に `Init->>D: ~/.bashrc に ports.env auto-source ブロック追記` がある
- [ ] Section 8 で `wsldev-port --env-key VITE_PORT vite 5173` のパターンが使われている
- [ ] Section 11 cheat sheet に
      `Release-Ports.ps1 -Distro saisan -Purpose __probe__` と
      `Show-PortAllocations.ps1 -Distro saisan` の行がある
- [ ] Section 12 FAQ に `wsldev-port --env-key` の中身説明が追加されている

---

## E. 既存挙動の regression

- [ ] `wsldev-port vite 5173` (`--env-key` なし、従来呼出) は今まで通り `5173` を返す
- [ ] 既存 distro `dev-N-AppStore` / `worepoNET10` に入って `wsldev-port --help` が出る
- [ ] 各 distro の `~/.claude/skills/wsl-ports.md` も最新版に上書きされている
- [ ] `Show-PortAllocations.ps1` (引数なし) の表示は Phase 6 と同等

---

## NG が出たときの対応

- A-x が NG: distro 内の `wsldev-port` が古い可能性 → ホストで `Repair-DistroPortTooling.ps1 -Distro <name>` で再配置
- B-x が NG: BOM が抜けた可能性 → CLAUDE.md の BOM 付与スニペットで確認
- C-x が NG: アプリのビルド済 dll が古い可能性 → `dotnet build` を実行
- 全般: `git log -1 --stat` で対象 commit (`acff68f`) が現 HEAD であることを確認
