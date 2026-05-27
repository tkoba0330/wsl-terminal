#!/usr/bin/env bash
# ディストロ内で 1 回だけ実行する初期化スクリプト。
# 引数:
#   $1 = distro 名 (hostname に使用)
#   $2 = 作成する dev ユーザ名 (省略時 dev)
#   $3 = host scripts dir の WSL form パス (例: /mnt/c/wsl/scripts、省略時 /mnt/c/wsl/scripts)
#   $4 = host scripts dir の Windows form パス (例: C:\wsl\scripts、省略時 C:\wsl\scripts)
#        wsldev-port に埋め込む Allocate-Port.ps1 のフルパス置換に使う
set -euo pipefail

DISTRO_NAME="${1:?distro name required}"
DEV_USER="${2:-dev}"
HOST_SCRIPTS_WSL="${3:-/mnt/c/wsl/scripts}"
HOST_SCRIPTS_WIN="${4:-C:\\wsl\\scripts}"

export DEBIAN_FRONTEND=noninteractive

echo "[init] apt update / 最小ツールインストール"
apt-get update
apt-get install -y --no-install-recommends \
  sudo git curl vim ca-certificates gnupg lsb-release iproute2 \
  apt-transport-https software-properties-common \
  ripgrep

echo "[init] Docker CE + compose plugin"
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg \
  | gpg --dearmor -o /etc/apt/keyrings/docker.gpg
chmod a+r /etc/apt/keyrings/docker.gpg
ARCH="$(dpkg --print-architecture)"
CODENAME="$(. /etc/os-release && echo "$VERSION_CODENAME")"
echo "deb [arch=${ARCH} signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu ${CODENAME} stable" \
  > /etc/apt/sources.list.d/docker.list
apt-get update
apt-get install -y --no-install-recommends \
  docker-ce docker-ce-cli containerd.io \
  docker-buildx-plugin docker-compose-plugin

echo "[init] Node.js LTS (NodeSource)"
curl -fsSL https://deb.nodesource.com/setup_lts.x | bash -
apt-get install -y --no-install-recommends nodejs

echo "[init] Claude Code (グローバル npm)"
npm install -g @anthropic-ai/claude-code

echo "[init] GitHub CLI (公式 apt repo)"
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://cli.github.com/packages/githubcli-archive-keyring.gpg \
  -o /etc/apt/keyrings/githubcli-archive-keyring.gpg
chmod a+r /etc/apt/keyrings/githubcli-archive-keyring.gpg
echo "deb [arch=${ARCH} signed-by=/etc/apt/keyrings/githubcli-archive-keyring.gpg] https://cli.github.com/packages stable main" \
  > /etc/apt/sources.list.d/github-cli.list
apt-get update
apt-get install -y --no-install-recommends gh

echo "[init] dev ユーザ作成: ${DEV_USER}"
if ! id -u "${DEV_USER}" >/dev/null 2>&1; then
  useradd -m -s /bin/bash -G sudo,docker "${DEV_USER}"
  echo "${DEV_USER} ALL=(ALL) NOPASSWD:ALL" > /etc/sudoers.d/90-${DEV_USER}
  chmod 0440 /etc/sudoers.d/90-${DEV_USER}
fi

echo "[init] /etc/wsl.conf 配置"
cat > /etc/wsl.conf <<EOF
[boot]
systemd=true

[user]
default=${DEV_USER}

[network]
hostname=${DISTRO_NAME}

[interop]
enabled=true
appendWindowsPath=true
EOF

# distro 内から自分自身のホスト名 ($DISTRO_NAME) を resolve できるようにする。
# Windows 側 hosts ブロック (Sync-WslHostsEntries.ps1) は他 distro から saisan 等を
# 引くためのもので、distro 内では使えない。SSR / build-time fetch / 同 distro 内 docker
# サービスから  http://saisan:8000  のような URL を叩く運用に備えて追記しておく。
if ! grep -qE "^127\.0\.0\.1\s+${DISTRO_NAME}(\s|\$)" /etc/hosts; then
  printf '127.0.0.1\t%s\n' "${DISTRO_NAME}" >> /etc/hosts
fi

# wsldev-port (ホスト Windows 側 Allocate-Port.ps1 の bash wrapper) と
# Claude Code 向け skill ドキュメントを配置する。
# 配置元は ${HOST_SCRIPTS_WSL} (=任意パス対応)。CRLF を除去してから配置。
# wsldev-port 内の __WSLDEV_HOST_ALLOC_SCRIPT__ プレースホルダは Windows form
# パスに置換する (sed 区切りは | を使う。Windows 区切りの \ を含むため)。
echo "[init] wsldev-port (port allocation tooling) を配置"
WRAPPER_SRC="${HOST_SCRIPTS_WSL}/wsldev-port"
SKILL_SRC="${HOST_SCRIPTS_WSL}/wsl-ports.skill.md"
BASHRC_BLOCK_SRC="${HOST_SCRIPTS_WSL}/_bashrc-source-block.sh"
if [ -f "${WRAPPER_SRC}" ]; then
  tr -d '\r' < "${WRAPPER_SRC}" > /tmp/wsldev-port
  # __WSLDEV_HOST_ALLOC_SCRIPT__ を実 Windows パスに置換
  sed -i "s|__WSLDEV_HOST_ALLOC_SCRIPT__|${HOST_SCRIPTS_WIN}\\\\Allocate-Port.ps1|g" /tmp/wsldev-port
  install -m 0755 /tmp/wsldev-port /usr/local/bin/wsldev-port
  rm -f /tmp/wsldev-port
fi
DEV_HOME=$(getent passwd "${DEV_USER}" | cut -d: -f6)
if [ -n "${DEV_HOME}" ] && [ -f "${SKILL_SRC}" ]; then
  # Claude Code skill は ~/.claude/skills/<name>/SKILL.md (ディレクトリ + 固定ファイル名) 形式のみ対応。
  # 単一 .md ファイル形式 (~/.claude/skills/<name>.md) は認識されないので注意。
  SKILL_DIR="${DEV_HOME}/.claude/skills/wsl-ports"
  mkdir -p "${SKILL_DIR}"
  tr -d '\r' < "${SKILL_SRC}" > "${SKILL_DIR}/SKILL.md"
  chmod 0644 "${SKILL_DIR}/SKILL.md"
  # 旧形式 (単一 .md) が残っていれば撤去
  rm -f "${DEV_HOME}/.claude/skills/wsl-ports.md"
  # init-distro.sh は root で実行されるため、root が作成した親ディレクトリ
  # (~/.claude や ~/.claude/skills) が root 所有のまま残ると、claude CLI が
  # ~/.claude/credentials.json を書けず sudo 経由でないと login 情報が保存できない
  # という症状が出る。skill 配置後に .claude 配下を一括で dev に chown する。
  chown -R "${DEV_USER}:${DEV_USER}" "${DEV_HOME}/.claude"
fi

# ~/.bashrc に ports.env auto-source ブロックを idempotent に追記する。
# マーカー "=== BEGIN WslDevTools" の有無で判定。既に追記済なら skip。
if [ -n "${DEV_HOME}" ] && [ -f "${BASHRC_BLOCK_SRC}" ]; then
  BASHRC_FILE="${DEV_HOME}/.bashrc"
  # .bashrc が存在しなければ touch (skel から作られないケースを念のため)
  if [ ! -f "${BASHRC_FILE}" ]; then
    install -m 0644 -o "${DEV_USER}" -g "${DEV_USER}" /dev/null "${BASHRC_FILE}"
  fi
  if ! grep -q '=== BEGIN WslDevTools' "${BASHRC_FILE}"; then
    echo "[init] ~/.bashrc に ports.env auto-source ブロックを追記"
    # 既存内容の末尾に改行を確実に入れてからブロックを append (CRLF 除去込み)
    {
      printf '\n'
      tr -d '\r' < "${BASHRC_BLOCK_SRC}"
    } >> "${BASHRC_FILE}"
    chown "${DEV_USER}:${DEV_USER}" "${BASHRC_FILE}"
  fi
fi

echo "[init] cleanup"
apt-get clean
rm -rf /var/lib/apt/lists/*

echo "[init] done: ${DISTRO_NAME} (user=${DEV_USER})"
