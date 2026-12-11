#!/bin/sh
set -eu

API_BASE_URL_VALUE="${API_BASE_URL:-/api}"
API_BASE_URL_ESCAPED=$(printf '%s' "$API_BASE_URL_VALUE" | sed "s/'/'\\\\''/g")

cat > /usr/share/nginx/html/env-config.js <<EOF
window.__STUDIOFED_CONFIG__ = {
  API_BASE_URL: '${API_BASE_URL_ESCAPED}'
};
EOF
