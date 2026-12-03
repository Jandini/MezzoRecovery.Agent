#!/usr/bin/env bash
# Signs a release before upload (SEC-09). The same script is in MezzoRecovery.TapeTools/deploy.
#
# Puts the release public key into the listed install scripts, signs every file in DIR with
# RELEASE_SIGNING_KEY (an ECDSA P-256 private key, PEM) into FILE.sig, and checks each signature
# against the committed public key, so a key that does not match never reaches a host.
#
# Usage: RELEASE_SIGNING_KEY=... sign-release.sh PUBLIC_KEY_PEM DIR [SCRIPT...]
set -euo pipefail

pub="$1"
dir="$2"
shift 2

if [ -z "${RELEASE_SIGNING_KEY:-}" ]; then
  echo "::error::RELEASE_SIGNING_KEY is not set. See docs/DOWNLOAD-HOST-SECRETS.md in MezzoRecovery.Solution."
  exit 1
fi

if ! key_b64="$(openssl pkey -pubin -in "${pub}" -outform DER 2>/dev/null | base64 -w0)" || [ -z "${key_b64}" ]; then
  echo "::error::${pub} is not a public key (PEM). Commit the release signing public key first."
  exit 1
fi

for script in "$@"; do
  sed -i "s|__RELEASE_PUBLIC_KEY__|${key_b64}|g" "${dir}/${script}"
done

left="$(grep -l "__RELEASE_PUBLIC_KEY__" "${dir}"/* || true)"
if [ -n "${left}" ]; then
  echo "::error::The public key placeholder is still in: ${left}"
  exit 1
fi

key="$(mktemp)"
trap 'rm -f "${key}"' EXIT
printf '%s\n' "${RELEASE_SIGNING_KEY}" > "${key}"

count=0
for file in "${dir}"/*; do
  case "${file}" in *.sig) continue ;; esac
  openssl dgst -sha256 -sign "${key}" -out "${file}.sig" "${file}"
  if ! openssl dgst -sha256 -verify "${pub}" -signature "${file}.sig" "${file}" >/dev/null; then
    echo "::error::RELEASE_SIGNING_KEY does not match ${pub}."
    exit 1
  fi
  count=$((count + 1))
done

echo "Signed ${count} file(s) in ${dir}."
