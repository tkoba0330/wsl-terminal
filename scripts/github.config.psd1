# ============================================================================
# GitHub PAT (Fine-grained Personal Access Token) 契約定義
# ----------------------------------------------------------------------------
# 役割:
#   distro ごとに「何のリポジトリへ、どの権限で、どの期間」アクセスできる
#   PAT を発行するかを宣言する契約ファイル。トークン値そのものは保存しない。
#   発行日・期限などの「実績」は .gh-tokens.state.json に分離記録される。
#
# 編集ルール (必須):
#   1. 新規 distro エントリには必ずヘッダーコメントを書く:
#        - 対象 distro       :
#        - 対象システム     :
#        - 主な利用シーン   :
#   2. 構造化フィールドは全て必須:
#        Distro / Description / Repos[] / Permissions{} / ExpirationDays
#      未記入は Setup-DistroGitHub.ps1 が reject する。
#   3. Repos は GitHub の "owner/repo" 形式で記載 (大文字小文字も正確に)。
#   4. Permissions は値: 'read' | 'write' | 'none' のいずれか。
#      'write' は read+write 含む。GitHub UI の "Read and write" 相当。
#   5. ExpirationDays: GitHub UI で設定する Expiration の日数。30/60/90/365 推奨。
#
# 連動するファイル:
#   - .gh-tokens.state.json : 発行日・期限・検証日 (Setup スクリプトが更新)
#   - GITHUB-PAT-SETUP.md   : 発行手順書 (このファイルから生成される checklist と整合)
# ============================================================================

@{
  Tokens = @(

    # ----------------------------------------------------------------
    # 対象 distro       : dev-N-AppStore
    # 主な用途         : N-AppStore のクリーン開発環境用 PAT
    # ----------------------------------------------------------------
    @{
      Distro         = 'dev-N-AppStore'
      Description    = 'N-AppStore のクリーン開発環境用 PAT'
      Repos          = @('technicalpartner/N-AppStore')
      Permissions    = @{
        Contents     = 'write'
        Issues       = 'write'
        PullRequests = 'write'
        Metadata     = 'read'
      }
      ExpirationDays = 90
    }

    # ----------------------------------------------------------------
    # 対象 distro       : saisan
    # 主な用途         : saisan管理システム操作用
    # ----------------------------------------------------------------
    @{
      Distro         = 'saisan'
      Description    = 'saisan管理システム操作用'
      Repos          = @('technicalpartner/NCP-saisan')
      Permissions    = @{
        Contents     = 'write'
        Issues       = 'write'
        PullRequests = 'write'
        Metadata     = 'read'
      }
      ExpirationDays = 90
    }

  )
}
