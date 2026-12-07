#!/bin/sh
set -eu

image=${1:?Usage: collect-components.sh image-tag output-directory}
output=${2:?Usage: collect-components.sh image-tag output-directory}
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
trivy_image=aquasec/trivy:0.76.2
syft_image=anchore/syft:v1.57.1
mkdir -p "$output/cache" "$output/manifests/runtime" "$output/manifests/tests"
output=$(CDPATH= cd -- "$output" && pwd)
cp "$root/src/WiseDubs.Api/WiseDubs.Api.csproj" "$root/src/WiseDubs.Api/packages.lock.json" "$output/manifests/runtime/"
cp "$root/tests/WiseDubs.Api.Tests/WiseDubs.Api.Tests.csproj" "$root/tests/WiseDubs.Api.Tests/packages.lock.json" "$output/manifests/tests/"

trivy() {
    docker run --rm \
        --mount type=bind,src=/var/run/docker.sock,dst=/var/run/docker.sock,readonly \
        --mount "type=bind,src=$output,dst=/reports" \
        --mount "type=bind,src=$output/cache,dst=/root/.cache/trivy" \
        "$trivy_image" "$@"
}

{
    date -u '+started_at=%Y-%m-%dT%H:%M:%SZ'
    printf 'source_commit=%s\nimage_ref=%s\n' "$(git -C "$root" rev-parse HEAD)" "$image"
    printf 'trivy_image=%s\nsyft_image=%s\n' "$trivy_image" "$syft_image"
} > "$output/run-info.txt"

trivy fs --scanners vuln --format json --output /reports/nuget-sca.json /reports/manifests/runtime > "$output/nuget-sca.log" 2>&1
trivy fs --scanners vuln --format json --output /reports/test-nuget-sca.json /reports/manifests/tests > "$output/test-nuget-sca.log" 2>&1
docker run --rm \
    --mount type=bind,src=/var/run/docker.sock,dst=/var/run/docker.sock,readonly \
    --mount "type=bind,src=$output,dst=/reports" \
    "$syft_image" scan "docker:$image" --scope squashed -o cyclonedx-json=/reports/runtime.cdx.json > "$output/syft.log" 2>&1
trivy image --image-src docker --scanners vuln --pkg-types os,library --format json --output /reports/runtime-image-scan.json "$image" > "$output/runtime-image-scan.log" 2>&1
trivy sbom --format json --output /reports/sbom-sca.json /reports/runtime.cdx.json > "$output/sbom-sca.log" 2>&1
trivy --version > "$output/trivy-version.txt"
docker run --rm "$syft_image" version -o json > "$output/syft-version.json"
cp "$output/cache/db/metadata.json" "$output/trivy-db-metadata.json"
docker image inspect "$image" "$trivy_image" "$syft_image" --format '{"id":{{json .Id}},"tags":{{json .RepoTags}},"digests":{{json .RepoDigests}},"architecture":{{json .Architecture}},"os":{{json .Os}}}' > "$output/images.jsonl"
(
    cd "$root"
    shasum -a 256 src/WiseDubs.Api/WiseDubs.Api.csproj src/WiseDubs.Api/packages.lock.json tests/WiseDubs.Api.Tests/WiseDubs.Api.Tests.csproj tests/WiseDubs.Api.Tests/packages.lock.json
) > "$output/manifest-sha256.txt"
date -u '+finished_at=%Y-%m-%dT%H:%M:%SZ' >> "$output/run-info.txt"
printf 'Collection completed. Findings require review: %s\n' "$output"
