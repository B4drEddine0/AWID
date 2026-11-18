#!/usr/bin/env bash
# AWID Deploy VM - database backup (the Deploy API's PostgreSQL). NOT INSTALLED BY ANYTHING IN THIS REPOSITORY; see docs/deploy-operations.md.
#
# Takes a consistent logical backup with pg_dump (custom format) from the PostgreSQL container, checks that it can be read back (pg_restore --list), and keeps
# the newest AWID_BACKUP_KEEP of them. It changes nothing in the database and nothing outside AWID_BACKUP_DIR.
#
#   - Atomic: written to a hidden temporary file and renamed only when complete and verified; a failed or interrupted run leaves no partial backup behind
#     (and never removes an older good one, because pruning happens only after a new backup has been verified).
#   - Private: the directory is 0700 and the files 0600. THE DATABASE HOLDS EACH DEPLOYMENT'S ENVIRONMENT VARIABLES IN PLAIN TEXT, so a backup is as sensitive as
#     the secrets of every tenant: it must never be copied off the host unencrypted (docs/deploy-operations.md).
#   - Verifiable: each backup gets a .sha256 next to it, written after the check, so a copy can be proven intact.
#
# Environment (all optional): AWID_BACKUP_DIR (/var/backups/awid-deploy), AWID_BACKUP_KEEP (14), AWID_PG_CONTAINER (awid-deploy-postgres-1),
# AWID_PG_USER (awid_deploy), AWID_PG_DB (awid_deploy), AWID_DOCKER (docker; the tests substitute a stub).
# Exit 0 on success, 1 on any failure (the unit's OnFailure= alerts).
set -u -o pipefail
umask 077

DIR="${AWID_BACKUP_DIR:-/var/backups/awid-deploy}"
KEEP="${AWID_BACKUP_KEEP:-14}"
CONTAINER="${AWID_PG_CONTAINER:-awid-deploy-postgres-1}"
PGUSER_NAME="${AWID_PG_USER:-awid_deploy}"
PGDB="${AWID_PG_DB:-awid_deploy}"
DOCKER="${AWID_DOCKER:-docker}"

say() { printf '%s\n' "$*"; }
fail() { say "<3>awid-db-backup: FAILED: $*" >&2; exit 1; }

case "${KEEP}" in '' | *[!0-9]*) fail "AWID_BACKUP_KEEP must be a whole number" ;; esac
[ "${KEEP}" -ge 1 ] || fail "AWID_BACKUP_KEEP must be at least 1"
case "${CONTAINER}${PGUSER_NAME}${PGDB}" in *[!A-Za-z0-9_.-]*) fail "container, user and database names may contain only letters, digits and . _ -" ;; esac

mkdir -p -- "${DIR}" || fail "cannot create ${DIR}"
chmod 0700 -- "${DIR}" || fail "cannot restrict ${DIR}"

TMP="$(mktemp "${DIR}/.dump.XXXXXX")" || fail "cannot create a temporary file in ${DIR}"
cleanup() { rm -f -- "${TMP}" "${TMP}.list" 2> /dev/null || true; }
trap cleanup EXIT
trap 'exit 143' TERM
trap 'exit 130' INT

"${DOCKER}" exec "${CONTAINER}" pg_dump --username "${PGUSER_NAME}" --dbname "${PGDB}" --format=custom --no-owner > "${TMP}" || fail "pg_dump failed"
[ -s "${TMP}" ] || fail "pg_dump produced an empty file"

# The backup must be readable by pg_restore, or it is not a backup.
"${DOCKER}" exec -i "${CONTAINER}" pg_restore --list < "${TMP}" > "${TMP}.list" || fail "the dump cannot be read back by pg_restore --list"
[ -s "${TMP}.list" ] || fail "pg_restore --list printed nothing"

NAME="awid_deploy-$(date -u +%Y%m%dT%H%M%SZ).dump"
chmod 0600 -- "${TMP}" || fail "cannot restrict the dump"
mv -- "${TMP}" "${DIR}/${NAME}" || fail "cannot move the dump into place"
( cd "${DIR}" && sha256sum -- "${NAME}" > "${NAME}.sha256" ) || fail "cannot write the checksum"
chmod 0600 -- "${DIR}/${NAME}.sha256" 2> /dev/null || true
say "OK: ${DIR}/${NAME} ($(wc -c < "${DIR}/${NAME}") bytes)"

# Prune only now that a new, verified backup exists: the newest KEEP stay.
n=0
# shellcheck disable=SC2012
for f in $(ls -1t -- "${DIR}"/awid_deploy-*.dump 2> /dev/null); do
  n=$((n + 1))
  if [ "${n}" -gt "${KEEP}" ]; then rm -f -- "${f}" "${f}.sha256"; fi
done
exit 0
