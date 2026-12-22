#!/usr/bin/env bash
# Writes /opt/qtc/qtc.env (readable by root only) from AWS Systems Manager Parameter Store.
# The instance's IAM role needs ssm:GetParametersByPath on /qtc/prod/* and kms:Decrypt for the parameters' key.
# Parameter names map to server settings: /qtc/prod/ConnectionStrings__Central -> ConnectionStrings__Central=...
# Nothing secret is stored in the repository; re-run this after changing a parameter, then restart the qtc service.
set -euo pipefail
PREFIX="${QTC_SSM_PREFIX:-/qtc/prod}"
REGION="${AWS_REGION:-ap-south-1}"
OUT=/opt/qtc/qtc.env
umask 077
mkdir -p /opt/qtc
TMP="$(mktemp /opt/qtc/.qtc.env.XXXXXX)"
aws ssm get-parameters-by-path --region "$REGION" --path "$PREFIX" --recursive --with-decryption \
  --query 'Parameters[].[Name,Value]' --output text |
while IFS=$'\t' read -r name value; do
  printf '%s=%s\n' "${name##*/}" "$value"
done > "$TMP"
if ! grep -q '^ConnectionStrings__Central=' "$TMP"; then
  rm -f "$TMP"
  echo "No ConnectionStrings__Central under $PREFIX: nothing written." >&2
  exit 1
fi
mv "$TMP" "$OUT"
echo "Wrote $(wc -l < "$OUT") settings to $OUT"
