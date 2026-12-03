#!/usr/bin/env bash
set -euo pipefail

# Work in an isolated copy so the test never changes the checkout's lock files.
root=$(git rev-parse --show-toplevel)
fixture=$(mktemp -d)
trap 'rm -rf "$fixture"' EXIT
git -C "$root" archive HEAD | tar -xf - -C "$fixture"
cd "$fixture"
unset DEPENDABOT

project=src/DesktopTwin/DesktopTwin.csproj
current_version=$(python3 - "$project" <<'PY'
import re
import sys
from pathlib import Path

text = Path(sys.argv[1]).read_text(encoding="utf-8")
match = re.search(r'<PackageReference Include="CommunityToolkit\.Mvvm" Version="([^"]+)"', text)
if not match or match.group(1) == "8.4.0":
    raise SystemExit("Expected a current CommunityToolkit.Mvvm version other than 8.4.0")
print(match.group(1))
PY
)

set_version() {
  python3 - "$project" "$1" <<'PY'
import re
import sys
from pathlib import Path

path = Path(sys.argv[1])
text = path.read_text(encoding="utf-8")
updated, count = re.subn(
    r'(<PackageReference Include="CommunityToolkit\.Mvvm" Version=")[^"]+("\s*/>)',
    lambda match: match.group(1) + sys.argv[2] + match.group(2),
    text,
)
if count != 1:
    raise SystemExit("Expected exactly one CommunityToolkit.Mvvm reference")
path.write_text(updated, encoding="utf-8")
PY
}

# This fixture intentionally restores an old dependency; the real CI restore
# still audits the actual dependency graph with NuGetAudit enabled.
python3 - <<'PY'
from pathlib import Path
path = Path("Directory.Build.props")
text = path.read_text(encoding="utf-8")
assert text.count("<NuGetAudit>true</NuGetAudit>") == 1
path.write_text(text.replace("<NuGetAudit>true</NuGetAudit>", "<NuGetAudit>false</NuGetAudit>"), encoding="utf-8")
PY

set_version 8.4.0
dotnet restore DesktopTwin.sln --force-evaluate
cp tests/DesktopTwin.NativeSmoke/packages.lock.json "$fixture/smoke.before"
cp tests/DesktopTwin.Tests/packages.lock.json "$fixture/tests.before"

set_version "$current_version"
dotnet restore "$project"
cmp -s tests/DesktopTwin.NativeSmoke/packages.lock.json "$fixture/smoke.before"
cmp -s tests/DesktopTwin.Tests/packages.lock.json "$fixture/tests.before"
if dotnet restore DesktopTwin.sln --locked-mode > "$fixture/stale.log" 2>&1; then
  echo 'Expected locked restore to reject the stale downstream locks.' >&2
  exit 1
fi
grep -q 'NU1004' "$fixture/stale.log"

DEPENDABOT=true dotnet restore "$project"
if cmp -s tests/DesktopTwin.NativeSmoke/packages.lock.json "$fixture/smoke.before" ||
   cmp -s tests/DesktopTwin.Tests/packages.lock.json "$fixture/tests.before"; then
  echo 'Dependabot did not refresh both downstream lock files.' >&2
  exit 1
fi
dotnet restore DesktopTwin.sln --locked-mode
echo 'Dependabot refreshed the downstream lock files; locked restore passed.'
