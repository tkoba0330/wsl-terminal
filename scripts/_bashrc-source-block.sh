# === BEGIN WslDevTools (auto-source ports.env) ===
# wsldev-port が払い出したポートを ~/.config/wsldev/ports.env から
# 環境変数として自動 export する。set -a / +a で囲うことで KEY=VALUE
# 行が読み込まれた瞬間 export されるようになる。
if [ -f "$HOME/.config/wsldev/ports.env" ]; then
    set -a
    . "$HOME/.config/wsldev/ports.env"
    set +a
fi
# === END WslDevTools (auto-source ports.env) ===
