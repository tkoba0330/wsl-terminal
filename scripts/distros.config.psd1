# ============================================================================
# WSL 開発用ディストロ 設定 (Single Source of Truth)
# ----------------------------------------------------------------------------
# 役割:
#   このファイルは「どの distro が、何の目的で存在するか」を記録するマスター
#   ファイル。Phase 5 から: ポート公開は Windows hosts ファイルに
#   <distro 名> -> <eth0 IPv4> をマッピングする方式に切り替えた (旧:
#   netsh portproxy)。各 distro は eth0 IP で直接到達可能なので、ホスト側で
#   は <distro 名> 名前解決のみ行えば良い。
#   Phase 6+ から: ポートの「払い出し」は wsldev-port + .port-allocations.json
#   で動的に行うため、ここではポート定義を持たない。
#
# 編集ルール (必須):
#   1. 新規 distro を追加する際は、必ず以下のヘッダーコメントを書く:
#        - 対象システム  : <システム名>
#        - 主な用途      : <何をする環境か>
#        - 関連リポジトリ: <Git URL or path> (任意)
#   2. 構造化フィールド `Name` / `TargetSystem` / `Purpose` は必須。
#      `New-DevDistro.ps1` / `Sync-WslHostsEntries.ps1` 等が起動時に検証し、
#      未記入なら処理を中止する。`Repository` は任意。
#   3. `Name` は hosts ファイルで使える形 (英数 + '-' '_' '.', 先頭は英数,
#      63 文字以内) にする。
#
# 接続イメージ:
#   Windows ブラウザ -> http://saisan:5173
#                       │
#                       ▼ Windows hosts ('saisan' -> 172.x.x.x)
#                  saisan distro の eth0:5173 (vite が 0.0.0.0 で listen 必須)
#   ※ 5173 は wsldev-port が払い出した実ポート (.port-allocations.json 管理)
# ============================================================================

@{
  Distros = @(

    # ----------------------------------------------------------------
    # 対象システム  : worepoNET10
    # 主な用途      : .NET 6 → .NET 10 マイグレーション開発
    #                 (Blazor WebAssembly + ASP.NET Core API)
    #                 SQL Server → PostgreSQL / Windows → Docker(Linux)
    # 関連リポジトリ: C:\wsl\worepoNET10\old.codebase\Worepo3 (移行元)
    # ----------------------------------------------------------------
    @{
      Name         = 'worepoNET10'
      TargetSystem = 'worepoNET10'
      Purpose      = '.NET 10 マイグレーション開発 (Blazor WASM + ASP.NET Core API + PostgreSQL)'
      Repository   = 'C:\wsl\worepoNET10\old.codebase\Worepo3'
    }

    # ----------------------------------------------------------------
    # 対象システム  : N-AppStore (クリーン環境)
    # 主な用途      : N-AppStore の開発・デプロイ環境構築
    #                 既存 'N-AppStore' ディストロは複数プロダクト併用で
    #                 汚染されたため、Ubuntu 24.04 minimal + Docker CE で
    #                 クリーン再構築。
    # 関連リポジトリ: https://github.com/tp-tkobayashi/N-AppStore.git
    # 移行ステータス: 旧 'N-AppStore' は移行完了まで温存、後日撤去
    # ----------------------------------------------------------------
    @{
      Name         = 'dev-N-AppStore'
      TargetSystem = 'N-AppStore'
      Purpose      = 'N-AppStore のクリーン開発・デプロイ環境'
      Repository   = 'https://github.com/tp-tkobayashi/N-AppStore.git'
    }

    # ----------------------------------------------------------------
    # 対象システム  : saisan
    # 主な用途      : 採算管理システムプロトタイプ開発
    # 関連リポジトリ: https://github.com/technicalpartner/NCP-saisan.git
    # ----------------------------------------------------------------
    @{
      Name         = 'saisan'
      TargetSystem = 'saisan'
      Purpose      = '採算管理システムプロトタイプ開発'
      Repository   = 'https://github.com/technicalpartner/NCP-saisan.git'
    }

  )
}
