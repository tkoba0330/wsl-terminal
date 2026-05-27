---
name: wsl-ports
description: WSL distro 間でポートが衝突しないよう Windows ホストに払い出しを依頼する。`wsldev-port --env-key KEY <purpose> <preferred>` で結果を ~/.config/wsldev/ports.env に書き、新 shell で自動 export されるようにする。新しいポートを使う前に必ず参照すること。
---

# WSL Dev Tools — ポート払い出しの使い方

WSL2 NAT モードでは全 distro が同じ network namespace を共有するため、
別 distro と同じポートを bind すると衝突する。新しいポートを使うときは
ホストに「このポートを使いたい」と問い合わせ、衝突回避済みの実ポートを
払い出してもらうのがこのフロー。

## 1. 推奨: `--env-key` で 1 行運用

新しい purpose を使い始めるときは `--env-key` を付けて呼ぶ:

```bash
wsldev-port --env-key VITE_PORT vite 5173
wsldev-port --env-key API_PORT  api  8000
wsldev-port --env-key DB_PORT   db   5432
```

これ 1 回で:

- ホストに `(distro, purpose)` を登録して **実ポート** を払い出し
- `~/.config/wsldev/ports.env` に `VITE_PORT=<実ポート>` 行を idempotent に追記 / 置換
- stdout にも実ポートが出る

`~/.bashrc` には `init-distro.sh` (または `Repair-DistroPortTooling.ps1`) が
auto-source ブロックを仕込んでいるので、**新しい shell を開けば即 `$VITE_PORT` で参照可能**。

同じ `(distro, purpose)` の再要求は **常に同じ実ポート** が返る (idempotent)。

## 2. プロジェクトで参照する

### docker-compose.yml
```yaml
services:
  vite:
    ports: ["0.0.0.0:${VITE_PORT}:${VITE_PORT}"]
  api:
    ports: ["0.0.0.0:${API_PORT}:${API_PORT}"]
```
起動:
```bash
docker compose up    # 新 shell なら .bashrc 経由で env が自動 source される
```

### vite.config.ts
```ts
export default defineConfig({
  server: {
    host: true,                                       // 0.0.0.0 で listen 必須
    port: parseInt(process.env.VITE_PORT || '5173'),
  },
});
```

### FastAPI / uvicorn
```bash
uvicorn app.main:app --host 0.0.0.0 --port "$API_PORT"
```

### Next.js
```bash
next dev -H 0.0.0.0 -p "$VITE_PORT"
```

### .env (フレームワークが直接読むファイル)
プロジェクト直下 `.env` には `${VITE_PORT}` などのプレースホルダではなく
**実ポートをハードコード** するか、`ports.env` を symlink:

```env
VITE_PORT=5174
VITE_API_URL=http://saisan:8001
```

## 3. 守るべきこと

- **すべてのサービスは `0.0.0.0` で listen** (127.0.0.1 限定だと distro 外から届かない)
- **実ポート (払い出し結果)** で bind / expose する。希望値そのままを書かない
- ブラウザ / API 呼び出しは `http://<distro 名>:<実ポート>` (hosts 同期されている前提)
- 新しいポートを使うたびに `wsldev-port --env-key <KEY> <purpose> <preferred>` を呼ぶ

## 4. 状態の確認 / 解放

ホスト側で全 distro の払い出し状況を確認:
```powershell
C:\wsl\scripts\Show-PortAllocations.ps1                   # 全 distro
C:\wsl\scripts\Show-PortAllocations.ps1 -Distro saisan    # 特定 distro のみ
```

個別 (distro, purpose) を解放:
```powershell
C:\wsl\scripts\Release-Ports.ps1 -Distro saisan -Purpose __probe__
```

distro 撤去時は WslDevTools.App が自動で解放するが、手動で全消ししたい場合:
```powershell
C:\wsl\scripts\Release-Ports.ps1 -Distro saisan
```

集中管理ファイル: `C:\wsl\scripts\.port-allocations.json` (.gitignore 対象、機微情報なし)。

## 5. bulk 生成パターン (補助)

複数 purpose を一気に書き換えたい場合 (例: スクリプトでセットアップ自動化):

```bash
mkdir -p ~/.config/wsldev
cat > ~/.config/wsldev/ports.env <<EOF
VITE_PORT=$(wsldev-port vite 5173)
API_PORT=$(wsldev-port api  8000)
DB_PORT=$(wsldev-port  db   5432)
EOF
```

ただし通常運用では `--env-key` の方が安全 (既存行を壊さず idempotent)。
bulk 版は `ports.env` を **完全に上書き** するので、手で追加した行は消える。

## 6. wsldev-port のヘルプ

詳細は:
```bash
wsldev-port --help
```
