#!/usr/bin/env bash
# MezzoRecovery Agent (mra) - bootstrap installer (x86_64 Linux + systemd).
# Usage: curl -fsSL https://mezzorecovery.com/agent/install | sudo bash -s ENROLLMENT_CODE
# Re-run with a new enrollment code on an existing host to re-enroll after revoke/replace.
set -euo pipefail

MEZZO_CODE="${1:-}"

# Release signing public key (DER, base64). The deploy job puts it in from deploy/release-signing.pub.pem.
RELEASE_PUBLIC_KEY='__RELEASE_PUBLIC_KEY__'

# Checks FILE against its detached signature SIG (ECDSA P-256 over SHA-256) with the key above.
verify_signature() {
  local file="$1" sig="$2" dir rc=1
  dir="$(mktemp -d)" || return 1
  if printf '%s' "${RELEASE_PUBLIC_KEY}" | base64 -d > "${dir}/key.der" 2>/dev/null \
    && openssl pkey -pubin -inform DER -in "${dir}/key.der" -out "${dir}/key.pem" 2>/dev/null \
    && openssl dgst -sha256 -verify "${dir}/key.pem" -signature "${sig}" "${file}" >/dev/null 2>&1; then
    rc=0
  fi
  rm -rf "${dir}"
  return "${rc}"
}

if [ -z "${MEZZO_CODE}" ]; then
  echo "Usage: sudo bash install.sh ENROLLMENT_CODE" >&2
  exit 1
fi

if [ "${EUID:-}" -ne 0 ]; then
  echo "This installer must run as root (use sudo)." >&2
  exit 1
fi

if ! command -v systemctl >/dev/null 2>&1; then
  echo "systemd is required." >&2
  exit 1
fi

if ! command -v openssl >/dev/null 2>&1; then
  echo "openssl is required to verify the download. Install it (for example: apt-get install openssl) and run again." >&2
  exit 1
fi

ARCH="$(uname -m)"
if [ "${ARCH}" != "x86_64" ]; then
  echo "Unsupported architecture: ${ARCH}. Only x86_64 is supported." >&2
  exit 3
fi

BIN_DIR="/opt/mezzorecovery-agent"
CFG_DIR="/etc/mezzorecovery-agent"
VAR_DIR="/var/lib/mezzorecovery-agent"
SYMLINK="/usr/local/bin/mra"
DOWNLOAD_BASE="${MEZZO_DOWNLOAD_BASE:-https://mezzorecovery.com/agent}"
API_BASE="${MEZZO_API_BASE:-https://io.mezzorecovery.com}"

for marker in "${CFG_DIR}/agent.json" "${VAR_DIR}/agent.credential" "${VAR_DIR}/machine.id"; do
  if [ -e "${marker}" ]; then
    echo "Existing MezzoRecovery Agent installation detected. Cleaning up and re-enrolling."
    if systemctl is-active --quiet mra.service 2>/dev/null; then
      systemctl stop mra.service
    fi
    rm -f "${CFG_DIR}/agent.json" "${VAR_DIR}/agent.credential"
    break
  fi
done

# Select binary based on glibc version - systems with glibc < 2.32 (e.g. Ubuntu 20.04)
# require a binary built on Ubuntu 20.04 that only references glibc <= 2.31 symbols.
_GLIBC_MINOR="$(ldd --version 2>&1 | sed -n '1s/.*[^0-9]\([0-9]*\)\.[0-9]*$/\1/p')"
_GLIBC_MINOR="${_GLIBC_MINOR:-0}"
if [ "${_GLIBC_MINOR:-0}" -ge 32 ]; then
  BIN_NAME="mra-linux-x64"
else
  echo "glibc 2.${_GLIBC_MINOR} detected - using Ubuntu 20.04 compatible binary."
  BIN_NAME="mra-linux-x64-legacy"
fi

TMP_BIN="$(mktemp)"
TMP_SIG="$(mktemp)"
trap 'rm -f "${TMP_BIN}" "${TMP_SIG}"' EXIT

echo "Downloading mra binary..."
curl -fsSL "${DOWNLOAD_BASE}/${BIN_NAME}" -o "${TMP_BIN}"

echo "Verifying signature..."
curl -fsSL "${DOWNLOAD_BASE}/${BIN_NAME}.sig" -o "${TMP_SIG}"
if ! verify_signature "${TMP_BIN}" "${TMP_SIG}"; then
  echo "Signature check failed for ${BIN_NAME}. The download was not installed." >&2
  exit 4
fi

install -d -m 0755 "${BIN_DIR}" "${CFG_DIR}" "${VAR_DIR}"

install -m 0755 "${TMP_BIN}" "${BIN_DIR}/mra"

ln -sf "${BIN_DIR}/mra" "${SYMLINK}"

cat > "${CFG_DIR}/agent.json" <<EOF
{"apiBaseUrl":"${API_BASE}"}
EOF
chmod 0644 "${CFG_DIR}/agent.json"

"${BIN_DIR}/mra" enroll "${MEZZO_CODE}" --config "${CFG_DIR}/agent.json" --credential "${VAR_DIR}/agent.credential" --machine-id "${VAR_DIR}/machine.id"

if [ ! -f /etc/systemd/system/mra.service ]; then
  cat > /etc/systemd/system/mra.service <<'UNIT'
[Unit]
Description=MezzoRecovery Linux agent (mra)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=/opt/mezzorecovery-agent/mra run --config /etc/mezzorecovery-agent/agent.json --credential /var/lib/mezzorecovery-agent/agent.credential
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
UNIT
fi

systemctl daemon-reload
systemctl enable mra.service
systemctl restart mra.service

echo "MezzoRecovery Agent installed and started."
echo "Check status: systemctl status mra"
echo "Logs:         journalctl -u mra -f"
echo "Update:       sudo mra update"
