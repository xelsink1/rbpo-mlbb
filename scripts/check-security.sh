#!/bin/sh
set -eu

root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
history=${HISTORY_REPOSITORY:-$root}
output=${SECURITY_REPORT_DIR:-$root/artifacts/security}
semgrep_image=semgrep/semgrep:1.175.0
gitleaks_image=zricethezav/gitleaks:v8.30.1

mkdir -p "$output"
output=$(CDPATH= cd -- "$output" && pwd)
git -C "$history" rev-parse --git-dir >/dev/null

{
    printf 'base_commit=%s\n' "$(git -C "$history" rev-parse HEAD)"
    printf 'source_directory=%s\nsource_state=working-tree-snapshot\n' "$root"
    printf 'history_scope=all reachable refs in the available local repository\n'
    printf 'semgrep_image=%s\ngitleaks_image=%s\n' "$semgrep_image" "$gitleaks_image"
    date -u '+started_at=%Y-%m-%dT%H:%M:%SZ'
} > "$output/run-info.txt"

(
    cd "$root"
    find src tests security -type f ! -path '*/bin/*' ! -path '*/obj/*' | LC_ALL=C sort | while IFS= read -r file; do
        shasum -a 256 "$file"
    done
    shasum -a 256 scripts/check-security.sh .semgrepignore
) > "$output/source-sha256.txt"

semgrep_status=0
docker run --rm --mount "type=bind,src=$root,dst=/src,readonly" --mount "type=bind,src=$output,dst=/reports" -w /src "$semgrep_image" \
    semgrep scan --config security/csharp.yml --metrics=off --disable-version-check \
    --no-git-ignore --error --json --output /reports/semgrep.json src tests \
    > "$output/semgrep.log" 2>&1 || semgrep_status=$?
if [ "$semgrep_status" -eq 0 ]; then
    python3 -c 'import json, sys; sys.exit(bool(json.load(open(sys.argv[1])).get("errors")))' "$output/semgrep.json" || semgrep_status=2
fi

files_status=0
docker run --rm --mount "type=bind,src=$root,dst=/src,readonly" --mount "type=bind,src=$output,dst=/reports" "$gitleaks_image" \
    dir /src --config /src/security/gitleaks.toml --redact=100 --no-banner \
    --report-format json --report-path /reports/gitleaks-files.json \
    > "$output/gitleaks-files.log" 2>&1 || files_status=$?

history_status=0
docker run --rm --mount "type=bind,src=$history,dst=/repo,readonly" --mount "type=bind,src=$root/security,dst=/config,readonly" --mount "type=bind,src=$output,dst=/reports" "$gitleaks_image" \
    git /repo --config /config/gitleaks.toml --log-opts=--all --redact=100 --no-banner \
    --report-format json --report-path /reports/gitleaks-history.json \
    > "$output/gitleaks-history.log" 2>&1 || history_status=$?

{
    printf 'semgrep_exit_code=%s\ngitleaks_files_exit_code=%s\ngitleaks_history_exit_code=%s\n' "$semgrep_status" "$files_status" "$history_status"
    docker image inspect "$semgrep_image" "$gitleaks_image" --format '{{.Id}} {{json .RepoDigests}}'
    date -u '+finished_at=%Y-%m-%dT%H:%M:%SZ'
} >> "$output/run-info.txt"

printf 'Semgrep: %s; Gitleaks files: %s; Gitleaks history: %s\nReports: %s\n' "$semgrep_status" "$files_status" "$history_status" "$output"
test "$semgrep_status" -eq 0 && test "$files_status" -eq 0 && test "$history_status" -eq 0
