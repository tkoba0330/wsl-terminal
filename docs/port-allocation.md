# ポート払い出しシステム — 図解ドキュメント

WSL Dev Tools の中核機構の一つ「ポート払い出し」(`wsldev-port` + `Allocate-Port.ps1` + `.port-allocations.json`) の動作を、図で分解して説明する。

> 参考: Claude Code 用の skill ドキュメント (使い方そのもの) は各 distro の `~/.claude/skills/wsl-ports.md` に置かれる。本ドキュメントは **設計と動作の理解** のためのリファレンス。

---

## 1. なぜ必要か — WSL2 NAT の制約

WSL2 の **既定の `networkingMode=NAT`** では、登録された全 distro が **1 つの Hyper-V utility VM の中** で動き、**同じ network namespace を共有** する。`mirrored` や `bridged` モードに変えても「VM が 1 つ、netns が 1 つ」という構造は変わらない。

```mermaid
flowchart LR
    subgraph win[Windows host]
        direction TB
        winNet[Windows network stack]
    end

    subgraph vm[WSL2 utility VM]
        direction TB
        eth0["eth0 (NAT subnet 172.x.x.x)<br/>※ 全 distro 共有"]
        subgraph distros[共有 network namespace]
            direction LR
            saisan[saisan]
            nstore["dev-N-AppStore"]
            net10[worepoNET10]
        end
        distros --> eth0
    end

    winNet -->|portproxy / 直接 IP| eth0
```

このため、**2 つの distro が同じポートを bind しようとすると後勝ちで失敗する**:

```mermaid
sequenceDiagram
    autonumber
    participant S as saisan
    participant K as kernel (netns)
    participant N as dev-N-AppStore

    S->>K: bind 0.0.0.0:5173 (vite)
    K-->>S: ✅ ok
    Note over K: 5173 を saisan が確保

    N->>K: bind 0.0.0.0:5173 (vite)
    K-->>N: ❌ EADDRINUSE
    Note over N: 起動失敗
```

複数の distro で開発したい場合、**ポートを distro 横断でユニークに割り振る** 必要がある。これを手動でやらせるとミスるので、**ホスト側に集中管理** させる仕組みを入れる。

---

## 2. 解決策の全体像

`distro` から Windows ホストの PowerShell スクリプト `Allocate-Port.ps1` に「希望ポートを使いたい」と問い合わせ、**衝突回避済みの実ポート** を返してもらう。状態は **1 つの JSON ファイル** `C:\wsl\scripts\.port-allocations.json` に集約。

```mermaid
flowchart LR
    subgraph distro["distro (例: saisan)"]
        app["dev サーバ<br/>(vite / uvicorn 等)"]
        envFile["~/.config/wsldev/ports.env"]
        wp["wsldev-port<br/>(bash wrapper)"]
    end

    subgraph host[Windows host]
        ps["Allocate-Port.ps1<br/>(集中管理ロジック)"]
        json["scripts/.port-allocations.json<br/>(状態ストア)"]
        gui[WslDevTools.App<br/>Ports パネル]
    end

    app -->|実ポートを参照| envFile
    envFile -.->|セットアップ時に書き出し| wp
    wp -->|powershell.exe interop| ps
    ps <-->|read / write + lock| json
    gui -.->|read-only| json
```

各層の役割:

| 層 | 役割 |
|---|---|
| **`Allocate-Port.ps1`** (host) | 衝突検出 + idempotent な払い出し + 状態書き換え |
| **`.port-allocations.json`** (host) | distro × purpose × actual port の集中管理ストア |
| **`wsldev-port`** (distro) | bash 用の薄い wrapper。`powershell.exe` interop 経由で host 側を呼ぶ |
| **`~/.config/wsldev/ports.env`** (distro) | 払い出し結果のキャッシュ。compose / .env / vite.config から source |
| **WslDevTools.App** Ports パネル (host GUI) | `.port-allocations.json` を読み出して表示。書き込みはしない |

---

## 3. 払い出しシーケンス (1 回目)

`saisan` が初めて vite 用の :5173 を要求する例。

```mermaid
sequenceDiagram
    autonumber
    participant Dev as developer<br/>(saisan 内 bash)
    participant Wp as wsldev-port<br/>(bash)
    participant PS as powershell.exe<br/>(WSL interop)
    participant Alloc as Allocate-Port.ps1
    participant J as .port-allocations.json

    Dev->>Wp: wsldev-port vite 5173
    Wp->>PS: powershell.exe -File Allocate-Port.ps1<br/>-Distro saisan -Purpose vite -Preferred 5173
    PS->>Alloc: 起動

    Alloc->>J: lock 取得 (.port-allocations.json.lock)
    Alloc->>J: 既存状態を読込
    Note over Alloc: state.allocations.saisan.vite が無い<br/>= 新規払い出し

    Alloc->>Alloc: used = {} (空)<br/>preferred=5173 → 衝突無し
    Alloc->>J: state.allocations.saisan.vite = {<br/>  preferred: 5173, actual: 5173,<br/>  firstAllocatedAt: now,<br/>  lastAccessedAt: now<br/>}
    Alloc->>J: lock 解放
    Alloc-->>PS: stdout: "5173"
    PS-->>Wp: stdout: "5173\r\n"
    Wp->>Wp: tr -d '\r', BOM 除去, 数値検証
    Wp-->>Dev: 5173
```

---

## 4. 衝突回避ロジック

別 distro が既に同じポートを使っているとき、`+1, +2, …` と線形に空きを探す。

```mermaid
flowchart TD
    Start([wsldev-port vite 5173]) --> CheckSelf{同じ distro+purpose<br/>のエントリが既にある?}
    CheckSelf -- yes --> TouchOnly[lastAccessedAt を更新<br/>actual はそのまま]
    TouchOnly --> Return1[戻り値: 既存 actual]

    CheckSelf -- no --> CollectUsed[全 distro の<br/>actual を集計]
    CollectUsed --> SetOffset[offset = 0]
    SetOffset --> TryCandidate{candidate = preferred + offset<br/><br/>candidate ≤ 65535?}

    TryCandidate -- no --> Fail[throw: No port available]

    TryCandidate -- yes --> Used{他 distro が<br/>candidate を使用中?}
    Used -- yes --> Inc[offset++]
    Inc --> Limit{offset ≤ MaxOffset?}
    Limit -- no --> Fail
    Limit -- yes --> TryCandidate

    Used -- no --> Allocate[state に追加<br/>actual = candidate<br/>firstAllocatedAt = now<br/>lastAccessedAt = now]
    Allocate --> Return2[戻り値: candidate]
```

`MaxOffset` 既定は 100。saisan の :5173 が衝突した場合、最大 :5273 まで探す。

### 具体例: 衝突が起きたとき

```mermaid
sequenceDiagram
    autonumber
    participant S as saisan
    participant N as dev-N-AppStore
    participant J as .port-allocations.json

    Note over J: 初期状態 (空)

    S->>J: vite 5173 要求
    J-->>S: 5173 (空きあり)
    Note over J: { saisan.vite: { preferred: 5173, actual: 5173 } }

    N->>J: vite 5173 要求
    Note over J: 5173 は saisan が使用中<br/>+1 → 5174 空き
    J-->>N: 5174
    Note over J: { saisan.vite: 5173,<br/>  dev-N-AppStore.vite: 5174 }

    N->>J: api 8000 要求
    J-->>N: 8000 (空きあり)
    Note over J: { saisan.vite: 5173,<br/>  dev-N-AppStore.vite: 5174,<br/>  dev-N-AppStore.api: 8000 }

    S->>J: api 8000 要求
    Note over J: 8000 は dev-N-AppStore が使用中<br/>+1 → 8001 空き
    J-->>S: 8001
```

「**先に確保した distro が preferred 通りのポートを取得する**」ルール。普段使う distro を最初に起動 (or wsldev-port を呼ぶ) するのがコツ。

---

## 5. Idempotency — 2 回目以降の呼び出し

同じ `(distro, purpose)` で再要求すると、actual は **絶対に変わらない**。`lastAccessedAt` だけが今の時刻に更新される。

```mermaid
sequenceDiagram
    autonumber
    participant Dev as saisan dev
    participant Alloc as Allocate-Port.ps1
    participant J as .port-allocations.json

    Note over J: state.allocations.saisan.vite = {<br/>  actual: 5173,<br/>  firstAllocatedAt: 2026-05-07T10:00:00,<br/>  lastAccessedAt:   2026-05-07T10:00:00<br/>}

    Dev->>Alloc: wsldev-port vite 5173
    Alloc->>J: 既存エントリ発見<br/>actual=5173 を保持<br/>lastAccessedAt = 2026-05-07T14:30:25 に更新
    J-->>Alloc: ok
    Alloc-->>Dev: 5173
    Note over J: state.allocations.saisan.vite = {<br/>  actual: 5173,<br/>  firstAllocatedAt: 2026-05-07T10:00:00,<br/>  lastAccessedAt:   2026-05-07T14:30:25<br/>}
```

これにより:
- **再起動しても actual は変わらない** (= `.env` を再生成しても差分が出ない)
- **`lastAccessedAt` が heartbeat 代わり**になる (GUI 上で「この distro 最近活動してる?」が分かる)

---

## 6. `.port-allocations.json` のスキーマ

```mermaid
erDiagram
    ROOT ||--o{ DISTRO_BUCKET : "allocations"
    DISTRO_BUCKET ||--o{ ALLOCATION : "purposes"
    ROOT {
        int    version
        string comment
    }
    DISTRO_BUCKET {
        string distroName "key (例: saisan)"
    }
    ALLOCATION {
        string purpose          "key (例: vite, api, db)"
        int    preferred        "希望ポート"
        int    actual           "実際に確保されたポート"
        string firstAllocatedAt "初回確保時刻 (ISO 8601)"
        string lastAccessedAt   "最終 wsldev-port 呼出時刻"
    }
```

実例:
```json
{
  "version": 1,
  "comment": "WSL Dev Tools - port allocations. Auto-managed by Allocate-Port.ps1.",
  "allocations": {
    "saisan": {
      "vite": { "preferred": 5173, "actual": 5173, "firstAllocatedAt": "2026-05-07T10:00:00+09:00", "lastAccessedAt": "2026-05-07T14:30:25+09:00" },
      "api":  { "preferred": 8000, "actual": 8001, "firstAllocatedAt": "2026-05-07T10:01:00+09:00", "lastAccessedAt": "2026-05-07T14:30:26+09:00" },
      "db":   { "preferred": 5432, "actual": 5432, "firstAllocatedAt": "2026-05-07T10:01:30+09:00", "lastAccessedAt": "2026-05-07T14:30:27+09:00" }
    },
    "dev-N-AppStore": {
      "vite": { "preferred": 5173, "actual": 5174, "firstAllocatedAt": "2026-05-07T10:05:00+09:00", "lastAccessedAt": "2026-05-07T13:00:00+09:00" },
      "api":  { "preferred": 8000, "actual": 8000, "firstAllocatedAt": "2026-05-07T10:05:30+09:00", "lastAccessedAt": "2026-05-07T13:00:00+09:00" }
    }
  }
}
```

ファイル位置: `C:\wsl\scripts\.port-allocations.json` (`.gitignore` 対象、マシン依存)。

---

## 7. (Distro, Purpose) の状態遷移

```mermaid
stateDiagram-v2
    [*] --> 未割当
    未割当 --> 割当済 : wsldev-port 初回呼出<br/>(actual 確定 + firstAllocatedAt 記録)
    割当済 --> 割当済 : wsldev-port 再呼出<br/>(lastAccessedAt のみ更新)
    割当済 --> [*] : Release-Ports.ps1<br/>または distro 撤去
```

`割当済` から `actual を変更するパス` は無い。actual 変更したいなら、Release してから新たに allocate する必要がある (= 意図的)。

---

## 8. distro セットアップ + 開発時のフル経路

新規 distro `saisan` を作って、frontend / backend / db を起動するまで。

```mermaid
sequenceDiagram
    autonumber
    actor U as user
    participant New as New-DevDistro.ps1
    participant Init as init-distro.sh
    participant D as saisan (distro)
    participant Alloc as Allocate-Port.ps1
    participant Sync as Sync-WslHostsEntries.ps1
    participant Hosts as Windows hosts file

    U->>New: .\New-DevDistro.ps1 -Name saisan
    New->>D: wsl --import + bootstrap
    New->>Init: init-distro.sh saisan dev
    Init->>D: apt install / docker / node / gh / ...
    Init->>D: /usr/local/bin/wsldev-port を配置
    Init->>D: ~/.claude/skills/wsl-ports.md を配置
    Init->>D: /etc/hosts に '127.0.0.1 saisan' 追記
    Init->>D: ~/.bashrc に ports.env auto-source ブロック追記

    Note over U: ─── 開発開始 ───
    U->>D: wsl -d saisan
    U->>D: wsldev-port --env-key VITE_PORT vite 5173
    D->>Alloc: powershell.exe interop
    Alloc-->>D: 5173 (stdout + ports.env 更新)
    U->>D: wsldev-port --env-key API_PORT api 8000<br/>→ 8000
    U->>D: wsldev-port --env-key DB_PORT  db  5432<br/>→ 5432
    Note over D: ~/.config/wsldev/ports.env に<br/>3 行が idempotent に書き込まれる

    Note over U: ─── ホスト名解決 ───
    U->>Sync: 管理者 PS で実行 (or GUI Sync hosts)
    Sync->>Hosts: '172.24.90.110\tsaisan' を BEGIN/END ブロックに書込

    Note over U: ─── アプリ起動 ───
    U->>D: 新 shell を開く<br/>(~/.bashrc が ports.env を auto-source)<br/>docker compose up
    D->>D: vite を 0.0.0.0:5173 で listen
    D->>D: uvicorn を 0.0.0.0:8000 で listen
    D->>D: postgres を 0.0.0.0:5432 で listen

    Note over U: ─── ブラウザでアクセス ───
    U->>Hosts: http://saisan:5173 を解決
    Hosts-->>U: 172.24.90.110
    U->>D: TCP 172.24.90.110:5173
    D-->>U: HTML / JS bundle
```

**3 つの仕組みが連携している** ことに注意:

1. **ポート払い出し** (この文書の主題) — distro 間衝突を回避
2. **hosts 同期** — distro 名でアクセスできるように Windows 側で名前解決
3. **0.0.0.0 bind** — distro 内のサービスが eth0 経由で外から見えるように

どれか 1 つ欠けても繋がらない。

---

## 9. distro 撤去時のクリーンアップ

```mermaid
sequenceDiagram
    autonumber
    actor U as user
    participant Rm as Remove-DevDistro.ps1
    participant WSL as wsl.exe
    participant Sync as Sync-WslHostsEntries.ps1
    participant Rel as Release-Ports.ps1
    participant Hosts as Windows hosts
    participant J as .port-allocations.json

    U->>Rm: .\Remove-DevDistro.ps1 -Name saisan
    Rm->>WSL: --terminate saisan
    Rm->>WSL: --unregister saisan
    Rm->>Rm: vhdx ディレクトリを削除

    Rm->>Sync: 呼び出し
    Sync->>WSL: -l --running の最新を取得
    Sync->>Hosts: 管理ブロックから saisan エントリを削除

    Rm->>Rel: -Distro saisan
    Rel->>J: state.allocations.saisan を削除
```

これにより `saisan` を再作成したとき、preferred 通りのポートを再度確保できる (古い実績は残らない)。

---

## 10. GUI Ports パネルとの連動

GUI は `.port-allocations.json` を **読込専用** で使う。書き込みは PowerShell (Allocate-Port.ps1 / Release-Ports.ps1) に集約。

```mermaid
flowchart TD
    subgraph distro
        wp[wsldev-port]
    end
    subgraph ps[PowerShell layer]
        alloc[Allocate-Port.ps1]
        rel[Release-Ports.ps1]
    end
    subgraph host[Host file system]
        json["scripts/.port-allocations.json"]
    end
    subgraph gui[WslDevTools.App]
        store[PortAllocationsStore]
        vm[PortsViewModel]
        page[PortsPage.xaml]
    end

    wp -->|interop| alloc
    alloc -->|read+write| json
    rel   -->|read+write| json

    store -->|read-only| json
    store --> vm
    vm --> page

    page -.->|Refresh ボタン| store
```

UI の表示要素:

| 要素 | データソース |
|---|---|
| distro 一覧 (Expander) | `distros.config.psd1` の Distros 順 (config 未登録だが allocation だけ存在する distro は末尾追加) |
| running バッジ / IP | `DistroStatusPoller` (= `wsl -l --running` + `hostname -I`) |
| ポート行 (Purpose / Actual / Preferred) | `.port-allocations.json` の `allocations[distro][purpose]` |
| シフト警告 (黄色 + tooltip) | `Preferred != Actual` の行 |
| 「updated 5m ago」 | distro 内全 purpose の `lastAccessedAt` の最大値 |
| `IP で開く` ボタン URL | `http://<eth0 IP>:<actual>` |
| `ホスト名で開く` ボタン URL | `http://<distro 名>:<actual>` (要 hosts 同期) |

---

## 11. デバッグ / 運用 cheat sheet

| やりたいこと | コマンド |
|---|---|
| 全 distro の払い出し状況を確認 | `C:\wsl\scripts\Show-PortAllocations.ps1` |
| 特定 distro のみ表示 | `C:\wsl\scripts\Show-PortAllocations.ps1 -Distro saisan` |
| 特定 distro のエントリを全部削除 | `C:\wsl\scripts\Release-Ports.ps1 -Distro saisan` |
| (distro, purpose) を個別削除 | `C:\wsl\scripts\Release-Ports.ps1 -Distro saisan -Purpose __probe__` |
| `.port-allocations.json` を直接見る | `notepad C:\wsl\scripts\.port-allocations.json` |
| distro 内での疎通確認 | `wsldev-port __probe__ 65000` (確認後 `Release-Ports.ps1 -Distro <name> -Purpose __probe__` で 1 件だけ消す) |
| `wsldev-port` のオプション確認 | distro 内で `wsldev-port --help` |
| WSL interop が動いているか | distro 内で `powershell.exe -Command 'Write-Output ok'` |
| ポート衝突探索範囲を広げたい | `Allocate-Port.ps1 -MaxOffset 1000` (既定 100) |
| 既存 distro に wsldev-port を後付け | `C:\wsl\scripts\Repair-DistroPortTooling.ps1` (wsldev-port + skill + .bashrc ブロックを再配置) |

---

## 12. よくある質問

**Q. wsldev-port を呼ぶたびに actual が変わる?**
A. 変わらない。同じ `(distro, purpose)` の再要求は **必ず同じ actual** を返す (idempotent)。`lastAccessedAt` だけが更新される。

**Q. `.port-allocations.json` を手で編集して良い?**
A. 編集は可能だが、**JSON フォーマットを壊さない** ように注意。壊れた JSON は `Allocate-Port.ps1` が読み込み失敗 → 例外 throw する。手動編集よりは `Release-Ports.ps1` で個別 distro を消し、`wsldev-port` で再構築する方が安全。

**Q. 別 distro が落ちている時に actual を「巻き戻し」たい (preferred に戻す)?**
A. `Release-Ports.ps1 -Distro <自分>` で自分のエントリを消し、再度 `wsldev-port` を呼ぶと preferred が空きなら preferred で取り直せる。

**Q. ポート番号を覚えるのが大変**
A. `init-distro.sh` (新 distro) または `Repair-DistroPortTooling.ps1` (既存 distro) が `~/.bashrc` に auto-source ブロックを仕込むので、`wsldev-port --env-key VITE_PORT vite 5173` の後に新 shell を開けば `$VITE_PORT` で参照できる。GUI Ports パネルで一覧を確認するのも併用すると分かりやすい。

**Q. `wsldev-port --env-key` の中身は?**
A. `~/.config/wsldev/ports.env` の該当 `KEY=...` 行を idempotent に書き換える (無ければ追記、既存なら値置換)。`awk` で行単位処理 + `flock` で同 distro 内 race 直列化。複数 shell から同時に呼んでも壊れない。
