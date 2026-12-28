#!/usr/bin/env bash
# Nightly backup: database dump + documents + Data Protection keys, encrypted with a passphrase file.
set -euo pipefail
cd /opt/spi
set -a; . ./.env; set +a
stamp=$(date -u +%Y%m%dT%H%M%SZ)
root=/srv/spi-backups
work="$root/$stamp"
mkdir -p "$work"
docker compose exec -T postgres pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc > "$work/db.dump"
for v in spi_documents spi_api_keys spi_web_keys; do
  docker run --rm -v "securitypolicy_${v}:/v:ro" -v "$work:/b" alpine:3 tar -C /v -czf "/b/${v}.tar.gz" .
done
tar -C "$root" -cf - "$stamp" | gpg --batch --yes --pinentry-mode loopback \
  --passphrase-file /etc/spi/secrets/backup-passphrase --symmetric --cipher-algo AES256 -o "$root/spi-$stamp.tar.gpg"
rm -rf "$work"
find "$root" -name 'spi-*.tar.gpg' -mtime +14 -delete
# Off-site copy (recommended), e.g.: rclone copy "$root/spi-$stamp.tar.gpg" offsite:spi-backups/
echo "backup ok: $root/spi-$stamp.tar.gpg"
