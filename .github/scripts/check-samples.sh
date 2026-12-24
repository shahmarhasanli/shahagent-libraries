#!/usr/bin/env bash
# Runs the four samples from the packages in artifacts/packages, as another app would. Usage: check-samples.sh <version>
set -euo pipefail
version="$1"
cd "$(dirname "$0")/../../samples"
output="$(mktemp)"
trap 'rm -f "$output"' EXIT

echo "== RagSample"
(cd RagSample && dotnet run -p:ShahAgentVersion="$version" -- --offline "How long do refunds take?") | tee "$output"
grep -q -- "- returns-policy.pdf" "$output"

echo "== AgentSample"
(cd AgentSample && echo y | dotnet run -p:ShahAgentVersion="$version" -- --offline --demo) | tee "$output"
grep -q "FindOrder: refused" "$output"
grep -q "RefundOrder: waits for approval" "$output"
grep -q "^Refunds made: order 1042: 20 EUR, order 1042: 120 EUR" "$output"

echo "== ConnectorSample"
(cd ConnectorSample && echo y | dotnet run -p:ShahAgentVersion="$version" -- --offline --demo) | tee "$output"
grep -q "getOrder: refused by a rule" "$output"
grep -q "Nothing was sent" "$output"
grep -q "Arrives tomorrow" "$output"
grep -q "refundOrder: waits for approval" "$output"
grep -q "delivery.eta: held back" "$output"
test "$(grep -c "^POST /refunds" "$output")" = 1
if grep -q "^DELETE" "$output"; then
  echo "The API received a DELETE." >&2
  exit 1
fi

echo "== ChannelSample"
(cd ChannelSample && dotnet run -p:ShahAgentVersion="$version" -- --offline) | tee "$output"
test "$(grep -c "Shop: Order 1042: Delivered" "$output")" = 1 # not again for the repeated call
grep -q "Shop: There is no such order for your phone number" "$output"
grep -q "refused with 401" "$output"
grep -q "Shop: I can only use your own contact" "$output"
grep -q "Shop: Order 2001: On its way" "$output"
grep -A1 "Nigar on Messenger: \[Opening hours\]" "$output" | grep -q "Shop: We are open"
grep -A1 "Tural on Instagram: Where is 1042" "$output" | grep -q "Shop: I can't confirm here who you are"

echo "All samples work."
