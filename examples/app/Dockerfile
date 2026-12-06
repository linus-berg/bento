# Built against Bento with stock Docker / BuildKit / Podman: FROM resolves
# docker.io/library/python:3.13-alpine through registry-1.docker.io, which
# internal DNS points at Bento.
FROM python:3.13-alpine
WORKDIR /app
COPY app.py .
EXPOSE 8000
CMD ["python3", "app.py"]
