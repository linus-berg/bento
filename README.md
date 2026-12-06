<p align="center">
  <img src="assets/logo.svg" alt="Bento logo: chopsticks lifting one layer out of a bento box full of stacked layers" width="160">
</p>

<h1 align="center">Bento</h1>

<p align="center"><b>An offline container registry for air-gapped networks, backed only by S3.</b></p>

Bento answers like the public registries: Docker Hub (`docker.io`,
`registry-1.docker.io`, `index.docker.io`), `ghcr.io`, `quay.io`, `gcr.io`,
`registry.k8s.io`, `mcr.microsoft.com`, `public.ecr.aws` and `nvcr.io`, each
with its own namespace, told apart by the request's `Host`. Point those names
at Bento in your internal DNS and Docker, BuildKit, containerd, Kubernetes
nodes, Podman, Buildah, skopeo, crane, Helm, ORAS and cosign work with their
**stock configuration**: `docker pull nginx`, `FROM python:3.13-slim`, a Pod
with `image: ghcr.io/org/app@sha256:...`, `helm pull oci://...`.

```
 docker / kubelet / podman / helm ──https://registry-1.docker.io, ghcr.io, ...──▶ (internal DNS) ──▶ Bento ──▶ S3 (MinIO, ...)
                                                                                                    ▲
 image archives (curl, scripts) ──PUT /bento/v1/archives + API key────────────────────────────────┘
```

* **Exact bytes, upstream digests.** Images arrive as OCI image layout
  archives with every platform. Manifests, indexes and blobs are stored and
  served byte for byte, so every digest is the upstream one: images pinned by
  digest in Kubernetes manifests, Compose files and lockfiles keep working,
  and signatures over digests stay valid.
* **Archives in, nothing else.** An archive is the only input: no registry API
  access, no side channel. Archives can arrive in any order, more than once,
  and damaged ones are rejected. A tag points to the newest *export* of it any
  archive brought, so an old export arriving late never moves a tag back.
* **S3 only.** No database, no persistent local disk. Blobs are content
  addressed and shared by every repository of every registry; everything
  derived can be rebuilt from S3. Several instances can run behind a load
  balancer.
* **Large images.** Archives of 100 GB and layers of 20 GB stream straight
  from the request into S3 multipart uploads, hashed on the way, with memory
  independent of the size (about 120 MB for a 100 GB archive). Blobs are
  served with Range requests.
* **Built for scale.** 50,000 repositories, 2 million tags and 5 million
  manifests fit in about 600 MB of memory and load in about 10 seconds;
  manifests, tags, unknown names and blob permissions are answered from memory.

## Contents

- [Quick start](#quick-start)
- [Pointing the registry names at Bento](#pointing-the-registry-names-at-bento)
- [Uploading images](#uploading-images)
- [Tags and arrival order](#tags-and-arrival-order)
- [Administration](#administration)
- [HTTP API](#http-api)
- [Configuration](#configuration)
- [How it works](#how-it-works)
- [Operations](#operations)
- [Performance](#performance)
- [Differences from the real registries](#differences-from-the-real-registries)
- [Development](#development)

## Quick start

With an S3 compatible store at hand (here a throwaway MinIO):

```bash
podman run -d --name minio -p 127.0.0.1:9000:9000 \
  -e MINIO_ROOT_USER=minioadmin -e MINIO_ROOT_PASSWORD=minioadmin \
  docker.io/pgsty/minio server /data
podman run -d --name bento -p 127.0.0.1:5080:8080 \
  -e Bento__ApiKey=change-me \
  -e Storage__ServiceUrl=http://host.containers.internal:9000 \
  -e Storage__AccessKey=minioadmin -e Storage__SecretKey=minioadmin \
  ghcr.io/linus-berg/bento/api:latest
```

On a machine with internet access, fetch an image with every platform into an
archive and upload it (the script talks to the registries' API with curl):

```bash
BENTO_URL=http://127.0.0.1:5080 BENTO_API_KEY=change-me \
  scripts/mirror-images.sh docker.io/library/alpine:3.20
```

or with skopeo, for images with OCI media types:

```bash
skopeo copy --all --preserve-digests docker://docker.io/library/alpine:3.20 \
  oci-archive:alpine.tar:docker.io/library/alpine:3.20
curl --fail-with-body -X PUT -H "Authorization: Bearer change-me" \
  --data-binary @alpine.tar http://127.0.0.1:5080/bento/v1/archives
```

Then pull it. Through Bento's own name, the registry is the first part of the
path (Docker Hub when there is none):

```bash
skopeo inspect --tls-verify=false docker://127.0.0.1:5080/library/alpine:3.20
skopeo inspect --tls-verify=false docker://127.0.0.1:5080/ghcr.io/org/app:1.0
```

For production, [deploy/docker-compose.yml](deploy/docker-compose.yml) runs
Bento with TLS on port 443 against your S3, and
[deploy/generate-certs.sh](deploy/generate-certs.sh) issues one certificate
for every registry name.

## Pointing the registry names at Bento

Clients keep their stock configuration; three things change around them.

**1. DNS.** Resolve every registry name Bento answers for to Bento (or to the
load balancer in front of it):

```
docker.io  registry-1.docker.io  index.docker.io  auth.docker.io
ghcr.io  quay.io  gcr.io  registry.k8s.io  mcr.microsoft.com  public.ecr.aws  nvcr.io
```

`auth.docker.io` is Docker Hub's token service. Bento's `/v2/` is open (no
challenge), so clients never ask for a token, but a client that asks anyway
gets one from Bento.

**2. TLS.** Bento serves one certificate with all those names (Kestrel reads
PEM files, see the compose file). `deploy/generate-certs.sh` creates an
internal CA and the certificate; with your own CA, issue a certificate for the
same names.

**3. Trust the CA** on every machine that pulls. Each runtime has its own
places; these were verified against Bento in an offline network:

| Client | Where the CA goes | Notes |
|--------|-------------------|-------|
| Docker Engine | the OS trust store (`/usr/local/share/ca-certificates/` + `update-ca-certificates`, or `/etc/pki/ca-trust/source/anchors/` + `update-ca-trust`), then restart `dockerd` | **dockerd ignores `/etc/docker/certs.d` for Docker Hub**: it always uses the system roots for `registry-1.docker.io`. For every other registry, `/etc/docker/certs.d/<host>/ca.crt` works too. BuildKit (`docker build`, `buildx` with the default builder) follows the daemon. |
| containerd, Kubernetes nodes | the OS trust store, then restart containerd; or per registry `/etc/containerd/certs.d/<registry>/hosts.toml` with `ca = "..."` (no restart) | For Docker Hub the folder is `docker.io` and the host `https://registry-1.docker.io`. kubelet pulls through containerd (or CRI-O, which uses the OS store and `/etc/containers/certs.d`). |
| Podman, Buildah, skopeo, CRI-O | the OS trust store, or `/etc/containers/certs.d/<registry>/ca.crt` | The folder is the registry's *name*: `docker.io`, not `registry-1.docker.io`. |
| Helm | the OS trust store, or `--ca-file` | |
| crane, cosign | the OS trust store, or `SSL_CERT_FILE=/path/ca.crt` | |
| ORAS | the OS trust store, or `--ca-file` | |
| docker buildx with the `docker-container` driver | that BuildKit's `buildkitd.toml`: `[registry."docker.io"] ca=["/etc/certs/ca.crt"]` | its BuildKit runs in its own container (not verified here; the default builder was) |

Bento itself needs to trust the CA of your S3 endpoint (see
[Configuration](#configuration)).

**Bento's own name.** Requests to any other host name (for example
`bento.corp.example`) are mapped to a registry by the first component of the
repository name (`bento.corp.example/ghcr.io/org/app`), and to Docker Hub when
it is not a registry name. That makes Bento usable as Docker's
`registry-mirrors` entry, or with containerd's `hosts.toml` and
`override_path = true`, if you prefer not to redirect the public names.

## Uploading images

Upload an archive as the raw request body:

```bash
curl --fail-with-body -X PUT -H "Authorization: Bearer $BENTO_API_KEY" \
  -H "Content-Type: application/x-tar" --data-binary @nginx.tar \
  https://bento.corp.example/bento/v1/archives
```

The answer lists what the archive brought:

```json
{"status":"created",
 "archive":{"digest":"sha256:0f64...","size":17370624,"format":"oci","gzip":false},
 "images":[{"reference":"docker.io/library/busybox:1.37","repository":"docker.io/library/busybox",
            "tag":"1.37","digest":"sha256:a7dbc319...","media_type":"application/vnd.oci.image.index.v1+json",
            "exported":"2026-12-06T13:26:52.505Z","exported_from":"annotation","tag_status":"set"}],
 "manifests":{"total":18,"new":18},"blobs":{"total":34,"new":34,"stored_bytes":17306783}}
```

| Status | When |
|--------|------|
| `201` | Something new was stored (`created`), or the commit was batched (`accepted`, with `?wait=false`). |
| `200` | Everything was there already (`exists`): the archive is a repeat. |
| `400` | Not a usable archive: damaged, truncated, a digest, size or media type that does not match, no reference. The message says why. |
| `401` / `403` | Wrong API key / no API key configured on the server. |
| `409` | Every image in the archive is one an administrator deleted. |
| `413` | Larger than `Bento:MaxArchiveBytes`. |
| `503` | S3 is unavailable, or all upload slots stayed busy for `Bento:UploadQueueSeconds` (`Retry-After` is set). |

`tag_status` says what happened to each tag: `set` (it points to this image
now), `kept` (it did already), `newer` (a newer export of the tag wins),
`pinned`, `removed` (an administrator removed the tag), `incomplete` (blobs
are missing; the tag follows once they arrive) or `deleted`.

Uploads are idempotent and safe in parallel, on any instance: blobs that are
stored already are read and checked but not written again, so archives that
share base layers cost only their own layers.

### The archive format

An **OCI image layout** in a tar file, optionally gzipped:

```
oci-layout             {"imageLayoutVersion":"1.0.0"}
index.json             an OCI index: one descriptor per image, with its name
blobs/sha256/<hex>     every manifest, index, config and layer, byte for byte
```

* `index.json` names each image's full reference in an annotation of its
  descriptor. Bento reads, in this order:
  `io.github.linus-berg.bento.reference` (Bento's own: the full reference);
  `org.opencontainers.image.ref.name` when it is a full reference (as
  `skopeo copy ... oci-archive:<file>:<reference>` writes it);
  `io.containerd.image.name` (with `ref.name` as the tag, as `docker save`
  and `ctr export` write them). A reference without registry means Docker Hub
  (`nginx:1.27` is `docker.io/library/nginx:1.27`). A digest in the reference
  must be the descriptor's.
* `io.github.linus-berg.bento.exported` (RFC 3339, UTC) says when the image
  was taken from its registry. It orders several exports of a tag that moves.
  Without it, `org.opencontainers.image.created`, else the newest `created`
  of the image's configs, is used.
* Every platform of an index should be there; an index whose entries are
  partly missing is stored all the same (see [Partial images](#partial-images)).
* Manifests of any media type are stored as they are: OCI and Docker (schema
  2 and manifest lists, also schema 1), artifacts (Helm charts, signatures,
  SBOMs). The order of the tar entries does not matter; `index.json` may come
  last, after 50 GB of layers.

Tools that write it:

| Tool | Command | Notes |
|------|---------|-------|
| [scripts/mirror-images.sh](scripts/mirror-images.sh) | `scripts/mirror-images.sh nginx:1.27 ghcr.io/org/app@sha256:...` | bash + curl, any media type, every platform, with reference and export time; see below |
| [scripts/migrate-from-registry.py](scripts/migrate-from-registry.py) | `scripts/migrate-from-registry.py --source-url https://nexus.corp.example ...` | a whole registry with names like `docker.io/library/nginx` (a Nexus), uploaded as it is read; see [below](#migrating-from-a-registry-nexus) |
| skopeo | `skopeo copy --all --preserve-digests docker://<ref> oci-archive:<file>:<ref>` | **OCI media types only**: with `--preserve-digests`, skopeo refuses to write Docker manifest lists and schema 2 manifests into an OCI layout |
| crane | `crane pull --format=oci <ref> <dir> && tar -C <dir> -cf <file> .` | keeps Docker media types and every platform; writes no name, so upload with `?reference=<ref>` |
| ORAS | `oras copy <ref> --to-oci-layout <dir>:<tag>` then `tar` | `?reference=` as with crane |
| `docker save` | `docker save -o <file> <ref>` | Docker 25 and later write an OCI layout with names. With the containerd image store the archive has the whole index but only the local platform's content: a [partial image](#partial-images) |

Old `docker save` archives (`manifest.json`, `<id>/layer.tar` or
`<diffID>.tar` layers, `repositories`) are accepted too. They hold no
manifest, so Bento builds one (OCI, config as it is, uncompressed layers),
always the same way: the same file always gives the same digests, but they are
not the registry's (the config, and so the image ID, is). `RepoTags` names the
images.

`?reference=<full reference>` names the image of a one-image archive that
does not name it (or names it wrongly); `?tag=<tag>` keeps the repository the
archive names and sets the tag. Both are for scripts and migrations; archives
should carry their names.

### mirror-images.sh

```bash
scripts/mirror-images.sh                          # the images examples/ needs
scripts/mirror-images.sh nginx:1.27 quay.io/prometheus/node-exporter:v1.8.2
scripts/mirror-images.sh --file images.txt        # one reference per line
WITH_SIGNATURES=1 scripts/mirror-images.sh ghcr.io/org/app:1.0   # + cosign tags, referrers
scripts/mirror-images.sh --download-only nginx:1.27    # online: fill the cache
scripts/mirror-images.sh --upload-only                 # offline: upload the cache
```

It fetches through each registry's token flow, checks every blob against its
digest, keeps a download cache (`DOWNLOAD_DIR`, shared blobs, resumed
downloads) so that downloading and uploading can happen on different machines,
retries uploads, and exits non-zero when anything failed.

### Migrating archives from an S3 bucket

[scripts/migrate-from-s3.py](scripts/migrate-from-s3.py) copies every archive
below a prefix of another bucket into Bento, streaming each object from the
GET to the upload. It is resumable (an SQLite state file), checks the archive
digest Bento reports against the bytes read, and can be sharded over several
copies. For old `docker save` archives whose `RepoTags` lost the tag (saved
under the repository name only, so they say `:latest`) it takes the tag from
the object key (`<name>__COLON__<tag>.tar`, `__DOT__` for `.`) and uploads with
`?tag=`, so the repository still comes from the archive.

```bash
export AWS_ACCESS_KEY_ID=... AWS_SECRET_ACCESS_KEY=... BENTO_API_KEY=...
scripts/migrate-from-s3.py --source-url https://minio.corp.example:9000 \
  --source-bucket images --source-prefix docker-archive/ \
  --bento-url https://bento.corp.example --parallel 8
```

### Migrating from a registry (Nexus)

[scripts/migrate-from-registry.py](scripts/migrate-from-registry.py) copies a
registry that keeps images under their original names, such as a Nexus with
`nexus.corp.example/docker.io/library/nginx:1.27` and
`nexus.corp.example/nvcr.io/nvidia/pytorch:24.10-py3`, into Bento as
`docker.io/library/nginx:1.27` and `nvcr.io/nvidia/pytorch:24.10-py3`. It
lists every repository (`_catalog`, or `--repositories-file`) and every tag,
and streams each tag (every platform, byte for byte) from the registry API
straight into an upload; nothing is written to disk.

```bash
export SOURCE_PASSWORD=... BENTO_API_KEY=...
scripts/migrate-from-registry.py --source-url https://nexus.corp.example \
  --source-user migration --bento-url https://bento.corp.example \
  --parallel 4 --failures problems.tsv
```

* Names must start with their registry; others (`team/app`) are skipped and
  listed, unless `--default-registry docker.io` (or another) says where they
  belong. `--strip-prefix`, `--include` and `--exclude` select and rename.
* Blobs are sent once: images sharing layers with one sent before go without
  them, and a tag Bento has at the same digest goes as manifests only. When
  Bento reports anything missing, the image is sent again in full.
* What the registry lacks (an index's platforms that were never pushed) is
  left out; Bento stores the rest as [partial](#partial-images), listed as
  `incomplete`. Blobs that do not match their digests are reported as
  `broken`.
* The copies carry no export time, so Bento orders them by the images'
  creation times, and every archive exported later takes the tag
  (`--exported` sets a time instead).
* Resumable and safe to run again (an SQLite state file); `--relist` picks up
  tags added or moved since. `--bento-url` must be Bento's own name, not one
  of the registry names it answers as.

Logs in with Basic or the registry's token service (Nexus' Docker Bearer
Token Realm) using `--source-user` and `SOURCE_PASSWORD`. Tested against
distribution's registry with a login and against ghcr.io (tokens, blobs
redirected to another host), not against a Nexus itself.

### Large archives

One archive is one HTTP request, of up to `Bento:MaxArchiveBytes` (256 GiB by
default; Kestrel's usual 30 MB limit applies to every other endpoint). Blobs
are written to S3 while the request streams in, each as a multipart upload
(parts of at least 8 MiB, sized to stay below S3's 10,000 parts, several in
flight), and completed only when its digest matches. A blob that is stored
already is read past without being written.

* **Interrupted uploads** do not start from nothing: the blobs that were
  complete when the connection broke are stored, so the retry writes only the
  rest (it still sends every byte). The incomplete blob's multipart upload is
  aborted; uploads left by a crash are aborted by garbage collection.
* **Memory** per upload is the parts in flight (`Ingest:PartParallelism` ×
  part size, 32 MiB by default for layers up to 70 GB) plus at most
  `Ingest:SmallBlobMegabytes` of small blobs; `MaxConcurrentUploads` uploads
  run at a time.
* **Disk**: none, except for layers of old `docker save` files named
  `<id>/layer.tar`, which are spooled to `/tmp` while they are hashed.
* **Timeouts**: the response comes when the whole archive is processed.
  Bento lifts Kestrel's minimum request data rate for uploads; give reverse
  proxies and load balancers room as well, for example nginx:

  ```nginx
  location /bento/v1/archives {
      proxy_pass http://bento;
      client_max_body_size 0;
      proxy_request_buffering off;
      proxy_read_timeout 4h;
      proxy_send_timeout 4h;
  }
  location / {
      proxy_pass http://bento;
      proxy_buffering off;          # stream blobs
      proxy_read_timeout 1h;
  }
  ```

### Partial images

An index whose entries are not all there (`docker save` from Docker's
containerd store, or an archive that leaves out blobs sent before) is stored
anyway, listed under `incomplete` in the answer. Its available platforms can
be pulled; missing ones answer `MANIFEST_UNKNOWN`. A manifest whose blobs are
missing is stored but not tagged until they arrive. When a later archive (for
any repository) brings what is missing, the waiting repositories complete
themselves.

## Tags and arrival order

Tags move upstream: `nginx:latest` today is another image than last month.
Bento derives every tag from the archives present, never from the order they
arrived in:

1. A tag points to the image of its **newest export**: the export time in the
   archive (see above), ties (and archives without a time) broken by the
   larger digest. An older export arriving after a newer one changes nothing;
   one archive with the tag rolled back upstream moves it back.
2. Only usable images count: those whose blobs are all there.
3. A **pinned** tag points to the image an administrator chose.
4. A **removed** tag stays removed until an export newer than the removal
   arrives.

Every manifest ever uploaded stays pullable by digest after its tag moved on.
`GET /bento/v1/repositories/<registry>/<repository>` shows each tag's history:
every digest it was exported with, first and last export time and arrival
time. Arrival times are the only "push dates" Bento knows.

## Administration

All of these need the API key.

```bash
B=https://bento.corp.example/bento/v1; H="Authorization: Bearer $BENTO_API_KEY"

curl -s "$B/repositories/docker.io/library/nginx"                  # tags, history, manifests
curl -X PUT -H "$H" -d '{"digest":"sha256:..."}' "$B/repositories/docker.io/library/nginx/tags/stable"   # pin
curl -X DELETE -H "$H" "$B/repositories/docker.io/library/nginx/tags/stable/pin"   # unpin
curl -X DELETE -H "$H" "$B/repositories/docker.io/library/nginx/tags/latest"       # remove a tag
curl -X DELETE -H "$H" "$B/repositories/docker.io/library/nginx/manifests/sha256:..."   # delete a manifest
curl -X DELETE -H "$H" "$B/repositories/docker.io/library/nginx/manifests/sha256:...?remember=false"
curl -X POST -H "$H" "$B/gc"                     # garbage collection, dry run
curl -X POST -H "$H" "$B/gc?dry_run=false"       # ... for real
curl -s "$B/gc"                                  # the last report
curl -X POST -H "$H" "$B/rebuild?scope=catalog"  # or scope=documents
```

* **Deleting a manifest** deletes the index entries nothing else in the
  repository refers to, and every tag pointing at them (the tag falls back to
  the next newest export). The deletion is remembered: uploading the same
  archive again does not bring the image back (409). `?remember=false`
  forgets a deletion, so the image can be uploaded again.
* **Garbage collection** removes blobs and manifests no repository refers to:
  mark from every repository document (and acknowledged, not yet committed
  uploads), sweep `blobs/` and `manifests/`. Objects younger than
  `Gc:GraceHours` (24) are kept, because an upload stores blobs before the
  manifests that refer to them; repositories committed during the run are
  read again before each batch is deleted. It also aborts multipart uploads
  older than `Gc:AbandonedUploadHours`. Run a dry run first; the report lists
  what would go, and referenced blobs that are missing.
* **Rebuilds** recover from lost or damaged state: `catalog` reloads the
  in-memory catalog from the repository documents and writes a new snapshot;
  `documents` derives every repository document again from its records first.
  Progress is in `/health`.

## HTTP API

The registry side follows the OCI distribution spec and Docker's registry API
V2, read only:

| Method | Path | Answer |
|--------|------|--------|
| GET, HEAD | `/v2/` | `200 {}`, `Docker-Distribution-API-Version: registry/2.0`, no challenge |
| GET, HEAD | `/v2/<name>/manifests/<tag or digest>` | the stored bytes; `Content-Type`, `Content-Length`, `Docker-Content-Digest`, `ETag`; `304` for `If-None-Match` |
| GET, HEAD | `/v2/<name>/blobs/<digest>` | streamed from S3, `Range` (206), `Cache-Control: max-age=31536000`, `ETag` |
| GET | `/v2/<name>/tags/list?n=&last=` | sorted; `Link: <...>; rel="next"` when there are more |
| GET | `/v2/<name>/referrers/<digest>?artifactType=` | an OCI index of the manifests whose `subject` is the digest (`OCI-Filters-Applied`) |
| GET | `/v2/_catalog?n=&last=` | the host's repositories (every one, with its registry, on other host names) |
| POST, PUT, PATCH, DELETE | `/v2/...` | `403 DENIED` "this registry is a read-only mirror" |
| GET | `/v1/search?q=&n=&page=` | `docker search` (Docker Hub's format) |
| GET, POST | `/token`, `/v2/token`, `/v2/auth`, `/service/token` | an (unchecked) anonymous token |

Content negotiation follows each registry: for Docker Hub, the stored manifest
whatever the client accepts (as Docker Hub does); for the others, the rules of
the distribution registry (as ghcr.io does): an OCI manifest or index only for
a client that accepts it (else `404 MANIFEST_UNKNOWN` "OCI index found, but
accept header does not support OCI indexes"), and for a Docker manifest list
fetched by tag by a client that does not accept lists, its `linux/amd64`
image. Nothing is ever converted. `Bento:Registries:<n>:Accept` chooses
`STORED` or `NEGOTIATE` per registry.

Errors have the registries' shape, answered from memory:
`{"errors":[{"code":"MANIFEST_UNKNOWN","message":"manifest unknown","detail":"unknown tag=x"}]}`
(`NAME_UNKNOWN`, `MANIFEST_UNKNOWN`, `BLOB_UNKNOWN`, `DIGEST_INVALID`,
`NAME_INVALID`, `PAGINATION_NUMBER_INVALID`, `DENIED`). Unknown repositories
answer `404 NAME_UNKNOWN` (Docker Hub answers 401 there). Paths no endpoint
handles are logged.

Bento's own API:

| Method | Path | Key | Purpose |
|--------|------|-----|---------|
| PUT, POST | `/bento/v1/archives?reference=&tag=&wait=` | yes | upload an archive |
| GET | `/bento/v1/repositories?registry=` | no | repositories with counts |
| GET | `/bento/v1/repositories/<registry>/<repository>` | no | tags with history, manifests, missing content |
| PUT | `/bento/v1/repositories/<...>/tags/<tag>` | yes | pin a tag (`{"digest":"sha256:..."}`) |
| DELETE | `/bento/v1/repositories/<...>/tags/<tag>[/pin]` | yes | remove a tag / its pin |
| DELETE | `/bento/v1/repositories/<...>/manifests/<digest>?remember=` | yes | delete a manifest |
| POST, GET | `/bento/v1/gc?dry_run=` | yes / no | start garbage collection / its last report |
| POST | `/bento/v1/rebuild?scope=catalog\|documents` | yes | rebuild |
| POST | `/bento/v1/recheck` | yes | let repositories missing content look again |
| GET | `/health`, `/health/ready` | no | version, counts, counters, last GC; `503` while loading |

[Bento.Api/Bento.Api.http](Bento.Api/Bento.Api.http) has ready-made requests.

## Configuration

Settings come from `appsettings.json` or environment variables (`__` for
`:`).

| Setting | Default | Meaning |
|---------|---------|---------|
| `Bento__ApiKey`, `Bento__ApiKeys__0`, ... | none | API keys for uploads and administration (`Authorization: Bearer` or `X-Api-Key`, compared in constant time). None: uploads are disabled (warned at startup). |
| `Bento__Registries__<n>__Name` / `__Aliases__<m>` / `__Accept` | the eight registries above; Docker Hub with aliases `registry-1.docker.io`, `index.docker.io`, `auth.docker.io` and `STORED` | registries Bento answers for |
| `Bento__DefaultRegistry` | `docker.io` | registry for other host names when the path names none |
| `Bento__MaxArchiveBytes` | 274877906944 (256 GiB) | largest upload |
| `Bento__MaxUnpackedBytes` | 549755813888 (512 GiB) | largest unpacked size of a gzipped archive |
| `Bento__MaxConcurrentUploads` / `__UploadQueueSeconds` | 4 / 600 | uploads at a time; how long others wait before a 503 |
| `Bento__Ingest__PartParallelism` / `__SmallBlobMegabytes` | 4 / 64 | parts in flight per blob; small blobs held per upload |
| `Bento__Ingest__BatchDelayMilliseconds` / `__BusyWindowMilliseconds` / `__RecoverAfterSeconds` | 500 / 2000 / 60 | group commit of bulk uploads (`?wait=false`); recovery of acknowledged uploads |
| `Bento__ManifestCacheMegabytes` | 256 | manifests kept in memory |
| `Bento__BlobCacheMegabytes` / `__BlobCacheMaxKilobytes` | 256 / 1024 | small blobs (configs) kept in memory |
| `Bento__Blobs__RedirectMinBytes` / `__RedirectExpiryMinutes` | 0 (off) / 60 | answer blobs of at least this size with a redirect to a presigned S3 URL (clients must then reach and trust S3) |
| `Bento__Sync__PollIntervalSeconds` | 5 | how often other instances' changes are picked up |
| `Bento__Sync__SnapshotIntervalMinutes` / `__ChangeRetentionHours` / `__RecheckIntervalMinutes` / `__RebuildParallelism` | 15 / 24 / 10 / 32 | catalog snapshots, change log retention, rechecks of missing content, rebuild reads in parallel |
| `Bento__Gc__GraceHours` / `__AbandonedUploadHours` | 24 / 24 | garbage collection |
| `Bento__LogRequests` | true | one log line per request (switch off for very high request rates) |
| `Storage__ServiceUrl` | empty (AWS) | S3 endpoint, e.g. `https://minio.corp.example:9000` |
| `Storage__Bucket` / `__Prefix` / `__Region` | `bento` / empty / `us-east-1` | where everything lives |
| `Storage__AccessKey` / `__SecretKey` | empty (default AWS credential chain) | static credentials |
| `Storage__ForcePathStyle` | true | path style URLs (MinIO and most others) |
| `Storage__ConditionalWrites` | true | `If-Match` / `If-None-Match` on writes; needed for several instances |
| `Storage__CreateBucket` | true | create the bucket at startup |
| `Storage__UseChunkEncoding` | true | `aws-chunked` payload signing (switch off for stores that do not support it) |
| `Storage__MaxErrorRetry` | 3 | the S3 client's own retries (Bento retries transient failures a few more times) |
| `ASPNETCORE_Kestrel__Certificates__Default__Path` / `__KeyPath` | none | TLS certificate and key (PEM) |
| `SSL_CERT_DIR` | system | e.g. `/etc/ssl/certs:/certs/ca` to trust the CA of your S3 endpoint without rebuilding the image |

TLS certificates of the S3 endpoint are checked against the OS trust store.
Either bake the CA into the image (`COPY ca.crt /usr/local/share/ca-certificates/`
and `RUN update-ca-certificates`, see the Dockerfile), or mount it and set
`SSL_CERT_DIR` as above.

## How it works

Everything lives in one bucket:

```
blobs/sha256/<hex>                           layers and configs, byte for byte, shared by everything
manifests/sha256/<hex>                       manifests and indexes, byte for byte (Content-Type = media type)
records/<registry>/<repository>/@<id>.json.gz      what each archive brought; administrator changes
repositories/<registry>/<repository>/@document.json.gz   the repository: manifests, tags, history
pending/<registry>/<repository>/@<id>        uploads acknowledged but not committed yet
catalog/snapshot.bin.gz                      the in-memory catalog, for fast starts
changes/<ticks>-<instance>-r-<repository>    change log between instances
gc/lock, gc/report.json                      garbage collection
```

**Ingestion** reads the archive once, from start to end. Each blob is
streamed into an S3 multipart upload under its digest while it is hashed;
small ones (configs, manifests) are held in memory until the manifests are
known. When the tar ends (its end marker is required, so truncated uploads are
caught) the manifests are walked from `index.json`: every size, digest and
media type is checked, and every blob is found in the archive or in S3. Then
the manifests are written, one immutable **record** per repository, and the
change is **committed**: the repository document is read, the record applied,
the tags resolved, and the document written back with `If-Match`. A lost race
with another instance is retried; changes to one repository that arrive close
together are committed together.

**The repository document** is a pure function of the repository's records:
archive records merge by taking minimums and maximums (first and last export,
first and last arrival), so their order does not matter; administrator
changes apply in the order they were made. `rebuild?scope=documents` derives
the documents again from the records.

**The catalog** keeps every repository in memory in a compact form (sorted
digest arrays, tags, the numbers of the blobs its manifests use, referrers,
missing content), loaded from the snapshot at startup. Instances write a
change log entry for each commit and poll the log, so they see each other's
uploads within seconds. While an instance loads, it answers from the
repository documents in S3.

**Pulls**: tags, manifests' metadata, `HEAD` requests, blob permissions and
unknown names are answered from memory. Manifest bodies come from an LRU cache
(content addressed, never revalidated; concurrent misses share one S3 read).
Blobs are streamed from S3 in one request each, ranges included. When S3
drops a connection in the middle of a blob, Bento asks for the rest from
where it stopped (up to five failed attempts in a row), so the client's
download carries on.

## Operations

* **Several instances** can run against one bucket behind a load balancer;
  conditional writes keep them consistent. MinIO and RustFS were verified
  (two instances, parallel uploads into one repository, the write races were
  hit and retried); AWS S3 supports them too. Check yours the same way, then
  look for `conflicts` in `/health`. With `Storage__ConditionalWrites=false`, run one
  instance.
* **Memory** is sized by the number of repositories, tags and manifests (about
  600 MB for 50,000 / 2 million / 5 million), plus the caches, plus uploads ×
  parts in flight × part size.
* **Incomplete multipart uploads** (left by an instance that stopped in the
  middle of a blob) are aborted by garbage collection after
  `Gc:AbandonedUploadHours`. MinIO also removes stale uploads by itself (after
  24 hours by default); on AWS, a lifecycle rule
  (`AbortIncompleteMultipartUpload`) does the same.
* **Many nodes pulling one large layer** read it from S3 once per request,
  through Bento. When S3 can be reached by the nodes, `Blobs:RedirectMinBytes`
  sends them to presigned S3 URLs instead (the nodes then need to trust S3's
  certificate, and the URL's host must resolve for them).
* **Timeouts**: Kestrel cuts responses that stall below 240 bytes/s for 5 s
  and idle keep-alive connections after 130 s. Load balancers in front need
  generous idle timeouts for multi-gigabyte layers.
* **Monitoring**: `/health` has counts, cache and S3 counters (requests and
  bytes), commits and write races, the last garbage collection, and rebuild
  progress; `/health/ready` answers 503 until the catalog is loaded.

## Performance

Measured on a 12-core laptop (Intel Core Ultra 7 265U, which shared its CPU
with other work during the runs), with MinIO in a container:

| What | Result |
|------|--------|
| Catalog of 50,000 repositories, 2,000,000 tags, 5,000,000 manifests, 1,700,000 blobs (15 million blob references) | 586 MB managed heap; snapshot 298 MB, written in 12 s, loaded in 10-12 s; Bento ready 13 s after start, 860 MB RSS |
| Lookup of repository, tag, manifest and blob (in memory) | 1.9 µs |
| `HEAD` by tag over HTTP, 64 clients, at that size | 9,700 requests/s, p50 4.8 ms, p99 25-29 ms |
| Ingestion pipeline (tar, SHA-256 of archive and blobs, multipart), 107 GB archive of 5 × 20 GiB layers, `index.json` last | 795 MB/s, 124 MB peak RSS, 12,800 parts |
| The same over HTTP into MinIO | limited by Kestrel's request reading on this machine (88-125 MB/s on loopback, the same with Bento as with an empty handler) |
| Upload cut at 90 % of a 64 GB archive (3 × 20 GiB), then sent again | the two complete layers stayed stored, no multipart upload was left over; the retry read all 64 GB but wrote only the missing 21.5 GB |
| Pull of one 20 GiB layer, 1 client checking the digest | 21.5 GB in 448 s, 48 MB/s for the single stream; digest matches |
| The same layer, 8 clients at once | 172 GB in 523 s, 329 MB/s together, 168 MB peak RSS; MinIO dropped one connection, Bento resumed it and no client noticed |
| Range resume of that layer (first 90 %, then the rest) | `206` answers, the joined download has the right digest |

## Differences from the real registries

* **Tags are as of their export.** A tag shows what it pointed to when the
  newest archive with it was made, not what it points to upstream now.
* **Push dates are arrival times**, the only dates Bento knows (shown in the
  repository API).
* **Read only**: pushes and deletes through the registry API are refused;
  images arrive as archives.
* **Anonymous, no accounts, no rate limits.** Credentials clients send are
  ignored; `docker login` succeeds.
* **Unknown repositories answer 404 `NAME_UNKNOWN`** (Docker Hub answers 401).
* **Blobs are streamed by Bento** (the registries redirect to CDNs), unless
  presigned redirects are configured.
* **sha256 only.** Archives with other digest algorithms are refused.
* **`docker search`** finds repository names; stars and pull counts are 0 and
  descriptions come from the images' annotations, when present.
* **Signatures**: key-based verification (`cosign verify --key ...
  --insecure-ignore-tlog`, `verify-attestation`, `tree`, `download
  signature`) works offline for signatures stored as cosign tags
  (`sha256-<hex>.sig`, `.att`, `.sbom`), which are ordinary tags to Bento.
  Manifests with a `subject` are listed by the referrers API as well. Keyless
  verification needs Sigstore's Fulcio, Rekor and TUF services, which are not
  reachable offline; so does checking the transparency log. Docker Content
  Trust (Notary v1) is not available.
* **Old `docker save` archives** get digests of their own (see above).
* **Helm** repositories over HTTP (`index.yaml`) are not served; OCI charts
  are.

## Development

```bash
dotnet build Bento.sln
dotnet test Bento.Tests
dotnet run --project Bento.Api     # http://127.0.0.1:5080, MinIO from appsettings.Development.json
```

The tests run Bento in-process on an in-memory S3 fake with ETags,
conditional and multipart writes and ordered listings, including several
instances sharing one store. Code style is set in `Bento.sln.DotSettings`
(format with `jb cleanupcode`, lines up to 80 columns).

### Releases

Publishing a GitHub release `vX.Y.Z` runs the tests, builds the
`linux/amd64` image and pushes `ghcr.io/linus-berg/bento/api` as `X.Y.Z`,
`X.Y`, `X` (from 1.0.0) and `latest` (not for pre-releases). The package
takes the repository's visibility when it is first pushed: public here, so
anyone can pull it.

The logo is made by [assets/make-logo.py](assets/make-logo.py).
