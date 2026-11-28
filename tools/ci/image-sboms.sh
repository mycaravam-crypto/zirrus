#!/usr/bin/env bash
# CycloneDX SBOM for every image deploy/compose.yaml runs (W8 #28), written to <output-directory> as
# <image>.cdx.json. Uses the same digest-pinned Trivy as scan-images.sh; ZIRRUS_IMAGE_PREFIX and
# ZIRRUS_VERSION select release images. Images must already be present locally.
#
#   tools/ci/image-sboms.sh <output-directory>
set -euo pipefail
out="$(mkdir -p "${1:?usage: image-sboms.sh <output-directory>}" && cd "$1" && pwd)"
trivy=ghcr.io/aquasecurity/trivy:0.69.3@sha256:bcc376de8d77cfe086a917230e818dc9f8528e3c852f7b1aff648949b6258d1c
root="$(cd "$(dirname "$0")/../.." && pwd)"
for image in $(docker compose -f "$root/deploy/compose.yaml" config --images | sort -u); do
  name="$(echo "${image%%@*}" | tr '/:' '__')"
  docker run --rm -v /var/run/docker.sock:/var/run/docker.sock -v trivy-cache:/root/.cache -v "$out:/out" "$trivy" \
    image --format cyclonedx --output "/out/$name.cdx.json" --quiet "$image"
  python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); n=len(d.get("components",[])); assert n>0, "empty SBOM"; print(f"{sys.argv[2]}: {n} components")' \
    "$out/$name.cdx.json" "$image"
done
