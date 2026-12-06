# Examples

A small project whose images and chart all come from Bento, with stock
clients. Mirror everything it needs first (on a machine with internet access,
or with the download cache carried across):

```bash
scripts/mirror-images.sh            # reads examples/images.txt
```

| File | Pulls |
|------|-------|
| [app/Dockerfile](app/Dockerfile) | `FROM python:3.13-alpine` (`docker build`, `podman build`, `buildah bud`) |
| [compose.yaml](compose.yaml) | `redis:7-alpine`, `nginx:1.27-alpine`, and builds `app` |
| [kubernetes/podinfo.yaml](kubernetes/podinfo.yaml) | `ghcr.io/stefanprodan/podinfo` and `busybox`, pinned by digest |
| [helm/values.yaml](helm/values.yaml) | the OCI chart `oci://ghcr.io/stefanprodan/charts/podinfo` 6.17.0 and its image |

```bash
docker compose -f examples/compose.yaml up --build -d && curl localhost:8080
kubectl apply -f examples/kubernetes/
helm install podinfo oci://ghcr.io/stefanprodan/charts/podinfo --version 6.17.0 \
  -f examples/helm/values.yaml
```
