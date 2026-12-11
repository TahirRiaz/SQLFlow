#!/bin/sh
# Writes the SPA's runtime configuration and its Content-Security-Policy from the container environment at startup, so
# one built image serves any environment:
#
#   SQLFLOW_API_BASE_URL        the control plane's address. Empty means same-origin (the ingress path-split layout);
#                               the SPA falls back to window.location.origin when apiBaseUrl is blank.
#   SQLFLOW_ENTRA_AUTHORITY     the Microsoft Entra authority people sign in at, the control plane's
#                               ControlPlane:AzureAd:Authority. Unset: https://login.microsoftonline.com.
#   SQLFLOW_GUI_DESIGN_ORIGINS  further origins a module's design takes its stylesheets, fonts and marks from, space
#                               separated. Unset: none.
#
# The policy allows the page's own scripts, styles, images, fonts and workers, the inline scripts the build hashed
# (/etc/nginx/csp-script-hashes), WebAssembly (the language server's worker), the control plane and the Entra authority
# for its calls, and the authority in a frame (MSAL renews a token silently in a hidden frame that returns to this
# origin). Only this origin may frame the GUI. Every value goes into a header, so an address that is not a plain http
# or https origin stops the container, naming the variable, rather than reaching nginx.
set -e

API_BASE_URL="${SQLFLOW_API_BASE_URL:-}"
ENTRA_AUTHORITY="${SQLFLOW_ENTRA_AUTHORITY:-https://login.microsoftonline.com}"
DESIGN_ORIGINS="${SQLFLOW_GUI_DESIGN_ORIGINS:-}"
SCRIPT_HASHES_FILE=/etc/nginx/csp-script-hashes
POLICY_FILE=/etc/nginx/content-security-policy.conf

# The origin (scheme, host and port) of an http or https address, or nothing and a failed status when it is none.
origin_of() {
  candidate=$(printf '%s' "$2" | sed -E 's|^(https?://[^/?#]+).*$|\1|')
  if ! printf '%s' "$candidate" | grep -Eq '^https?://[A-Za-z0-9.-]+(:[0-9]+)?$'; then
    echo "sqlflow-gui: $1 is '$2', which is not an http or https address; the GUI's Content-Security-Policy names it." >&2
    return 1
  fi
  printf '%s' "$candidate"
}

if [ ! -r "$SCRIPT_HASHES_FILE" ]; then
  echo "sqlflow-gui: $SCRIPT_HASHES_FILE is missing; the image's build writes it from the built index.html." >&2
  exit 1
fi
script_hashes=""
while IFS= read -r line || [ -n "$line" ]; do
  [ -z "$line" ] && continue
  if ! printf '%s' "$line" | grep -Eq "^'sha256-[A-Za-z0-9+/]+={0,2}'\$"; then
    echo "sqlflow-gui: $SCRIPT_HASHES_FILE holds '$line', which is not a 'sha256-...' source." >&2
    exit 1
  fi
  script_hashes="$script_hashes $line"
done < "$SCRIPT_HASHES_FILE"

connect_sources="'self'"
if [ -n "$API_BASE_URL" ]; then
  # The address is written into config.json as it is, so it may hold no quote or backslash.
  case "$API_BASE_URL" in
    *'"'* | *'\'*)
      echo "sqlflow-gui: SQLFLOW_API_BASE_URL is '$API_BASE_URL', which holds a quote or a backslash no address has." >&2
      exit 1
      ;;
  esac
  connect_sources="$connect_sources $(origin_of SQLFLOW_API_BASE_URL "$API_BASE_URL")"
fi
authority=$(origin_of SQLFLOW_ENTRA_AUTHORITY "$ENTRA_AUTHORITY")
design_sources=""
for design_origin in $DESIGN_ORIGINS; do
  design_sources="$design_sources $(origin_of SQLFLOW_GUI_DESIGN_ORIGINS "$design_origin")"
done

policy="default-src 'self'"
policy="$policy; script-src 'self'$script_hashes 'wasm-unsafe-eval'"
policy="$policy; worker-src 'self' blob:"
policy="$policy; style-src 'self' 'unsafe-inline'$design_sources"
policy="$policy; img-src 'self' data: blob:$design_sources"
policy="$policy; font-src 'self' data:$design_sources"
policy="$policy; connect-src $connect_sources $authority"
policy="$policy; frame-src 'self' $authority"
policy="$policy; frame-ancestors 'self'; base-uri 'self'; form-action 'self'; object-src 'none'"

printf '{\n  "apiBaseUrl": "%s"\n}\n' "$API_BASE_URL" > /usr/share/nginx/html/config.json
echo "sqlflow-gui: config.json written (apiBaseUrl='${API_BASE_URL}')"

printf 'add_header Content-Security-Policy "%s" always;\n' "$policy" > "$POLICY_FILE"
echo "sqlflow-gui: Content-Security-Policy written ($policy)"
