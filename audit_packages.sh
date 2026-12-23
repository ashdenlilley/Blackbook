#!/bin/bash
# Blackbook: lists NuGet packages with known vulnerabilities, including indirect ones, as Markdown.
# Directory.Build.props belongs to upstream and turns the audit off, so it is turned on from here.
# Findings are warnings and exit 0; exit 1 means the audit itself could not run.
cd "$(dirname "$0")" || exit 1
log=$(mktemp)
trap 'rm -f "$log"' EXIT
ran=true
# --force: an up-to-date project skips restore, and the audit with it.
for project in LenovoLegionToolkit.*/*.csproj; do
  dotnet restore "$project" --force -p:EnableWindowsTargeting=true \
    -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low >>"$log" 2>&1 || ran=false
done
grep -qE "NU190[05]:" "$log" && ran=false

echo "## Known vulnerabilities in NuGet packages"
findings=$(grep -oE "NU190[1-4]: .*" "$log" | sed -E 's/^NU190[1-4]: //; s/ \[[^]]*\]$//' | sort -u)
while IFS= read -r finding; do
  [ -n "$finding" ] || continue
  package=$(sed -E "s/^[^']*'([^']*)'.*/\1/" <<<"$finding")
  if grep -qiF "PackageReference Include=\"$package\"" LenovoLegionToolkit.*/*.csproj; then kind=direct; else kind=indirect; fi
  echo "- $finding ($kind)"
  echo "::warning title=Vulnerable package::$finding ($kind)" >&2
done <<<"$findings"

if ! $ran; then
  echo "The audit did not finish, so this list may be incomplete."
  grep -E "error|NU190[05]:" "$log" | sort -u | head -n 20 >&2
  exit 1
fi
[ -n "$findings" ] || echo "None found."
