# ModDeck server image - Python standard library only, nothing to pip install.
# Runs on Fly.io (see fly.toml) or any Docker host:
#   docker build -t moddeck .
#   docker run -p 8080:8080 -v moddeck-data:/data moddeck

FROM python:3.13-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    MODDECK_HOST=0.0.0.0 \
    MODDECK_PORT=8080 \
    MODDECK_DATA_DIR=/data \
    MODDECK_MAX_UPLOAD_MB=300

WORKDIR /app

COPY --chown=10001:10001 server.py ./
COPY --chown=10001:10001 web ./web
RUN mkdir -p /app/downloads /data && chown 10001:10001 /app/downloads /data

# Unprivileged user. The numeric UID also owns the mounted /data volume.
USER 10001:10001
EXPOSE 8080

CMD ["python3", "server.py"]
