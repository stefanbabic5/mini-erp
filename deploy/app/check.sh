#!/usr/bin/env bash
# Checks the whole system in containers (compose.app.yaml, ADR-0034), the way a user reaches it: through MiniErp.Web, with
# a login at Keycloak. Needs only curl. It reads and changes nothing, so it can run again. It expects the demo data as it
# was written: with an order that somebody added it fails.
#   bash deploy/app/check.sh
set -euo pipefail

web=${WEB_URL:-http://localhost:5300}
keycloak=${KEYCLOAK_URL:-http://localhost:8180}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fail() { echo "FAILED: $1" >&2; exit 1; }
browser() { curl --silent --show-error --max-time 30 --cookie "$work/cookies" --cookie-jar "$work/cookies" "$@"; }
status() { browser --output "$work/answer" --write-out '%{http_code}' "$@"; }
get() { [ "$(status "$web$1")" = 200 ] || fail "GET $1: $(cat "$work/answer")"; cat "$work/answer"; }

# "up -d" returns when the program was started, which is a moment before it answers.
[ "$(status --retry 30 --retry-delay 1 --retry-all-errors "$web/api/platform/me")" = 401 ] || fail "a request without a login was not refused"

browser --location "$web/login" > "$work/page"
form=$(sed -n 's/.*<form[^>]* action="\([^"]*\)".*/\1/p' "$work/page" | sed 's/&amp;/\&/g')
[ -n "$form" ] || fail "the login did not lead to the page of Keycloak"
browser --location --output /dev/null --data-urlencode username=alfa.finance --data-urlencode password=dev-password "$form"
get /api/platform/me | grep -q '"userName":"alfa.finance"' || fail "the login did not work"
echo "ok: login through MiniErp.Web and Keycloak"

# The demo data is written after everything else has started. Until then grep finds nothing.
for _ in $(seq 90); do
  orders=$(get /api/sales/orders | { grep -o '"no":"SO-[0-9]*"' || true; } | wc -l)
  invoice=$(get /api/invoicing/e-invoices | { grep -o '"invoiceId":"[^"]*"' || true; } | head -1 | cut -d'"' -f4)
  [ "$orders" -ge 5 ] && [ -n "$invoice" ] && break
  sleep 1
done
[ "$orders" -eq 5 ] || fail "Alfa has $orders orders and not the 5 of the demo data"
[ -n "$invoice" ] || fail "there is no invoice"
echo "ok: the demo data is there, once"

get "/api/invoicing/invoices/$invoice/pdf" > "$work/invoice.pdf"
[ "$(head -c 5 "$work/invoice.pdf")" = "%PDF-" ] || fail "the invoice has no PDF"
echo "ok: the PDF of an invoice"

# The simulator fails on purpose, and every new attempt waits longer: after three failures in a row, some minutes.
for _ in $(seq 200); do
  get "/api/invoicing/invoices/$invoice/e-invoice" > "$work/e-invoice"
  grep -qE '"status":"(Sent|Accepted|Rejected)"' "$work/e-invoice" && break
  sleep 3
done
grep -qE '"status":"(Sent|Accepted|Rejected)"' "$work/e-invoice" || fail "the invoice did not reach the simulator: $(cat "$work/e-invoice")"
echo "ok: the invoice reached the e-invoice simulator"

[ "$(status --request POST --header 'X-CSRF: 1' "$web/logout")" = 204 ] || fail "the logout did not work"
[ "$(status "$web/api/platform/me")" = 401 ] || fail "the session works after the logout"
# Keycloak itself says whether it still remembers the user; prompt=none never shows a page.
question="$keycloak/realms/mini-erp/protocol/openid-connect/auth?prompt=none&response_type=code&scope=openid&client_id=mini-erp-dev&redirect_uri=http%3A%2F%2Flocalhost%3A5100%2Fx&code_challenge_method=S256&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
browser --output /dev/null --write-out '%{redirect_url}' "$question" | grep -q 'error=login_required' || fail "the session at Keycloak goes on after the logout"
echo "ok: logout, here and at Keycloak"
