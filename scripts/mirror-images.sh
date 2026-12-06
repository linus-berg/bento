#!/usr/bin/env bash
# Fetches images from their registries through the registry API and uploads
# them to a Bento server as OCI image layout archives: every platform of an
# index, byte for byte, with the full reference and the export time in
# index.json (the format Bento's documentation describes).
#
#   scripts/mirror-images.sh                        # everything examples/ needs
#   scripts/mirror-images.sh nginx:1.27 ghcr.io/org/app@sha256:<hex>
#   scripts/mirror-images.sh --file images.txt      # one reference per line
#   scripts/mirror-images.sh --download-only nginx:1.27    # fill the cache
#   scripts/mirror-images.sh --upload-only               # upload the cache
#   BENTO_URL=https://bento.corp.example BENTO_API_KEY=... \
#     CURL_OPTS="--cacert deploy/certs/ca.crt" scripts/mirror-images.sh alpine:3.20
#
# References are normalised like Docker does (nginx is
# docker.io/library/nginx:latest). Downloads go to a cache (shared blobs,
# checked against their digests, resumed when interrupted), so downloading
# and uploading can happen on different machines: copy DOWNLOAD_DIR across.
#
# Settings (environment variables):
#   BENTO_URL        server to upload to (default: the development server,
#                    http://127.0.0.1:5080)
#   BENTO_API_KEY    API key (default: dev-api-key, from
#                    appsettings.Development.json)
#   DOWNLOAD_DIR     download cache (default: $TMPDIR/bento-images)
#   WITH_SIGNATURES  1 = also mirror cosign's signature, attestation and SBOM
#                    tags (sha256-<hex>.sig/.att/.sbom) and OCI referrers
#   REGISTRY_AUTH    user:token for registries that need a login (sent to the
#                    token endpoint only)
#   RETRIES          upload attempts per archive (default: 5)
#   CURL_OPTS        extra curl options for the uploads, e.g. --cacert
#
# Safe to run again: archives whose images are on the server already are
# reported as "exists". Exits non-zero when anything failed.
set -euo pipefail

BENTO_URL="${BENTO_URL:-http://127.0.0.1:5080}"
BENTO_API_KEY="${BENTO_API_KEY:-dev-api-key}"
DOWNLOAD_DIR="${DOWNLOAD_DIR:-${TMPDIR:-/tmp}/bento-images}"
WITH_SIGNATURES="${WITH_SIGNATURES:-0}"
REGISTRY_AUTH="${REGISTRY_AUTH:-}"
RETRIES="${RETRIES:-5}"
CURL_OPTS="${CURL_OPTS:-}"
EXAMPLES="$(dirname "$0")/../examples/images.txt"

ACCEPT="application/vnd.oci.image.index.v1+json"
ACCEPT+=",application/vnd.docker.distribution.manifest.list.v2+json"
ACCEPT+=",application/vnd.oci.image.manifest.v1+json"
ACCEPT+=",application/vnd.docker.distribution.manifest.v2+json"
ACCEPT+=",application/vnd.docker.distribution.manifest.v1+prettyjws"

failures=0
declare -A TOKENS=()

log() { printf '%s\n' "$*" >&2; }

# Normalises a reference like Docker: prints "registry repository tag digest"
# (tag and digest as "-" when absent).
parse_reference() {
  local ref="$1" digest="-" tag="-" registry="docker.io" path
  if [[ "$ref" == *@* ]]; then
    digest="${ref#*@}"
    ref="${ref%%@*}"
    [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]] || { log "bad digest: $digest"; return 1; }
  fi
  local last="${ref##*/}"
  if [[ "$last" == *:* ]]; then
    tag="${last##*:}"
    ref="${ref%:*}"
  fi
  path="$ref"
  local first="${ref%%/*}"
  if [[ "$ref" == */* && ( "$first" == *.* || "$first" == *:* || "$first" == localhost ) ]]; then
    registry="$(tr 'A-Z' 'a-z' <<<"$first")"
    path="${ref#*/}"
  fi
  case "$registry" in
    index.docker.io | registry-1.docker.io) registry=docker.io ;;
  esac
  if [[ "$registry" == docker.io && "$path" != */* ]]; then
    path="library/$path"
  fi
  if [[ "$tag" == "-" && "$digest" == "-" ]]; then
    tag=latest
  fi
  [[ "$path" =~ ^[a-z0-9]+([._-]+[a-z0-9]+)*(/[a-z0-9]+([._-]+[a-z0-9]+)*)*$ ]] ||
    { log "bad repository: $path"; return 1; }
  printf '%s %s %s %s\n' "$registry" "$path" "$tag" "$digest"
}

# The API host of a registry.
api_host() {
  case "$1" in
    docker.io) echo registry-1.docker.io ;;
    *) echo "$1" ;;
  esac
}

# A pull token for a repository (empty when the registry needs none).
token() {
  local host="$1" repo="$2" key="$1/$2"
  if [[ -n "${TOKENS[$key]+set}" ]]; then
    printf '%s' "${TOKENS[$key]}"
    return
  fi
  local challenge realm service url auth=()
  challenge="$(curl -sS -o /dev/null -D - "https://$host/v2/" |
    tr -d '\r' | grep -i '^www-authenticate: *bearer' || true)"
  if [[ -z "$challenge" ]]; then
    TOKENS[$key]=""
    return
  fi
  realm="$(sed -nE 's/.*realm="?([^",]+)"?.*/\1/p' <<<"$challenge")"
  service="$(sed -nE 's/.*service="?([^",]+)"?.*/\1/p' <<<"$challenge")"
  url="$realm?scope=repository:$repo:pull"
  [[ -n "$service" ]] && url+="&service=$service"
  [[ -n "$REGISTRY_AUTH" ]] && auth=(-u "$REGISTRY_AUTH")
  local body value
  body="$(curl -sSf "${auth[@]}" "$url")"
  value="$(grep -oE '"(token|access_token)" *: *"[^"]+"' <<<"$body" | head -1 |
    sed -E 's/.*: *"([^"]+)"/\1/')"
  TOKENS[$key]="$value"
  printf '%s' "$value"
}

registry_curl() {
  local host="$1" repo="$2"
  shift 2
  local value
  value="$(token "$host" "$repo")"
  if [[ -n "$value" ]]; then
    curl -sS --retry 4 --retry-all-errors -H "Authorization: Bearer $value" "$@"
  else
    curl -sS --retry 4 --retry-all-errors "$@"
  fi
}

# Downloads a manifest into the cache; prints "<digest> <media type> <size>".
fetch_manifest() {
  local host="$1" repo="$2" ref="$3" headers body type digest file
  headers="$(mktemp)" body="$(mktemp)"
  if ! registry_curl "$host" "$repo" -f -H "Accept: $ACCEPT" -D "$headers" \
      -o "$body" "https://$host/v2/$repo/manifests/$ref"; then
    rm -f "$headers" "$body"
    return 1
  fi
  type="$(tr -d '\r' <"$headers" | grep -i '^content-type:' | tail -1 |
    sed -E 's/^[^:]*: *//; s/;.*//')"
  digest="sha256:$(sha256sum "$body" | cut -c1-64)"
  if [[ "$ref" == sha256:* && "$ref" != "$digest" ]]; then
    log "  $repo@$ref: the registry sent a manifest with digest $digest"
    rm -f "$headers" "$body"
    return 1
  fi
  file="$DOWNLOAD_DIR/blobs/sha256/${digest#sha256:}"
  mv "$body" "$file"
  printf '%s' "$type" >"$file.type"
  rm -f "$headers"
  echo "$digest $type $(stat -c %s "$file")"
}

# Downloads a blob into the cache (resuming a partial one), checking it.
fetch_blob() {
  local host="$1" repo="$2" digest="$3" file part
  file="$DOWNLOAD_DIR/blobs/sha256/${digest#sha256:}"
  [[ -f "$file" ]] && return 0
  part="$file.part"
  for attempt in 1 2 3 4 5; do
    if registry_curl "$host" "$repo" -f -L -C - -o "$part" \
        "https://$host/v2/$repo/blobs/$digest"; then
      if [[ "sha256:$(sha256sum "$part" | cut -c1-64)" == "$digest" ]]; then
        mv "$part" "$file"
        return 0
      fi
      log "  $digest does not match its digest; downloading again"
      rm -f "$part"
    fi
    sleep $((attempt * 2))
  done
  rm -f "$part"
  return 1
}

# The digests a manifest's descriptors name (without its subject).
descriptor_digests() {
  sed -E 's/"subject" *: *\{[^}]*\}//' "$1" |
    grep -oE '"(digest|blobSum)" *: *"sha256:[a-f0-9]{64}"' |
    grep -oE 'sha256:[a-f0-9]{64}' | awk '!seen[$0]++'
}

# Downloads a manifest and everything it needs. Prints the manifest digests.
fetch_tree() {
  local host="$1" repo="$2" ref="$3" line digest type file child
  line="$(fetch_manifest "$host" "$repo" "$ref")" || return 1
  read -r digest type _ <<<"$line"
  echo "$digest"
  file="$DOWNLOAD_DIR/blobs/sha256/${digest#sha256:}"
  case "$type" in
    *index* | *manifest.list*)
      for child in $(descriptor_digests "$file"); do
        fetch_tree "$host" "$repo" "$child" || return 1
      done
      ;;
    *)
      for child in $(descriptor_digests "$file"); do
        fetch_blob "$host" "$repo" "$child" || return 1
      done
      ;;
  esac
}

# Writes the image's layout folder (index.json and links to the cache).
write_layout() {
  local name="$1" reference="$2" top="$3"
  shift 3
  local dir="$DOWNLOAD_DIR/images/$name" type size exported digest hex
  rm -rf "$dir"
  mkdir -p "$dir/blobs/sha256"
  type="$(cat "$DOWNLOAD_DIR/blobs/sha256/${top#sha256:}.type")"
  size="$(stat -c %s "$DOWNLOAD_DIR/blobs/sha256/${top#sha256:}")"
  exported="$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)"
  printf '{"imageLayoutVersion":"1.0.0"}' >"$dir/oci-layout"
  printf '{"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json","manifests":[{"mediaType":"%s","digest":"%s","size":%s,"annotations":{"org.opencontainers.image.ref.name":"%s","io.github.linus-berg.bento.reference":"%s","io.github.linus-berg.bento.exported":"%s"}}]}' \
    "$type" "$top" "$size" "$reference" "$reference" "$exported" >"$dir/index.json"
  for digest in "$@"; do
    hex="${digest#sha256:}"
    ln -sf "../../../../blobs/sha256/$hex" "$dir/blobs/sha256/$hex"
  done
}

# Downloads one reference; prints the names of the layout folders written.
download() {
  local spec="$1" registry repo tag digest host ref reference name manifests
  read -r registry repo tag digest <<<"$(parse_reference "$spec")" || return 1
  host="$(api_host "$registry")"
  ref="$tag"
  [[ "$digest" != "-" ]] && ref="$digest"
  reference="$registry/$repo"
  [[ "$tag" != "-" ]] && reference+=":$tag"
  [[ "$digest" != "-" ]] && reference+="@$digest"
  log "Downloading $reference"
  if ! manifests="$(fetch_tree "$host" "$repo" "$ref")"; then
    log "  FAILED to download $reference"
    return 1
  fi
  local top blobs=() m file child
  top="$(head -1 <<<"$manifests")"
  for m in $manifests; do
    blobs+=("$m")
    file="$DOWNLOAD_DIR/blobs/sha256/${m#sha256:}"
    case "$(cat "$file.type")" in
      *index* | *manifest.list*) ;;
      *) for child in $(descriptor_digests "$file"); do blobs+=("$child"); done ;;
    esac
  done
  name="$(tr '/:@' '___' <<<"$reference")"
  write_layout "$name" "$reference" "$top" "${blobs[@]}"
  echo "$name"
  if [[ "$WITH_SIGNATURES" == 1 ]]; then
    for m in $manifests; do
      signatures "$registry" "$repo" "$host" "$m"
    done
  fi
}

# cosign's tags and the OCI referrers of a manifest, as their own archives.
signatures() {
  local registry="$1" repo="$2" host="$3" digest="$4" suffix status body
  for suffix in sig att sbom; do
    status="$(registry_curl "$host" "$repo" -o /dev/null -w '%{http_code}' -I \
      -H "Accept: $ACCEPT" \
      "https://$host/v2/$repo/manifests/sha256-${digest#sha256:}.$suffix" || true)"
    if [[ "$status" == 200 ]]; then
      download "$registry/$repo:sha256-${digest#sha256:}.$suffix" || failures=$((failures + 1))
    fi
  done
  body="$(registry_curl "$host" "$repo" -f "https://$host/v2/$repo/referrers/$digest" 2>/dev/null || true)"
  for child in $(grep -oE '"digest" *: *"sha256:[a-f0-9]{64}"' <<<"$body" | grep -oE 'sha256:[a-f0-9]{64}' || true); do
    download "$registry/$repo@$child" || failures=$((failures + 1))
  done
}

# Streams a layout folder as a tar (index.json first) to Bento, with retries.
upload() {
  local name="$1" dir="$DOWNLOAD_DIR/images/$1" attempt response code status
  # shellcheck disable=SC2086
  for ((attempt = 1; attempt <= RETRIES; attempt++)); do
    response="$(mktemp)"
    code="$(tar -C "$dir" -h --format=pax -cf - oci-layout index.json blobs |
      curl -sS $CURL_OPTS -o "$response" -w '%{http_code}' -X PUT \
        -H "Authorization: Bearer $BENTO_API_KEY" \
        -H "Content-Type: application/x-tar" \
        -T - "$BENTO_URL/bento/v1/archives" || echo 000)"
    status="$(grep -oE '"status" *: *"[a-z]+"' "$response" | head -1 | sed -E 's/.*"([a-z]+)"$/\1/' || true)"
    case "$code" in
      200 | 201)
        log "  $name: ${status:-$code} ($(grep -oE '"stored_bytes" *: *[0-9]+' "$response" | grep -oE '[0-9]+$' || echo 0) bytes stored)"
        rm -f "$response"
        return 0
        ;;
      400 | 401 | 403 | 409 | 413)
        log "  $name: FAILED ($code): $(cat "$response")"
        rm -f "$response"
        return 1
        ;;
    esac
    log "  $name: attempt $attempt failed ($code: $(head -c 300 "$response")); retrying"
    rm -f "$response"
    sleep $((attempt * attempt * 2))
  done
  log "  $name: FAILED after $RETRIES attempts"
  return 1
}

mode=both
specs=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --download-only) mode=download ;;
    --upload-only) mode=upload ;;
    --file) shift; while read -r line; do [[ -n "$line" && "$line" != \#* ]] && specs+=("$line"); done <"$1" ;;
    -h | --help) sed -n '2,32p' "$0"; exit 0 ;;
    *) specs+=("$1") ;;
  esac
  shift
done
if [[ ${#specs[@]} -eq 0 && "$mode" != upload ]]; then
  while read -r line; do [[ -n "$line" && "$line" != \#* ]] && specs+=("$line"); done <"$EXAMPLES"
fi

mkdir -p "$DOWNLOAD_DIR/blobs/sha256" "$DOWNLOAD_DIR/images"
names=()
if [[ "$mode" != upload ]]; then
  for spec in "${specs[@]}"; do
    if output="$(download "$spec")"; then
      while read -r name; do [[ -n "$name" ]] && names+=("$name"); done <<<"$output"
    else
      failures=$((failures + 1))
    fi
  done
else
  for dir in "$DOWNLOAD_DIR"/images/*/; do names+=("$(basename "$dir")"); done
fi

if [[ "$mode" != download ]]; then
  log "Uploading ${#names[@]} archive(s) to $BENTO_URL"
  for name in "${names[@]}"; do
    upload "$name" || failures=$((failures + 1))
  done
fi

if [[ $failures -gt 0 ]]; then
  log "$failures failure(s)"
  exit 1
fi
log "Done"
