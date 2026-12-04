#!/usr/bin/env bash
# Fails when the committed Wolverine pre-generated handlers are stale (CI gate).
# Production runs with TypeLoadMode.Static: a handler added or changed without regenerating is NOT caught at startup.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet build src/Api -c Debug -nologo -v q
rm -rf src/Api/Internal/Generated
# Any non-Development environment works; Development would also do. No database or broker is contacted.
ASPNETCORE_ENVIRONMENT=Testing dotnet run --project src/Api -c Debug --no-build -- codegen write > /dev/null

# Compare with the index (a clean checkout in CI): changed, deleted or new files all count as drift.
if ! git diff --quiet -- src/Api/Internal/Generated || [ -n "$(git ls-files --others --exclude-standard -- src/Api/Internal/Generated)" ]; then
  echo "Generated Wolverine code is out of date. Run:  dotnet run --project src/Api -- codegen write  and commit the result." >&2
  git status --short -- src/Api/Internal/Generated >&2
  exit 1
fi
echo "Generated Wolverine code is up to date."
