#!/usr/bin/env bash
# Creates an internal CA and one TLS certificate that lets Bento answer for
# every registry it impersonates (and any extra names you pass, such as
# Bento's own name or the address of the host).
#
#   ./generate-certs.sh                          # the registry names only
#   ./generate-certs.sh bento.corp.example 10.1.2.3
#
# Output (in ./certs, or $CERT_DIR):
#   ca.crt        distribute to every machine that pulls (see README)
#   ca.key        keep offline / secret; only needed to issue new certificates
#   bento.crt     server certificate (with the CA appended, full chain)
#   bento.key     server private key
#
# If your organisation already runs a CA, issue a certificate for the same
# names from it instead and skip this script.
set -euo pipefail

CERT_DIR="${CERT_DIR:-$(dirname "$0")/certs}"
DAYS="${DAYS:-825}"
mkdir -p "$CERT_DIR"
cd "$CERT_DIR"

# Keep in step with Bento:Registries (and their aliases).
registries=(
  docker.io registry-1.docker.io index.docker.io auth.docker.io
  ghcr.io quay.io gcr.io registry.k8s.io mcr.microsoft.com public.ecr.aws
  nvcr.io
)
names=("${registries[@]}" "$@")
san=""
for name in "${names[@]}"; do
  if [[ "$name" =~ ^[0-9.]+$ || "$name" == *:* ]]; then
    san+="IP:${name},"
  else
    san+="DNS:${name},"
  fi
done
san="${san%,}"

if [[ ! -f ca.key ]]; then
  echo "Creating CA (ca.crt / ca.key)"
  openssl req -x509 -newkey rsa:4096 -sha256 -days 3650 -nodes \
    -keyout ca.key -out ca.crt \
    -subj "/CN=Bento Internal CA" \
    -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" >/dev/null 2>&1
  chmod 600 ca.key
else
  echo "Reusing existing CA (ca.crt / ca.key)"
fi

echo "Issuing server certificate for: ${names[*]}"
openssl req -newkey rsa:2048 -sha256 -nodes \
  -keyout bento.key -out bento.csr \
  -subj "/CN=${names[0]}" >/dev/null 2>&1
cat > bento.ext <<EXT
basicConstraints=CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=${san}
EXT
# 825 days is the maximum validity Apple platforms accept for TLS certificates.
openssl x509 -req -in bento.csr -CA ca.crt -CAkey ca.key -CAcreateserial \
  -days "$DAYS" -sha256 -extfile bento.ext -out bento.leaf.crt >/dev/null 2>&1
cat bento.leaf.crt ca.crt > bento.crt
rm -f bento.csr bento.ext bento.leaf.crt ca.srl
# The container runs as an unprivileged user.
chmod 644 bento.crt bento.key

echo "Done. Next: trust ca.crt on every machine that pulls, and point the"
echo "registry names at this host (see README)."
