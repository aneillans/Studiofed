#!/bin/sh
# Writes the app's settings at start. The container stops if one can't be right, as the app would only use its defaults.
set -eu

# A JSON string, which is also a JavaScript one.
js_string() {
  case "$2" in
    *[[:cntrl:]]*) echo "$1 can't contain line breaks or control characters." >&2; exit 1 ;;
  esac
  printf '"%s"' "$(printf '%s' "$2" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g')"
}

API_BASE_URL_VALUE="${API_BASE_URL:-/api}"
case "$API_BASE_URL_VALUE" in
  /* | [Hh][Tt][Tt][Pp]://* | [Hh][Tt][Tt][Pp][Ss]://*) ;;
  *) echo "API_BASE_URL has to start with http://, https:// or /, and is: $API_BASE_URL_VALUE" >&2; exit 1 ;;
esac

API_BASE_URL_JS=$(js_string API_BASE_URL "$API_BASE_URL_VALUE")
# Baked in by the image build (Dockerfile ARG VERSION).
APP_VERSION_JS=$(js_string APP_VERSION "${APP_VERSION:-0.0.0-dev}")

cat > /usr/share/nginx/html/env-config.js <<EOF
window.__STUDIOFED_CONFIG__ = {
  API_BASE_URL: ${API_BASE_URL_JS},
  APP_VERSION: ${APP_VERSION_JS}
};
EOF
