#!/bin/sh
set -eu

API_BASE_URL_VALUE="${API_BASE_URL:-/api}"
API_BASE_URL_ESCAPED=$(printf '%s' "$API_BASE_URL_VALUE" | sed "s/'/'\\\\''/g")
# Baked in by the image build (Dockerfile ARG VERSION).
APP_VERSION_ESCAPED=$(printf '%s' "${APP_VERSION:-0.0.0-dev}" | sed "s/'/'\\\\''/g")

cat > /usr/share/nginx/html/env-config.js <<EOF
window.__STUDIOFED_CONFIG__ = {
  API_BASE_URL: '${API_BASE_URL_ESCAPED}',
  APP_VERSION: '${APP_VERSION_ESCAPED}'
};
EOF
