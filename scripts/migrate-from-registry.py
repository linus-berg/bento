#!/usr/bin/env python3
"""Copies every image of a registry that keeps images under their original
names into Bento, under those names (one-time migration).

A Nexus (or any registry) holding

    nexus.corp.example/docker.io/library/nginx:1.27
    nexus.corp.example/nvcr.io/nvidia/pytorch:24.10-py3
    nexus.corp.example/ghcr.io/org/app:v2

ends up in Bento as docker.io/library/nginx:1.27,
nvcr.io/nvidia/pytorch:24.10-py3 and ghcr.io/org/app:v2: pulled from Bento
as `nginx:1.27`, `nvcr.io/nvidia/pytorch:24.10-py3`, and so on.

    export SOURCE_PASSWORD=... BENTO_API_KEY=...
    scripts/migrate-from-registry.py \\
        --source-url https://nexus.corp.example --source-user migration \\
        --bento-url https://bento.corp.example --parallel 4

It lists every repository (the registry's _catalog, or --repositories-file
when the catalog is not available) and every tag, and copies each tag with
the registry API: the manifest, every platform of an index, and every blob,
byte for byte, so every digest stays the upstream one. Each image is
streamed straight from the registry into an upload to Bento (an OCI image
layout archive with the full reference in index.json); nothing is written
to disk.

- Names must start with the original registry (docker.io/..., nvcr.io/...).
  Others (e.g. team/app) are skipped and listed, unless --default-registry
  says which registry they belong to. --strip-prefix removes a leading part
  first (mirror/docker.io/library/nginx -> docker.io/library/nginx).
- Blobs are sent once: an image whose layers went to Bento with an earlier
  image is sent without them (the state file remembers what was sent). Bento
  says when an image is then incomplete (the blobs were removed since), and
  the image is sent again in full.
- A tag Bento already has at the same digest is sent without blobs (a few
  KB of manifests); only if Bento lacks some of them is it sent in full.
- Content the registry does not have (platforms of an index never pushed,
  missing blobs) is left out; Bento stores the rest and lists the image as
  incomplete ("incomplete" here). A later archive with the missing content
  completes it. Non-distributable (foreign) layers are never copied.
- The export time: these copies carry none, so Bento orders them by the
  image's creation time. Every archive exported later (from the real
  registry) is newer and takes the tag. --exported gives them a time
  instead.

Resumable: progress is kept in an SQLite file (--state). Stop it at any time
(Ctrl-C finishes the uploads in flight, a second Ctrl-C quits at once) or let
it crash, and run the same command again: it continues where it stopped.
--relist lists everything again and copies tags that are new or moved since
(unchanged tags cost one manifest request).

Every upload is checked: the SHA-256 of the bytes sent must match the archive
digest Bento reports, and Bento checks every blob and manifest against its
digest. Images Bento rejects, that an administrator deleted, or whose copy
in the registry is broken (a blob that does not match its digest) are
recorded and listed with --failures; --relist tries them again. Transient
errors are retried, and what still failed is retried on the next run.

--bento-url must be Bento's own name (e.g. https://bento.corp.example), not
one of the registry names it answers as: images are looked up as
/v2/docker.io/library/nginx/..., which only means docker.io's nginx on a
host name that is not a registry's.

Needs Python 3.9+ and nothing outside the standard library. Logs in with
--source-user / --source-password (Basic, or a token from the registry's
token service, e.g. Nexus' Docker Bearer Token Realm); anonymous otherwise.
TLS certificates are checked against the system trust store unless
--source-ca-file / --bento-ca-file is given.

Settings can also come from the environment: SOURCE_URL, SOURCE_USER,
SOURCE_PASSWORD, BENTO_URL (comma separated), BENTO_API_KEY.

Exit codes: 0 every image is in Bento, 1 some were rejected, incomplete,
conflict or failed (see --failures) or the run was interrupted, 2 it could
not run at all (settings, credentials, connection).
"""

import argparse
import base64
import datetime
import hashlib
import http.client
import json
import os
import queue
import random
import re
import signal
import sqlite3
import ssl
import sys
import threading
import time
import urllib.parse
from dataclasses import dataclass, field
from typing import Dict, Iterator, List, Optional, Set, Tuple

USER_AGENT = "bento-registry-migration/1.0"
BLOCK = 1024 * 1024
RETRYABLE_HTTP = {408, 425, 429, 500, 502, 503, 504}
REDIRECTS = {301, 302, 303, 307, 308}
MAX_MANIFEST = 4 * 1024 * 1024
MAX_MANIFESTS = 1000
MAX_DEPTH = 8
ACCEPT = ",".join([
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
    "application/vnd.docker.distribution.manifest.v1+prettyjws",
    "application/vnd.docker.distribution.manifest.v1+json",
])
OCI_INDEX = "application/vnd.oci.image.index.v1+json"
OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
SCHEMA1 = "application/vnd.docker.distribution.manifest.v1+prettyjws"
NON_DISTRIBUTABLE = (
    "application/vnd.docker.image.rootfs.foreign.diff.tar.gzip",
    "application/vnd.oci.image.layer.nondistributable.v1.tar",
    "application/vnd.oci.image.layer.nondistributable.v1.tar+gzip",
    "application/vnd.oci.image.layer.nondistributable.v1.tar+zstd",
)
REFERENCE = "io.github.linus-berg.bento.reference"
EXPORTED = "io.github.linus-berg.bento.exported"
REF_NAME = "org.opencontainers.image.ref.name"
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
# Statuses that need no more work.
DONE = ("added", "present", "unchanged", "incomplete", "conflict", "rejected",
        "broken", "missing", "skipped")
SCHEMA = """
CREATE TABLE IF NOT EXISTS repositories (
    name TEXT PRIMARY KEY,
    target TEXT,
    listed INTEGER NOT NULL DEFAULT 0,
    tags INTEGER,
    message TEXT
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS images (
    reference TEXT PRIMARY KEY,
    source TEXT NOT NULL,
    tag TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    digest TEXT,
    attempts INTEGER NOT NULL DEFAULT 0,
    http_status INTEGER,
    tag_status TEXT,
    message TEXT,
    bytes INTEGER NOT NULL DEFAULT 0,
    updated REAL
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS images_todo ON images (reference)
    WHERE status IN ('pending', 'failed', 'recheck');
CREATE TABLE IF NOT EXISTS blobs (
    digest TEXT PRIMARY KEY
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS meta (
    name TEXT PRIMARY KEY,
    value TEXT
) WITHOUT ROWID;
"""


class Transient(Exception):
    """Worth trying again (network trouble, 5xx, timeouts)."""


class Fatal(Exception):
    """The migration cannot continue (credentials, API key, settings)."""


class Broken(Exception):
    """The source's copy of this image is unusable; trying again won't help."""


@dataclass(frozen=True)
class Item:
    reference: str
    source: str
    tag: str
    status: str
    digest: Optional[str]


@dataclass
class Result:
    reference: str
    status: str
    attempts: int = 0
    digest: Optional[str] = None
    http_status: Optional[int] = None
    tag_status: Optional[str] = None
    message: Optional[str] = None
    bytes: int = 0
    sent_blobs: List[str] = field(default_factory=list)


class Endpoint:
    """Where to connect: scheme, host and TLS settings of a base URL."""

    def __init__(self, url: str, ca_file: Optional[str], timeout: float):
        parts = urllib.parse.urlsplit(url.rstrip("/"))
        if parts.scheme not in ("http", "https") or not parts.hostname:
            raise Fatal(f"not an http(s) URL: {url}")
        self.url = url.rstrip("/")
        self.https = parts.scheme == "https"
        self.netloc = parts.netloc
        self.hostname = parts.hostname
        self.port = parts.port or (443 if self.https else 80)
        self.base_path = parts.path.rstrip("/")
        self.timeout = timeout
        self.ca_file = ca_file
        self.context = ssl.create_default_context(cafile=ca_file) if self.https else None

    def connect(self) -> http.client.HTTPConnection:
        if self.https:
            return http.client.HTTPSConnection(
                self.hostname, self.port, timeout=self.timeout,
                context=self.context, blocksize=BLOCK)
        return http.client.HTTPConnection(
            self.hostname, self.port, timeout=self.timeout, blocksize=BLOCK)


class Connection:
    """One keep-alive connection, opened again after an error."""

    def __init__(self, endpoint: Endpoint):
        self.endpoint = endpoint
        self.connection: Optional[http.client.HTTPConnection] = None

    def get(self) -> http.client.HTTPConnection:
        if self.connection is None:
            self.connection = self.endpoint.connect()
        return self.connection

    def close(self) -> None:
        if self.connection is not None:
            self.connection.close()
        self.connection = None


def parse_challenge(header: str) -> Tuple[str, Dict[str, str]]:
    scheme, _, rest = header.strip().partition(" ")
    params = {key.lower(): value for key, value in
              re.findall(r'(\w+)="([^"]*)"', rest)}
    return scheme.lower(), params


class Source:
    """The registry API of the source, with Basic or token authentication.
    Shared by the workers; each worker brings its own connection."""

    def __init__(self, endpoint: Endpoint, user: Optional[str], password: Optional[str]):
        self.endpoint = endpoint
        self.basic = None
        if user:
            self.basic = "Basic " + base64.b64encode(
                f"{user}:{password or ''}".encode()).decode()
        self.lock = threading.Lock()
        self.scheme: Optional[str] = None
        self.realm: Optional[Tuple[str, Optional[str]]] = None
        self.tokens: Dict[str, str] = {}

    def authorization(self, scope: str) -> Optional[str]:
        with self.lock:
            scheme, realm, token = self.scheme, self.realm, self.tokens.get(scope)
        if scheme == "basic":
            return self.basic
        if scheme == "bearer":
            if token is None and realm is not None:
                token = self.fetch_token(realm[0], realm[1], scope)
            return token
        return None

    def challenged(self, header: str, scope: str) -> None:
        scheme, params = parse_challenge(header)
        if scheme == "basic":
            if not self.basic:
                raise Fatal("the registry asks for a login (--source-user, --source-password)")
            with self.lock:
                self.scheme = "basic"
            return
        if scheme == "bearer" and params.get("realm"):
            realm = (params["realm"], params.get("service"))
            with self.lock:
                self.scheme, self.realm = "bearer", realm
                self.tokens.pop(scope, None)
            self.fetch_token(realm[0], realm[1], scope)
            return
        raise Fatal(f"unsupported authentication challenge: {header!r}")

    def fetch_token(self, realm: str, service: Optional[str], scope: str) -> str:
        params = {"scope": scope}
        if service:
            params["service"] = service
        endpoint = Endpoint(realm, self.endpoint.ca_file, self.endpoint.timeout)
        query = urllib.parse.urlencode(params)
        path = urllib.parse.urlsplit(realm).path or "/"
        headers = {"User-Agent": USER_AGENT}
        if self.basic:
            headers["Authorization"] = self.basic
        connection = endpoint.connect()
        try:
            connection.request("GET", f"{path}?{query}", headers=headers)
            response = connection.getresponse()
            body = response.read()
        except (OSError, http.client.HTTPException) as ex:
            raise Transient(f"token service {realm}: {ex}") from ex
        finally:
            connection.close()
        if response.status in (401, 403):
            raise Fatal(f"the token service refused the login (HTTP {response.status})")
        if response.status != 200:
            raise classify(response.status, f"token service {realm}")
        try:
            answer = json.loads(body)
            token = "Bearer " + (answer.get("token") or answer["access_token"])
        except (ValueError, KeyError, TypeError) as ex:
            raise Fatal(f"the token service answered without a token: {body[:200]!r}") from ex
        with self.lock:
            self.tokens[scope] = token
        return token

    def request(self, connection: Connection, method: str, path: str, scope: str,
                accept: Optional[str] = None
                ) -> Tuple[http.client.HTTPResponse, Optional[Connection]]:
        """Sends a request, logging in when challenged and following
        redirects (to other hosts without credentials). Returns the response
        and, after a redirect, the connection it came on (close it after
        reading)."""
        for _ in range(3):
            headers = {"User-Agent": USER_AGENT}
            if accept:
                headers["Accept"] = accept
            authorization = self.authorization(scope)
            if authorization:
                headers["Authorization"] = authorization
            try:
                connection.get().request(method, self.endpoint.base_path + path,
                                         headers=headers)
                response = connection.get().getresponse()
            except ssl.SSLCertVerificationError as ex:
                raise Fatal(f"TLS certificate of the registry: {ex} "
                            "(add its CA with --source-ca-file)") from ex
            except (OSError, http.client.HTTPException) as ex:
                connection.close()
                raise Transient(f"{method} {path}: {type(ex).__name__}: {ex}") from ex
            if response.status == 401:
                challenge = response.getheader("WWW-Authenticate", "")
                response.read()
                if authorization and authorization == self.authorization(scope) and \
                        self.scheme == "basic":
                    raise Fatal("the registry refused the login (HTTP 401)")
                self.challenged(challenge, scope)
                continue
            if response.status in REDIRECTS:
                location = response.getheader("Location")
                response.read()
                if not location:
                    raise Transient(f"{method} {path}: redirect without Location")
                return self.follow(method, path, location, accept)
            return response, None
        refused = f"the registry refuses {scope} (HTTP 401)"
        raise Fatal(refused) if scope.startswith("registry:") else Broken(refused)

    def follow(self, method: str, path: str, location: str, accept: Optional[str]
               ) -> Tuple[http.client.HTTPResponse, Optional[Connection]]:
        url = urllib.parse.urljoin(self.endpoint.url + path, location)
        for _ in range(5):
            parts = urllib.parse.urlsplit(url)
            endpoint = Endpoint(f"{parts.scheme}://{parts.netloc}",
                                self.endpoint.ca_file, self.endpoint.timeout)
            headers = {"User-Agent": USER_AGENT}
            if accept:
                headers["Accept"] = accept
            # Credentials stay with the registry, never sent to other hosts.
            if parts.netloc == self.endpoint.netloc and self.basic and self.scheme == "basic":
                headers["Authorization"] = self.basic
            connection = Connection(endpoint)
            try:
                target = parts.path + (f"?{parts.query}" if parts.query else "")
                connection.get().request(method, target, headers=headers)
                response = connection.get().getresponse()
            except (OSError, http.client.HTTPException) as ex:
                connection.close()
                raise Transient(f"{method} {path} (redirected): {ex}") from ex
            if response.status in REDIRECTS and response.getheader("Location"):
                url = urllib.parse.urljoin(url, response.getheader("Location"))
                response.read()
                connection.close()
                continue
            return response, connection
        raise Transient(f"{method} {path}: too many redirects")

    def get_json(self, connection: Connection, path: str, scope: str
                 ) -> Tuple[Optional[dict], Optional[str]]:
        """A JSON document and the next page (from the Link header);
        (None, None) when it does not exist."""
        response, extra = self.request(connection, "GET", path, scope)
        try:
            body = response.read()
            if response.status == 404:
                return None, None
            if response.status != 200:
                raise classify(response.status, f"GET {path}: {body[:200]!r}")
            try:
                document = json.loads(body)
            except ValueError as ex:
                raise Transient(f"GET {path}: not JSON") from ex
            return document, next_page(response.getheader("Link"))
        except (OSError, http.client.HTTPException) as ex:
            connection.close()
            raise Transient(f"GET {path}: {ex}") from ex
        finally:
            if extra is not None:
                extra.close()

    def manifest(self, connection: Connection, name: str, reference: str
                 ) -> Optional[Tuple[bytes, str]]:
        """A manifest's bytes and media type, or None when it does not exist."""
        path = f"/v2/{name}/manifests/{reference}"
        response, extra = self.request(connection, "GET", path,
                                       f"repository:{name}:pull", ACCEPT)
        try:
            if response.status == 404:
                response.read()
                return None
            if response.status != 200:
                raise classify(response.status,
                               f"manifest {name}:{reference}: {response.read(200)!r}")
            body = response.read(MAX_MANIFEST + 1)
            if len(body) > MAX_MANIFEST:
                connection.close()
                raise Broken(f"the manifest {name}:{reference} is larger than 4 MiB")
            response.read()
            return body, media_type_of(body, response.getheader("Content-Type"))
        except (OSError, http.client.HTTPException) as ex:
            connection.close()
            raise Transient(f"manifest {name}:{reference}: {ex}") from ex
        finally:
            if extra is not None:
                extra.close()

    def blob(self, connection: Connection, name: str, digest: str
             ) -> Tuple[Optional[http.client.HTTPResponse], Optional[Connection]]:
        """Starts reading a blob; (None, None) when the registry lacks it."""
        response, extra = self.request(connection, "GET", f"/v2/{name}/blobs/{digest}",
                                       f"repository:{name}:pull")
        if response.status == 404:
            response.read()
            if extra is not None:
                extra.close()
            return None, None
        if response.status != 200:
            message = response.read(200)
            if extra is not None:
                extra.close()
            raise classify(response.status, f"blob {digest} of {name}: {message!r}")
        return response, extra


def next_page(link: Optional[str]) -> Optional[str]:
    if not link:
        return None
    match = re.search(r'<([^>]+)>\s*;\s*rel="?next"?', link)
    return match.group(1) if match else None


def media_type_of(body: bytes, content_type: Optional[str]) -> str:
    try:
        document = json.loads(body)
    except ValueError as ex:
        raise Broken("a manifest is not JSON") from ex
    if not isinstance(document, dict):
        raise Broken("a manifest is not a JSON object")
    declared = document.get("mediaType")
    if isinstance(declared, str) and declared:
        return declared
    if document.get("schemaVersion") == 1:
        return SCHEMA1
    header = (content_type or "").split(";")[0].strip()
    if header and header not in ("application/json", "application/octet-stream"):
        return header
    return OCI_INDEX if "manifests" in document else OCI_MANIFEST


def classify(status: int, message: str) -> Exception:
    if status in (401, 403):
        return Broken(f"access denied (HTTP {status}) {message}")
    if status in RETRYABLE_HTTP or status >= 500:
        return Transient(f"HTTP {status} {message}")
    return Broken(f"HTTP {status} {message}")


def target_name(name: str, strip_prefix: str, default_registry: Optional[str]
                ) -> Optional[str]:
    """The name in Bento for a source repository, or None to skip it."""
    if strip_prefix:
        if not name.startswith(strip_prefix):
            return None
        name = name[len(strip_prefix):]
    first, slash, _ = name.partition("/")
    if slash and ("." in first or ":" in first or first == "localhost"):
        return name
    if default_registry:
        return f"{default_registry}/{name}"
    return None


# --- the archive -----------------------------------------------------------

def _ustar(name: bytes, size: int, kind: bytes) -> bytes:
    header = bytearray(512)
    header[0:len(name)] = name
    header[100:108] = b"0000644\0"
    header[108:116] = b"0000000\0"
    header[116:124] = b"0000000\0"
    header[124:136] = b"%011o\0" % size
    header[136:148] = b"%011o\0" % 0
    header[148:156] = b" " * 8
    header[156:157] = kind
    header[257:263] = b"ustar\0"
    header[263:265] = b"00"
    header[148:156] = b"%06o\0 " % sum(header)
    return bytes(header)


def _pax_record(key: bytes, value: bytes) -> bytes:
    body = b" " + key + b"=" + value + b"\n"
    length = len(body) + 1
    while len(str(length)) + len(body) != length:
        length = len(str(length)) + len(body)
    return str(length).encode() + body


def padding(size: int) -> bytes:
    return b"\0" * ((512 - size % 512) % 512)


def tar_header(name: str, size: int) -> bytes:
    """A file's header; sizes from 8 GiB on in a pax header, as Go writes."""
    raw = name.encode()
    if len(raw) >= 100:
        raise ValueError(f"tar name too long: {name}")
    if size < 8 ** 11:
        return _ustar(raw, size, b"0")
    record = _pax_record(b"size", str(size).encode())
    return (_ustar(b"PaxHeaders.0/" + raw, len(record), b"x") + record
            + padding(len(record)) + _ustar(raw, 0, b"0"))


@dataclass
class Image:
    """One tag of the source with everything under it."""
    top_digest: str
    top_type: str
    top_size: int
    manifests: Dict[str, bytes]
    blobs: Dict[str, Optional[int]]
    missing: List[str]


def collect(source: Source, connection: Connection, name: str, tag: str) -> Optional[Image]:
    """Reads a tag's manifests (every platform) and the blobs they need;
    None when the tag no longer exists."""
    found = source.manifest(connection, name, tag)
    if found is None:
        return None
    body, media_type = found
    top = "sha256:" + hashlib.sha256(body).hexdigest()
    image = Image(top, media_type, len(body), {top: body}, {}, [])
    walk(source, connection, name, top, body, media_type, image, 0)
    return image


def walk(source: Source, connection: Connection, name: str, digest: str, body: bytes,
         media_type: str, image: Image, depth: int) -> None:
    if depth > MAX_DEPTH:
        raise Broken("image indexes nested too deeply")
    document = json.loads(body)
    if isinstance(document.get("manifests"), list):
        for child in document["manifests"]:
            child_digest = child.get("digest", "") if isinstance(child, dict) else ""
            if not DIGEST_RE.match(child_digest):
                raise Broken(f"{digest} lists an unsupported digest {child_digest!r}")
            if child_digest in image.manifests:
                continue
            if len(image.manifests) >= MAX_MANIFESTS:
                raise Broken("too many manifests")
            found = source.manifest(connection, name, child_digest)
            if found is None:
                image.missing.append(child_digest)
                continue
            child_body, child_type = found
            if "sha256:" + hashlib.sha256(child_body).hexdigest() != child_digest:
                raise Broken(f"the registry's copy of {child_digest} does not match its digest")
            image.manifests[child_digest] = child_body
            walk(source, connection, name, child_digest, child_body,
                 child.get("mediaType") or child_type, image, depth + 1)
        return
    if document.get("schemaVersion") == 1:
        for layer in document.get("fsLayers") or []:
            blob = layer.get("blobSum", "") if isinstance(layer, dict) else ""
            if DIGEST_RE.match(blob):
                image.blobs.setdefault(blob, None)
        return
    descriptors = []
    if isinstance(document.get("config"), dict):
        descriptors.append(document["config"])
    descriptors += [layer for layer in document.get("layers") or []
                    if isinstance(layer, dict)
                    and layer.get("mediaType") not in NON_DISTRIBUTABLE]
    for descriptor in descriptors:
        blob = descriptor.get("digest", "")
        if not DIGEST_RE.match(blob):
            raise Broken(f"{digest} refers to an unsupported digest {blob!r}")
        size = descriptor.get("size")
        image.blobs.setdefault(blob, size if isinstance(size, int) and size >= 0 else None)


def index_json(image: Image, reference: str, exported: Optional[str]) -> bytes:
    annotations = {REF_NAME: reference, REFERENCE: reference}
    if exported:
        annotations[EXPORTED] = exported
    return json.dumps({
        "schemaVersion": 2,
        "mediaType": OCI_INDEX,
        "manifests": [{
            "mediaType": image.top_type,
            "digest": image.top_digest,
            "size": image.top_size,
            "annotations": annotations,
        }],
    }, separators=(",", ":")).encode()


class Archive:
    """Streams an image as an OCI image layout tar, reading each blob from
    the registry as it is sent, and hashes what it sends."""

    def __init__(self, source: Source, connection: Connection, name: str, image: Image,
                 reference: str, exported: Optional[str], skip: Set[str]):
        self.source = source
        self.connection = connection
        self.name = name
        self.image = image
        self.reference = reference
        self.exported = exported
        self.skip = skip
        self.sha256 = hashlib.sha256()
        self.count = 0
        self.sent: List[str] = []
        self.absent: List[str] = []

    def __iter__(self) -> Iterator[bytes]:
        inner = self.chunks()
        try:
            for chunk in inner:
                if chunk:
                    self.sha256.update(chunk)
                    self.count += len(chunk)
                    yield chunk
        finally:
            # Ends a blob read halfway (the upload stopped): see blob().
            inner.close()

    def chunks(self) -> Iterator[bytes]:
        files = [("oci-layout", b'{"imageLayoutVersion":"1.0.0"}'),
                 ("index.json", index_json(self.image, self.reference, self.exported))]
        files += [(f"blobs/sha256/{digest[7:]}", body)
                  for digest, body in self.image.manifests.items()]
        for name, body in files:
            yield tar_header(name, len(body))
            yield body
            yield padding(len(body))
        for digest, size in self.image.blobs.items():
            if digest in self.skip or digest in self.image.manifests:
                continue
            yield from self.blob(digest, size)
        yield b"\0" * 1024

    def blob(self, digest: str, size: Optional[int]) -> Iterator[bytes]:
        response, extra = self.source.blob(self.connection, self.name, digest)
        if response is None:
            self.absent.append(digest)
            return
        complete = False
        try:
            length = response.getheader("Content-Length")
            if size is None:
                if length is None:
                    raise Broken(f"the registry sends {digest} without a size")
                size = int(length)
            elif length is not None and int(length) != size:
                raise Broken(f"the registry has {int(length):,} bytes for {digest}; "
                             f"the manifest says {size:,}")
            yield tar_header(f"blobs/sha256/{digest[7:]}", size)
            hasher = hashlib.sha256()
            remaining = size
            complete = False
            while remaining > 0:
                try:
                    data = response.read(min(BLOCK, remaining))
                except (OSError, http.client.HTTPException) as ex:
                    raise Transient(f"reading {digest} from the registry: {ex}") from ex
                if not data:
                    raise Transient(f"the registry stopped sending {digest} "
                                    f"{size - remaining:,} bytes in")
                hasher.update(data)
                remaining -= len(data)
                yield data
            try:
                rest = response.read()
            except (OSError, http.client.HTTPException) as ex:
                raise Transient(f"reading {digest} from the registry: {ex}") from ex
            if rest:
                raise Broken(f"the registry sends more than {size:,} bytes for {digest}")
            complete = True
            if "sha256:" + hasher.hexdigest() != digest:
                raise Broken(f"the registry's copy of {digest} does not match its digest")
            yield padding(size)
            self.sent.append(digest)
        finally:
            if extra is not None:
                extra.close()
            elif not complete:
                # Not read to the end: the connection cannot be reused.
                self.connection.close()


# --- state -------------------------------------------------------------------

class State:
    """The SQLite file that makes the migration resumable."""

    def __init__(self, path: str):
        self.path = path
        self.lock = threading.Lock()
        self.db = sqlite3.connect(path, timeout=120, isolation_level=None,
                                  check_same_thread=False)
        self.db.execute("PRAGMA journal_mode=WAL")
        self.db.execute("PRAGMA synchronous=NORMAL")
        self.db.executescript(SCHEMA)

    def query(self, sql: str, parameters=()) -> list:
        with self.lock:
            return self.db.execute(sql, parameters).fetchall()

    def write(self, sql: str, rows) -> None:
        with self.lock:
            self.db.execute("BEGIN IMMEDIATE")
            try:
                self.db.executemany(sql, rows)
                self.db.execute("COMMIT")
            except BaseException:
                self.db.execute("ROLLBACK")
                raise

    def get(self, name: str) -> Optional[str]:
        rows = self.query("SELECT value FROM meta WHERE name = ?", (name,))
        return rows[0][0] if rows else None

    def set(self, name: str, value: Optional[str]) -> None:
        if value is None:
            self.write("DELETE FROM meta WHERE name = ?", [(name,)])
        else:
            self.write("INSERT OR REPLACE INTO meta (name, value) VALUES (?, ?)",
                       [(name, value)])

    def known_blobs(self, digests: List[str]) -> Set[str]:
        known: Set[str] = set()
        for start in range(0, len(digests), 500):
            part = digests[start:start + 500]
            marks = ",".join("?" * len(part))
            known.update(row[0] for row in self.query(
                f"SELECT digest FROM blobs WHERE digest IN ({marks})", part))
        return known

    def counts(self) -> Dict[str, int]:
        return dict(self.query("SELECT status, COUNT(*) FROM images GROUP BY status"))


class Stats:
    def __init__(self, counts: Dict[str, int]):
        self.lock = threading.Lock()
        self.by_status: Dict[str, int] = {}
        self.listed = sum(counts.values())
        self.done_before = sum(counts.get(s, 0) for s in DONE)
        self.bytes = 0
        self.started = time.monotonic()
        self.in_flight = 0

    def add(self, result: Result) -> None:
        with self.lock:
            self.by_status[result.status] = self.by_status.get(result.status, 0) + 1
            self.bytes += result.bytes


# --- the migration -------------------------------------------------------------

class Migration:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.source = Source(Endpoint(args.source_url, args.source_ca_file, args.timeout),
                             args.source_user, args.source_password)
        self.bentos = [Endpoint(url, args.bento_ca_file, args.timeout)
                       for url in args.bento_url]
        self.state = State(args.state)
        self.work: "queue.Queue[Item]" = queue.Queue(maxsize=args.parallel * 8)
        self.stop = threading.Event()
        self.producer_finished = threading.Event()
        self.fatal: Optional[str] = None
        self.listing_done = False
        self.stats = Stats(self.state.counts())
        self.include = re.compile(args.include) if args.include else None
        self.exclude = re.compile(args.exclude) if args.exclude else None

    # --- setup -------------------------------------------------------------

    def check_source(self) -> None:
        """Refuses to resume a state file made for another source."""
        source = self.source.endpoint.url
        known = self.state.get("source")
        if known is None:
            self.state.set("source", source)
        elif known != source:
            raise Fatal(f"{self.args.state} belongs to {known}, not {source}; "
                        "use another --state file")
        # Repositories skipped before may have a target now (--default-registry,
        # --strip-prefix).
        rows = []
        for (name,) in self.state.query("SELECT name FROM repositories WHERE target IS NULL"):
            target = target_name(name, self.args.strip_prefix, self.args.default_registry)
            if target:
                rows.append((target, name))
        self.state.write("UPDATE repositories SET target = ?, listed = 0 WHERE name = ?", rows)
        if self.args.relist:
            self.state.set("catalog_complete", None)
            self.state.set("catalog_last", None)
            self.state.write("UPDATE repositories SET listed = 0, message = NULL "
                             "WHERE target IS NOT NULL", [()])
            # Copied ones are compared by digest; the others are tried again
            # (the registry may have the missing or broken content now).
            self.state.write(
                "UPDATE images SET status = 'recheck' WHERE status IN "
                "('added', 'present', 'unchanged', 'missing')", [()])
            self.state.write(
                "UPDATE images SET status = 'pending' WHERE status IN "
                "('incomplete', 'broken', 'rejected')", [()])

    def check_bento(self) -> None:
        for bento in self.bentos:
            connection = bento.connect()
            try:
                connection.request("GET", f"{bento.base_path}/health/ready",
                                   headers={"User-Agent": USER_AGENT})
                response = connection.getresponse()
                response.read()
                if response.status != 200:
                    raise Fatal(f"{bento.url} is not ready (HTTP {response.status})")
            except (OSError, http.client.HTTPException) as ex:
                hint = " (use --bento-ca-file)" if isinstance(
                    ex, ssl.SSLCertVerificationError) else ""
                raise Fatal(f"cannot reach {bento.url}: {ex}{hint}") from ex
            finally:
                connection.close()

    # --- listing -----------------------------------------------------------

    def enqueue(self, item: Item) -> bool:
        while not self.stop.is_set():
            try:
                self.work.put(item, timeout=0.5)
                return True
            except queue.Full:
                continue
        return False

    def produce(self) -> None:
        """Feeds the workers: leftovers of earlier runs, then the listing."""
        self.queued = 0
        if not self.args.list_only:
            after = ""
            while not self.stop.is_set():
                rows = self.state.query(
                    "SELECT reference, source, tag, status, digest FROM images "
                    "WHERE status IN ('pending', 'failed', 'recheck') AND reference > ? "
                    "ORDER BY reference LIMIT 1000", (after,))
                if not rows:
                    break
                for row in rows:
                    if not self.offer(Item(*row)):
                        return
                after = rows[-1][0]
        connection = Connection(self.source.endpoint)
        try:
            self.list_repositories(connection)
            self.list_tags(connection)
        finally:
            connection.close()

    def offer(self, item: Item) -> bool:
        if self.args.list_only:
            return True
        if self.args.limit and self.queued >= self.args.limit:
            return False
        if not self.enqueue(item):
            return False
        self.queued += 1
        return True

    def wanted(self, name: str) -> bool:
        return ((self.include is None or self.include.search(name) is not None)
                and (self.exclude is None or self.exclude.search(name) is None))

    def add_repositories(self, names: List[str]) -> None:
        rows = []
        for name in names:
            if not isinstance(name, str) or not name or not self.wanted(name):
                continue
            target = target_name(name, self.args.strip_prefix, self.args.default_registry)
            rows.append((name, target, 0 if target else 1))
        self.state.write("INSERT OR IGNORE INTO repositories (name, target, listed) "
                         "VALUES (?, ?, ?)", rows)

    def list_repositories(self, connection: Connection) -> None:
        if self.state.get("catalog_complete") == "1":
            return
        if self.args.repositories_file:
            with open(self.args.repositories_file, encoding="utf-8") as lines:
                names = [line.strip() for line in lines
                         if line.strip() and not line.startswith("#")]
            self.add_repositories(names)
            self.state.set("catalog_complete", "1")
            return
        last = self.state.get("catalog_last")
        path: Optional[str] = "/v2/_catalog?n=1000" + (
            "&last=" + urllib.parse.quote(last, safe="") if last else "")
        while path and not self.stop.is_set():
            try:
                document, following = retry(
                    lambda: self.source.get_json(connection, path, "registry:catalog:*"),
                    self.args.retries, self.stop)
            except Broken as ex:
                raise Fatal(f"listing the catalog: {ex}") from ex
            if document is None:
                raise Fatal("the registry has no catalog (/v2/_catalog); list the "
                            "repositories in a file and pass --repositories-file")
            names = document.get("repositories") or []
            self.add_repositories(names)
            if names:
                self.state.set("catalog_last", names[-1])
            path = self.relative(following)
        if not self.stop.is_set():
            self.state.set("catalog_complete", "1")

    def relative(self, link: Optional[str]) -> Optional[str]:
        """A Link URL as a path below the source's base path."""
        if not link:
            return None
        parts = urllib.parse.urlsplit(link)
        path = parts.path
        base = self.source.endpoint.base_path
        if base and path.startswith(base + "/"):
            path = path[len(base):]
        return path + (f"?{parts.query}" if parts.query else "")

    def list_tags(self, connection: Connection) -> None:
        while not self.stop.is_set():
            rows = self.state.query("SELECT name, target FROM repositories WHERE listed = 0 "
                                    "ORDER BY name LIMIT 100")
            if not rows:
                break
            for name, target in rows:
                if self.stop.is_set():
                    return
                try:
                    tags = self.tags_of(connection, name)
                except Broken as ex:
                    print(f"unlisted   {name}: {ex}", file=sys.stderr, flush=True)
                    self.state.write("UPDATE repositories SET listed = 1, tags = 0, "
                                     "message = ? WHERE name = ?", [(str(ex), name)])
                    continue
                if tags is None:
                    return
                new = []
                for tag in tags:
                    reference = f"{target}:{tag}"
                    new.append((reference, name, tag))
                known = {row[0] for row in self.state.query(
                    "SELECT reference, status FROM images WHERE source = ?", (name,))}
                self.state.write("INSERT OR IGNORE INTO images (reference, source, tag) "
                                 "VALUES (?, ?, ?)", new)
                self.state.write("UPDATE repositories SET listed = 1, tags = ? WHERE name = ?",
                                 [(len(tags), name)])
                fresh = [Item(reference, name, tag, "pending", None)
                         for reference, name, tag in new if reference not in known]
                with self.stats.lock:
                    self.stats.listed += len(fresh)
                for item in fresh:
                    if not self.offer(item):
                        return
        if not self.stop.is_set():
            self.listing_done = True

    def tags_of(self, connection: Connection, name: str) -> Optional[List[str]]:
        tags: List[str] = []
        path: Optional[str] = f"/v2/{name}/tags/list?n=1000"
        while path and not self.stop.is_set():
            document, following = retry(
                lambda: self.source.get_json(connection, path, f"repository:{name}:pull"),
                self.args.retries, self.stop)
            if document is None:
                break
            tags += [tag for tag in document.get("tags") or [] if isinstance(tag, str)]
            path = self.relative(following)
        return None if self.stop.is_set() else sorted(set(tags))

    # --- workers -----------------------------------------------------------

    def work_loop(self, index: int) -> None:
        bento = self.bentos[index % len(self.bentos)]
        source_connection = Connection(self.source.endpoint)
        bento_connection = Connection(bento)
        try:
            while not self.stop.is_set():
                try:
                    item = self.work.get(timeout=0.5)
                except queue.Empty:
                    if self.producer_finished.is_set():
                        return
                    continue
                with self.stats.lock:
                    self.stats.in_flight += 1
                try:
                    result = self.copy(item, source_connection, bento_connection)
                finally:
                    with self.stats.lock:
                        self.stats.in_flight -= 1
                if result is not None:
                    self.record(result)
        except Fatal as ex:
            self.fail(str(ex))
        finally:
            source_connection.close()
            bento_connection.close()

    def copy(self, item: Item, source: Connection, bento: Connection) -> Optional[Result]:
        last_error = ""
        for attempt in range(1, self.args.retries + 1):
            if self.stop.is_set():
                return None
            try:
                result = self.copy_once(item, source, bento)
                result.attempts = attempt
                return result
            except Broken as ex:
                return Result(item.reference, "broken", attempt, message=str(ex))
            except Transient as ex:
                last_error = str(ex)
                source.close()
                bento.close()
                if attempt < self.args.retries:
                    self.stop.wait(min(60.0, 2 ** attempt) * (0.5 + random.random()))
        return Result(item.reference, "failed", self.args.retries, message=last_error)

    def copy_once(self, item: Item, source: Connection, bento: Connection) -> Result:
        image = collect(self.source, source, item.source, item.tag)
        if image is None:
            return Result(item.reference, "missing", message="the tag is gone from the registry")
        if item.status == "recheck" and item.digest == image.top_digest:
            return Result(item.reference, "unchanged", digest=image.top_digest)
        skip: Set[str] = set()
        if not self.args.no_dedupe:
            skip = self.state.known_blobs(list(image.blobs))
        tagged = not self.args.no_check and \
            self.bento_digest(bento, item.reference) == image.top_digest
        if tagged:
            # Bento has the tag at this digest; whether it has everything
            # under it, only Bento knows: the manifests alone tell.
            skip = set(image.blobs)
        result = self.upload(item, image, source, bento, skip)
        if tagged and result.status == "added":
            result.status = "present"
        if result.status == "incomplete" and skip:
            # Some of the blobs left out are not in Bento: everything.
            again = self.upload(item, image, source, bento, set())
            again.bytes += result.bytes
            result = again
        return result

    def bento_digest(self, connection: Connection, reference: str) -> Optional[str]:
        name, _, tag = reference.rpartition(":")
        endpoint = connection.endpoint
        try:
            connection.get().request(
                "HEAD", f"{endpoint.base_path}/v2/{name}/manifests/{tag}",
                headers={"Accept": ACCEPT, "User-Agent": USER_AGENT})
            response = connection.get().getresponse()
            response.read()
        except ssl.SSLCertVerificationError as ex:
            raise Fatal(f"TLS certificate of Bento: {ex} (use --bento-ca-file)") from ex
        except (OSError, http.client.HTTPException) as ex:
            connection.close()
            raise Transient(f"HEAD {reference} on Bento: {ex}") from ex
        if response.status != 200:
            return None
        return response.getheader("Docker-Content-Digest")

    def upload(self, item: Item, image: Image, source: Connection, bento: Connection,
               skip: Set[str]) -> Result:
        archive = Archive(self.source, source, item.source, image, item.reference,
                          self.args.exported, skip)
        endpoint = bento.endpoint
        stream = iter(archive)
        try:
            try:
                bento.get().request(
                    "PUT", f"{endpoint.base_path}/bento/v1/archives", body=stream,
                    headers={"Authorization": f"Bearer {self.args.bento_api_key}",
                             "Content-Type": "application/x-tar",
                             "User-Agent": USER_AGENT})
            except (BrokenPipeError, ConnectionResetError):
                # Bento may answer before reading everything (401, 413, 503).
                pass
            finally:
                stream.close()
            response = bento.get().getresponse()
            body = response.read()
        except (Broken, Transient):
            bento.close()
            source.close()
            raise
        except ssl.SSLCertVerificationError as ex:
            raise Fatal(f"TLS certificate of Bento: {ex} (use --bento-ca-file)") from ex
        except (OSError, http.client.HTTPException) as ex:
            bento.close()
            source.close()
            raise Transient(f"uploading {item.reference}: {type(ex).__name__}: {ex}") from ex
        return self.interpret(item, image, archive, response.status, body)

    def interpret(self, item: Item, image: Image, archive: Archive, status: int,
                  body: bytes) -> Result:
        try:
            answer = json.loads(body) if body else {}
        except ValueError:
            answer = {}
        message = answer.get("message") or answer.get("error")
        images = answer.get("images") or []
        tag_status = ", ".join(i.get("tag_status") or "" for i in images) or None
        result = Result(item.reference, "failed", digest=image.top_digest, http_status=status,
                        tag_status=tag_status, bytes=archive.count)
        if status in (200, 201):
            if (answer.get("archive") or {}).get("digest") != "sha256:" + archive.sha256.hexdigest():
                raise Transient("archive digest reported by Bento does not match the bytes sent")
            result.sent_blobs = archive.sent
            incomplete = answer.get("incomplete") or []
            if incomplete:
                result.status = "incomplete"
                lacking = len(image.missing) + len(archive.absent)
                result.message = (f"{len(incomplete)} manifest(s) lack content"
                                  + (f"; the registry lacks {lacking} manifest(s) or blob(s)"
                                     if lacking else ""))
            else:
                result.status = "added" if status == 201 else "present"
            warnings = answer.get("warnings") or []
            if warnings and result.message is None:
                result.message = "; ".join(warnings)
            return result
        if status == 409:
            result.status, result.message = "conflict", message or "deleted by an administrator"
            return result
        if status in (400, 413):
            result.status, result.message = "rejected", message
            return result
        if status in (401, 403):
            raise Fatal(f"Bento refused the API key (HTTP {status}): {message}")
        if status in RETRYABLE_HTTP or status >= 500:
            raise Transient(f"Bento answered HTTP {status}: {message}")
        result.message = f"HTTP {status}: {message}"
        return result

    def record(self, result: Result) -> None:
        self.stats.add(result)
        self.state.write(
            "UPDATE images SET status = ?, digest = COALESCE(?, digest), "
            "attempts = attempts + ?, http_status = ?, tag_status = ?, message = ?, "
            "bytes = ?, updated = ? WHERE reference = ?",
            [(result.status, result.digest, result.attempts, result.http_status,
              result.tag_status, result.message, result.bytes, time.time(),
              result.reference)])
        if result.sent_blobs:
            self.state.write("INSERT OR IGNORE INTO blobs (digest) VALUES (?)",
                             [(digest,) for digest in result.sent_blobs])
        if self.args.verbose or result.status in ("rejected", "conflict", "broken",
                                                  "failed", "incomplete"):
            print(f"{result.status:10s} {result.reference} {result.digest or ''} "
                  f"{result.message or ''}".rstrip(), file=sys.stderr, flush=True)

    def fail(self, message: str) -> None:
        if self.fatal is None:
            self.fatal = message
        self.stop.set()

    # --- progress and summary -------------------------------------------------

    def report_progress(self, stop: threading.Event) -> None:
        while not stop.wait(self.args.progress):
            print(self.progress_line(), file=sys.stderr, flush=True)

    def progress_line(self) -> str:
        stats = self.stats
        with stats.lock:
            elapsed = max(0.001, time.monotonic() - stats.started)
            by = dict(stats.by_status)
            done_now = sum(by.values())
            line = (f"{stats.listed:,} tags listed{' (complete)' if self.listing_done else ''}, "
                    f"{stats.done_before + done_now:,} done this far: "
                    + ", ".join(f"{by.get(s, 0):,} {s}" for s in
                                ("added", "present", "unchanged", "incomplete", "rejected",
                                 "broken", "failed"))
                    + f" | {stats.bytes / elapsed / 1e6:,.1f} MB/s"
                    + f" | {stats.in_flight} in flight")
        return line

    def run(self) -> int:
        self.check_source()
        counts = self.state.counts()
        if counts:
            print("Resuming: " + ", ".join(f"{count:,} {status}" for status, count
                                           in sorted(counts.items())), file=sys.stderr)
        if not self.args.list_only:
            self.check_bento()
        progress_stop = threading.Event()
        threading.Thread(target=self.report_progress, args=(progress_stop,),
                         daemon=True).start()
        workers = [] if self.args.list_only else [
            threading.Thread(target=self.work_loop, args=(i,), daemon=True)
            for i in range(self.args.parallel)]
        for worker in workers:
            worker.start()
        try:
            self.produce()
        except Fatal as ex:
            self.fail(str(ex))
        except Transient as ex:
            self.fail(f"giving up: {ex}")
        self.producer_finished.set()
        for worker in workers:
            worker.join()
        progress_stop.set()
        print(self.progress_line(), file=sys.stderr)
        return self.summarize()

    def summarize(self) -> int:
        counts = self.state.counts()
        repositories = self.state.query(
            "SELECT COUNT(*), SUM(target IS NULL), SUM(listed) FROM repositories")[0]
        listed = self.state.get("catalog_complete") == "1" and \
            repositories[0] == (repositories[2] or 0)
        print(f"\n{repositories[0] or 0:,} repositories ({repositories[1] or 0:,} skipped: "
              f"no registry in the name), {sum(counts.values()):,} tags; listing "
              f"{'complete' if listed else 'NOT complete'}", file=sys.stderr)
        for status in ("added", "present", "unchanged", "incomplete", "conflict", "rejected",
                       "broken", "missing", "failed", "pending", "recheck"):
            if status in counts:
                print(f"  {status:10s} {counts[status]:>12,}", file=sys.stderr)
        problems = sum(counts.get(s, 0) for s in ("incomplete", "conflict", "rejected",
                                                  "broken", "failed"))
        if self.args.failures:
            with open(self.args.failures, "w", encoding="utf-8") as output:
                output.write("status\thttp\treference\tsource\tdigest\tmessage\n")
                for row in self.state.query(
                        "SELECT status, http_status, reference, source || ':' || tag, digest, "
                        "message FROM images WHERE status IN "
                        "('incomplete', 'conflict', 'rejected', 'broken', 'failed') "
                        "ORDER BY reference"):
                    output.write("\t".join("" if v is None else str(v).replace("\t", " ")
                                           .replace("\n", " ") for v in row) + "\n")
                for (name,) in self.state.query(
                        "SELECT name FROM repositories WHERE target IS NULL ORDER BY name"):
                    output.write(f"skipped\t\t\t{name}\t\tno registry in the name "
                                 "(see --default-registry)\n")
                for name, message in self.state.query(
                        "SELECT name, message FROM repositories WHERE message IS NOT NULL "
                        "ORDER BY name"):
                    output.write(f"unlisted\t\t\t{name}\t\t{message}\n")
            print(f"Problems listed in {self.args.failures}", file=sys.stderr)
        if self.fatal:
            print(f"Stopped: {self.fatal}", file=sys.stderr)
            return 2
        if self.args.list_only:
            return 0
        unfinished = sum(counts.get(s, 0) for s in ("pending", "failed", "recheck"))
        if self.stop.is_set() or not listed or unfinished:
            print("Not finished; run the same command again to continue.", file=sys.stderr)
            return 1
        return 1 if problems else 0


def retry(call, attempts: int, stop: threading.Event):
    for attempt in range(1, attempts + 1):
        try:
            return call()
        except Transient:
            if attempt == attempts or stop.is_set():
                raise
            stop.wait(min(60.0, 2 ** attempt) * (0.5 + random.random()))
    raise Transient("unreachable")


def parse_time(value: str) -> str:
    try:
        when = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as ex:
        raise argparse.ArgumentTypeError(f"not an ISO 8601 time: {value}") from ex
    if when.tzinfo is None:
        when = when.replace(tzinfo=datetime.timezone.utc)
    return when.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z")


def parse_args(argv: List[str]) -> argparse.Namespace:
    env = os.environ.get
    parser = argparse.ArgumentParser(
        description="Copies every image of a registry into Bento under its original name.",
        formatter_class=argparse.RawDescriptionHelpFormatter, epilog=__doc__)
    parser.add_argument("--source-url", default=env("SOURCE_URL"),
                        help="the registry, e.g. https://nexus.corp.example")
    parser.add_argument("--source-user", default=env("SOURCE_USER"))
    parser.add_argument("--source-password", default=env("SOURCE_PASSWORD"),
                        help="better given as SOURCE_PASSWORD")
    parser.add_argument("--source-ca-file", help="CA certificate(s) for the registry")
    parser.add_argument("--repositories-file",
                        help="repositories to copy, one per line, instead of the catalog")
    parser.add_argument("--include", metavar="REGEX",
                        help="only repositories whose source name matches")
    parser.add_argument("--exclude", metavar="REGEX",
                        help="leave out repositories whose source name matches")
    parser.add_argument("--strip-prefix", default="",
                        help="remove this from the start of source names (others are skipped)")
    parser.add_argument("--default-registry",
                        help="registry for names that do not start with one (e.g. docker.io); "
                             "without it they are skipped")
    parser.add_argument("--exported", type=parse_time, metavar="TIME",
                        help="export time to give every copy (ISO 8601); by default none, so "
                             "Bento orders them by the images' creation times")
    parser.add_argument("--bento-url", action="append",
                        help="Bento server; repeat it to spread uploads over several instances")
    parser.add_argument("--bento-api-key", default=env("BENTO_API_KEY"))
    parser.add_argument("--bento-ca-file", help="CA certificate(s) for Bento")
    parser.add_argument("--state", default="bento-registry-migration.sqlite",
                        help="progress file (default: %(default)s)")
    parser.add_argument("--parallel", type=int, default=4,
                        help="images at a time (default: %(default)s)")
    parser.add_argument("--retries", type=int, default=6,
                        help="attempts per image and run for transient errors "
                             "(default: %(default)s)")
    parser.add_argument("--timeout", type=float, default=600,
                        help="network timeout in seconds (default: %(default)s)")
    parser.add_argument("--limit", type=int, default=0,
                        help="copy at most this many tags in this run (for a trial)")
    parser.add_argument("--list-only", action="store_true",
                        help="only list repositories and tags into the state file and count")
    parser.add_argument("--relist", action="store_true",
                        help="list everything again; copy new and moved tags")
    parser.add_argument("--no-check", action="store_true",
                        help="do not ask Bento whether it has a tag at the digest already")
    parser.add_argument("--no-dedupe", action="store_true",
                        help="send every image with all its blobs")
    parser.add_argument("--failures",
                        help="write incomplete, conflicting, rejected, failed and skipped "
                             "images to this TSV")
    parser.add_argument("--verbose", action="store_true", help="a line per image")
    parser.add_argument("--progress", type=float, default=30,
                        help="seconds between progress lines (default: %(default)s)")
    args = parser.parse_args(argv)
    if not args.bento_url:
        args.bento_url = [u for u in (env("BENTO_URL") or "").split(",") if u]
    missing = [flag for flag, value in (("--source-url", args.source_url),) if not value]
    if not args.list_only:
        missing += [flag for flag, value in (
            ("--bento-url", args.bento_url), ("--bento-api-key", args.bento_api_key))
            if not value]
    if missing:
        parser.error("missing " + ", ".join(missing))
    if args.parallel < 1 or args.retries < 1:
        parser.error("--parallel and --retries must be at least 1")
    if args.source_password and not args.source_user:
        parser.error("--source-password needs --source-user")
    if args.default_registry and ("/" in args.default_registry or
                                  "." not in args.default_registry and
                                  ":" not in args.default_registry and
                                  args.default_registry != "localhost"):
        parser.error("--default-registry must be a registry host such as docker.io")
    return args


def main(argv: List[str]) -> int:
    args = parse_args(argv)
    try:
        migration = Migration(args)
    except (Fatal, OSError, sqlite3.Error) as ex:
        print(f"!! {ex}", file=sys.stderr)
        return 2
    interrupts = 0

    def interrupt(signum, frame):
        nonlocal interrupts
        interrupts += 1
        if interrupts > 1:
            print("\nQuitting at once; the copies in flight are repeated next time.",
                  file=sys.stderr)
            os._exit(1)
        print("\nFinishing the copies in flight (Ctrl-C again to quit at once)...",
              file=sys.stderr)
        migration.stop.set()

    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    try:
        return migration.run()
    except Fatal as ex:
        print(f"!! {ex}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
