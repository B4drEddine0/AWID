#!/usr/bin/env bash
# AWID Deploy VM - encrypted off-host backup of (kind db) the Deploy API's PostgreSQL database or (kind keyring) the Data Protection key ring that opens the tenants'
# environment variables: dump, verify, ENCRYPT, keep locally, upload off-host. NOT INSTALLED BY ANYTHING IN THIS REPOSITORY; see docs/deploy-operations.md, sections 4 and 4b.
#
# AWID_BACKUP_KIND=db (default): as described below. AWID_BACKUP_KIND=keyring: the same pipeline with the key ring directory (a tar of AWID_KEYRING_DIR, read back with tar -t and
# required to contain a key-*.xml file) instead of pg_dump, its own local directory, GPG home (use a DIFFERENT key pair than the database backups: a dump is useless without the key
# ring, and the two should never be opened by the same key), blob prefix keyring/ and names awid_keyring-<UTC>-<8 hex>.tar.gpg. Where this text says "dump", read "tar" for keyring.
#
#   1. pg_dump (custom format) from the PostgreSQL container into a private work directory, and a read-back with pg_restore --list.
#   2. Encryption with GPG to a PUBLIC key (the VM never holds the private key): awid_deploy-<UTC>-<8 hex>.dump.gpg. The plaintext dump exists only in the work
#      directory (0700, removed on every exit path) and is never left behind. If the key is missing, nothing is written.
#   3. Local copy: the encrypted file in AWID_BACKUP_DIR (0700, files 0600) with a .sha256, the newest AWID_BACKUP_KEEP kept (pruned only after a new one exists).
#   4. Off-host: one Put Blob to Azure Blob Storage with an Entra token from the VM's managed identity (IMDS), authorized by the custom role "AWID Backup Uploader"
#      (create new blobs only: it cannot overwrite, read, list or delete). The request carries Content-MD5 (the service refuses the blob unless it received exactly
#      these bytes) and If-None-Match: * . A 201 is the integrity proof. The token is never printed, never on a command line and never written outside the work directory.
#
# Failure handling: every failure is one line on stderr, "<3>awid-db-backup: FAILED: ..." (awid-keyring-backup for the key ring), with no token, key, password or connection string in it (systemd's OnFailure=
# raises the alert). Exit 1: no usable local backup. Exit 3: the local encrypted backup EXISTS but the upload failed.
# A 403 UnauthorizedBlobOverwrite means "that blob name already exists": it is NOT retried (not with that name, not at all); a transient failure (network, 408, 429, 5xx,
# Md5Mismatch) is retried with a NEW unique name, because a retry of the same name after an unknown outcome could not tell its own earlier success from a collision.
#
# Settings (environment; /etc/awid/db-backup.env is loaded by the unit):
#   required     AWID_BACKUP_GPG_RECIPIENT   the 40-hex-digit fingerprint of the public key
#                AWID_BACKUP_UPLOAD          on | off   (off must be chosen explicitly; it logs a warning and uploads nothing)
#   when on      AWID_BACKUP_STORAGE_ACCOUNT  the storage account name (3-24 lower-case letters and digits)
#   optional     AWID_BACKUP_KIND (db | keyring)  AWID_BACKUP_GPG_HOMEDIR (db: /etc/awid/backup-gpg, keyring: /etc/awid/backup-gpg-keyring)  AWID_BACKUP_BLOB_CONTAINER (deploy-db)
#                AWID_BACKUP_BLOB_PREFIX (db: dumps/, keyring: keyring/)  AWID_BACKUP_DIR (db: /var/backups/awid-deploy, keyring: /var/backups/awid-keyring)  AWID_BACKUP_KEEP (14)  AWID_BACKUP_UPLOAD_ATTEMPTS (3)  AWID_BACKUP_RETRY_DELAY (20 s)
#                AWID_PG_CONTAINER (awid-deploy-postgres-1)  AWID_PG_USER (awid_deploy)  AWID_PG_DB (awid_deploy)   [kind db]
#                AWID_KEYRING_DIR (/var/lib/awid-deploy/keys)   [kind keyring]
#   tests only   AWID_DOCKER AWID_GPG AWID_CURL AWID_OPENSSL; AWID_BLOB_ENDPOINT and AWID_IMDS_ENDPOINT (refused unless https / a loopback address).
set -u -o pipefail
umask 077

KIND="${AWID_BACKUP_KIND:-db}"
TAG=awid-db-backup
case "${KIND}" in
  db) DEF_DIR=/var/backups/awid-deploy; DEF_GPG=/etc/awid/backup-gpg; DEF_PREFIX=dumps/; STEM=awid_deploy; EXT=.dump.gpg ;;
  keyring) TAG=awid-keyring-backup; DEF_DIR=/var/backups/awid-keyring; DEF_GPG=/etc/awid/backup-gpg-keyring; DEF_PREFIX=keyring/; STEM=awid_keyring; EXT=.tar.gpg ;;
  *) echo '<3>awid-db-backup: FAILED: AWID_BACKUP_KIND must be db or keyring' >&2; exit 1 ;;
esac
DIR="${AWID_BACKUP_DIR:-${DEF_DIR}}"
KEYRING_DIR="${AWID_KEYRING_DIR:-/var/lib/awid-deploy/keys}"
KEEP="${AWID_BACKUP_KEEP:-14}"
PGCONT="${AWID_PG_CONTAINER:-awid-deploy-postgres-1}"
PGUSER_NAME="${AWID_PG_USER:-awid_deploy}"
PGDB="${AWID_PG_DB:-awid_deploy}"
DOCKER="${AWID_DOCKER:-docker}"
GPG="${AWID_GPG:-gpg}"
CURL="${AWID_CURL:-curl}"
OPENSSL="${AWID_OPENSSL:-openssl}"
GPG_HOME="${AWID_BACKUP_GPG_HOMEDIR:-${DEF_GPG}}"
RECIPIENT="${AWID_BACKUP_GPG_RECIPIENT:-}"
UPLOAD="${AWID_BACKUP_UPLOAD:-}"
ACCOUNT="${AWID_BACKUP_STORAGE_ACCOUNT:-}"
BLOBC="${AWID_BACKUP_BLOB_CONTAINER:-deploy-db}"
BLOB_PREFIX="${AWID_BACKUP_BLOB_PREFIX-${DEF_PREFIX}}"
ATTEMPTS="${AWID_BACKUP_UPLOAD_ATTEMPTS:-3}"
RETRY_DELAY="${AWID_BACKUP_RETRY_DELAY:-20}"
BLOB_ENDPOINT="${AWID_BLOB_ENDPOINT:-}"
IMDS="${AWID_IMDS_ENDPOINT:-http://169.254.169.254}"
MS_VERSION="2023-11-03"

say() { printf '%s\n' "$*"; }
warn() { say "<4>${TAG}: WARNING: $*" >&2; }
fail() { say "<3>${TAG}: FAILED: $*" >&2; exit 1; }
fail_upload() { say "<3>${TAG}: FAILED: the encrypted backup is kept locally (${NAME}) but the off-host upload failed: $*" >&2; exit 3; }

# ---- settings: refuse everything unusual before anything is touched ----------------------------------------------------------------------
case "${KEEP}" in '' | *[!0-9]*) fail "AWID_BACKUP_KEEP must be a whole number" ;; esac
[ "${KEEP}" -ge 1 ] || fail "AWID_BACKUP_KEEP must be at least 1"
case "${PGCONT}${PGUSER_NAME}${PGDB}" in *[!A-Za-z0-9_.-]*) fail "container, user and database names may contain only letters, digits and . _ -" ;; esac
[[ "${RECIPIENT}" =~ ^[0-9A-Fa-f]{40}$ ]] || fail "AWID_BACKUP_GPG_RECIPIENT must be the 40-hex-digit fingerprint of the backup public key (nothing is written without encryption)"
case "${UPLOAD}" in on | off) ;; *) fail "AWID_BACKUP_UPLOAD must be set to on or off" ;; esac
case "${GPG_HOME}" in /*) ;; *) fail "AWID_BACKUP_GPG_HOMEDIR must be an absolute path" ;; esac
if [ "${KIND}" = keyring ]; then
  [[ "${KEYRING_DIR}" =~ ^/[A-Za-z0-9._/-]+$ && "${KEYRING_DIR}" != *..* ]] || fail "AWID_KEYRING_DIR must be an absolute path without . or .. segments"
  case "${DIR}/" in "${KEYRING_DIR%/}"/*) fail "AWID_BACKUP_DIR must not be inside the key ring directory" ;; esac
fi
if [ "${UPLOAD}" = on ]; then
  [[ "${ACCOUNT}" =~ ^[a-z0-9]{3,24}$ ]] || fail "AWID_BACKUP_STORAGE_ACCOUNT must be a storage account name (3-24 lower-case letters and digits)"
  [[ "${BLOBC}" =~ ^[a-z0-9]([a-z0-9-]{1,61})[a-z0-9]$ ]] || fail "AWID_BACKUP_BLOB_CONTAINER must be a valid container name"
  [[ "${BLOB_PREFIX}" =~ ^([A-Za-z0-9._-]+/)*$ && "${BLOB_PREFIX}" != *..* && "${BLOB_PREFIX}" != ./* && "${BLOB_PREFIX}" != */./* ]] || fail "AWID_BACKUP_BLOB_PREFIX must be empty or folder names ending with / (no . or .. segments)"
  [[ "${ATTEMPTS}" =~ ^[1-5]$ ]] || fail "AWID_BACKUP_UPLOAD_ATTEMPTS must be 1 to 5"
  [[ "${RETRY_DELAY}" =~ ^[0-9]{1,3}$ ]] || fail "AWID_BACKUP_RETRY_DELAY must be a whole number of seconds"
  [ -n "${BLOB_ENDPOINT}" ] || BLOB_ENDPOINT="https://${ACCOUNT}.blob.core.windows.net"
  # The token travels to these two addresses: only https, or a loopback address (the tests), may ever be used.
  [[ "${BLOB_ENDPOINT}" =~ ^(https://[A-Za-z0-9.-]+(:[0-9]+)?|http://127\.0\.0\.1:[0-9]+)$ ]] || fail "AWID_BLOB_ENDPOINT must be https:// (or a loopback address)"
  [[ "${IMDS}" =~ ^(http://169\.254\.169\.254|http://127\.0\.0\.1:[0-9]+)$ ]] || fail "AWID_IMDS_ENDPOINT must be the instance metadata address (or a loopback address)"
fi

# The public key must be present BEFORE a dump is made: no key, no plaintext on disk, no docker call.
"${GPG}" --homedir "${GPG_HOME}" --batch --no-tty --list-keys --with-colons "${RECIPIENT}" > /dev/null 2>&1 \
  || fail "the backup public key ${RECIPIENT} is not in ${GPG_HOME} (import it: docs/deploy-operations.md, section 4)"

mkdir -p -- "${DIR}" || fail "cannot create ${DIR}"
chmod 0700 -- "${DIR}" || fail "cannot restrict ${DIR}"

WORK="$(mktemp -d "${DIR}/.work.XXXXXX")" || fail "cannot create a work directory in ${DIR}"
cleanup() {
  rm -f -- "${WORK}/dump" "${WORK}/list" "${WORK}/enc" "${WORK}/auth.hdr" "${WORK}/tok.json" "${WORK}/resp" "${WORK}/hdrs" "${WORK}/gpg.err" 2> /dev/null || true
  rmdir -- "${WORK}" 2> /dev/null || true
}
trap cleanup EXIT
trap 'exit 143' TERM
trap 'exit 130' INT

# ---- 1. dump and read it back --------------------------------------------------------------------------------------------------------
if [ "${KIND}" = db ]; then
  "${DOCKER}" exec "${PGCONT}" pg_dump --username "${PGUSER_NAME}" --dbname "${PGDB}" --format=custom --no-owner > "${WORK}/dump" || fail "pg_dump failed"
  [ -s "${WORK}/dump" ] || fail "pg_dump produced an empty file"
  # The backup must be readable by pg_restore, or it is not a backup.
  "${DOCKER}" exec -i "${PGCONT}" pg_restore --list < "${WORK}/dump" > "${WORK}/list" || fail "the dump cannot be read back by pg_restore --list"
  [ -s "${WORK}/list" ] || fail "pg_restore --list printed nothing"
else
  # The key ring: ASP.NET Core Data Protection key files (key-<guid>.xml) in one directory. A directory without a key is not a backup of anything.
  [ -d "${KEYRING_DIR}" ] || fail "the key ring directory ${KEYRING_DIR} does not exist"
  tar --numeric-owner -C "${KEYRING_DIR}" -cf "${WORK}/dump" . 2> /dev/null || fail "cannot read the key ring directory ${KEYRING_DIR}"
  [ -s "${WORK}/dump" ] || fail "the key ring archive is empty"
  tar -tf "${WORK}/dump" > "${WORK}/list" 2> /dev/null || fail "the key ring archive cannot be read back by tar -t"
  grep -Eq '(^|/)key-[0-9A-Fa-f-]+\.xml$' "${WORK}/list" || fail "${KEYRING_DIR} contains no key-*.xml file: there is no key ring to back up"
fi

# ---- 2. encrypt (public key only) ----------------------------------------------------------------------------------------------------
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
RAND="$(od -An -N4 -tx1 /dev/urandom | tr -d ' \n')"
[[ "${RAND}" =~ ^[0-9a-f]{8}$ ]] || fail "cannot read random bytes for a unique name"
NAME="${STEM}-${STAMP}-${RAND}${EXT}"
"${GPG}" --homedir "${GPG_HOME}" --batch --yes --no-tty --quiet --trust-model always --cipher-algo AES256 --compress-algo none \
  --recipient "${RECIPIENT}" --output "${WORK}/enc" --encrypt "${WORK}/dump" 2> "${WORK}/gpg.err" || fail "gpg could not encrypt the dump (the plaintext was discarded)"
[ -s "${WORK}/enc" ] || fail "the encrypted file is empty"
# --homedir is required here too: without it gpg uses ~/.gnupg, which the unit's ProtectHome=true makes unusable ("Fatal: can't create directory"), prints nothing, and the check
# below then wrongly reports "not encrypted" (production, 2026-11-25). Captured, not piped to grep -q: under pipefail grep's early exit would fail the pipeline.
PACKETS="$("${GPG}" --homedir "${GPG_HOME}" --batch --no-tty --list-packets "${WORK}/enc" 2> /dev/null)"
case "${PACKETS}" in *'pubkey enc packet'*) ;; *) fail "the output is not encrypted to a public key" ;; esac
rm -f -- "${WORK}/dump" "${WORK}/list" "${WORK}/gpg.err"   # the plaintext is gone from here on, whatever happens next

# ---- 3. the local copy: private, checksummed, newest KEEP kept --------------------------------------------------------------------------
chmod 0600 -- "${WORK}/enc" || fail "cannot restrict the encrypted dump"
mv -- "${WORK}/enc" "${DIR}/${NAME}" || fail "cannot move the encrypted dump into place"
( cd "${DIR}" && sha256sum -- "${NAME}" > "${NAME}.sha256" ) || fail "cannot write the checksum"
chmod 0600 -- "${DIR}/${NAME}.sha256" 2> /dev/null || true
SIZE="$(wc -c < "${DIR}/${NAME}")"
SHA="$(cut -d' ' -f1 "${DIR}/${NAME}.sha256")"
say "OK: local ${DIR}/${NAME} (${SIZE} bytes, sha256 ${SHA}), encrypted to ${RECIPIENT}"

# Prune only now that a new, verified, encrypted backup exists: the newest KEEP stay.
n=0
# shellcheck disable=SC2012
for f in $(ls -1t -- "${DIR}/${STEM}"-*"${EXT}" 2> /dev/null); do
  n=$((n + 1))
  if [ "${n}" -gt "${KEEP}" ]; then rm -f -- "${f}" "${f}.sha256" "${f}.uploaded"; fi
done

# ---- 4. off-host --------------------------------------------------------------------------------------------------------------------
if [ "${UPLOAD}" = off ]; then
  warn "AWID_BACKUP_UPLOAD=off: nothing was uploaded; this backup exists only on this VM"
  exit 0
fi

MD5B64="$("${OPENSSL}" dgst -md5 -binary "${DIR}/${NAME}" | base64 -w0)" || fail_upload "cannot compute Content-MD5"
[ -n "${MD5B64}" ] || fail_upload "cannot compute Content-MD5"

# Reads an Entra token from the instance metadata service into a private header file (never into an argument or the output).
get_token() {
  local code tok
  rm -f -- "${WORK}/auth.hdr" "${WORK}/tok.json"
  code="$("${CURL}" -sS --noproxy '*' --connect-timeout 5 --max-time 20 -H 'Metadata: true' -o "${WORK}/tok.json" -w '%{http_code}' \
    "${IMDS}/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F" 2> /dev/null)" || code=000
  if [ "${code}" != 200 ]; then rm -f -- "${WORK}/tok.json"; TOKEN_ERR="the instance metadata service answered ${code} to the token request"; return 1; fi
  tok="$(sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p' "${WORK}/tok.json" | head -n 1)"
  rm -f -- "${WORK}/tok.json"
  case "${tok}" in '' | *[!A-Za-z0-9._~+/=-]*) TOKEN_ERR="the instance metadata service did not return a usable token"; return 1 ;; esac
  printf 'Authorization: Bearer %s\n' "${tok}" > "${WORK}/auth.hdr"
  tok=""
  return 0
}

# One Put Blob. Sets HTTP and AZERR. A 201 means the service received exactly the bytes whose MD5 we sent.
put_blob() {
  local blob="$1" code
  rm -f -- "${WORK}/resp" "${WORK}/hdrs"
  code="$("${CURL}" -sS --noproxy '*' --connect-timeout 15 --max-time 900 -X PUT -T "${DIR}/${NAME}" \
    -H "@${WORK}/auth.hdr" -H "x-ms-version: ${MS_VERSION}" -H 'x-ms-blob-type: BlockBlob' -H "Content-MD5: ${MD5B64}" \
    -H 'If-None-Match: *' -H 'Content-Type: application/octet-stream' -H 'Expect:' \
    -D "${WORK}/hdrs" -o "${WORK}/resp" -w '%{http_code}' "${BLOB_ENDPOINT}/${BLOBC}/${blob}" 2> /dev/null)" || code=000
  HTTP="${code}"
  AZERR="$(tr -d '\r' < "${WORK}/hdrs" 2> /dev/null | sed -n 's/^[Xx]-[Mm][Ss]-[Ee]rror-[Cc]ode: *//p' | head -n 1 | tr -cd 'A-Za-z0-9')"
}

n=0
BLOB=""
LAST=""
while [ "${n}" -lt "${ATTEMPTS}" ]; do
  n=$((n + 1))
  # A NEW unique name for every attempt (the first one is the local file's own name): a name is never used twice.
  if [ "${n}" -eq 1 ]; then BLOB="${BLOB_PREFIX}${NAME}"; else BLOB="${BLOB_PREFIX}${NAME%"${EXT}"}-a${n}${EXT}"; fi
  if ! get_token; then LAST="${TOKEN_ERR}"; [ "${n}" -lt "${ATTEMPTS}" ] && sleep "$((RETRY_DELAY * n))"; continue; fi
  put_blob "${BLOB}"
  rm -f -- "${WORK}/auth.hdr"
  case "${HTTP}" in
    201)
      printf '%s\n' "${BLOB}" > "${DIR}/${NAME}.uploaded"
      say "OK: uploaded ${ACCOUNT}/${BLOBC}/${BLOB} (${SIZE} bytes, Content-MD5 ${MD5B64} accepted by the service, sha256 ${SHA})"
      exit 0 ;;
    403)
      if [ "${AZERR}" = UnauthorizedBlobOverwrite ]; then
        fail_upload "the blob name ${BLOB} already exists (403 UnauthorizedBlobOverwrite); not retried"
      fi
      fail_upload "authorization failed (403 ${AZERR:-no error code}): the VM identity needs the AWID Backup Uploader role on the container; not retried" ;;
    401) fail_upload "authentication failed (401 ${AZERR:-no error code}); not retried" ;;
    409 | 412) fail_upload "the blob name ${BLOB} already exists (${HTTP} ${AZERR:-no error code}); not retried" ;;
    000 | 408 | 429 | 500 | 502 | 503 | 504) LAST="HTTP ${HTTP} ${AZERR}" ;;
    400) if [ "${AZERR}" = Md5Mismatch ]; then LAST="HTTP 400 Md5Mismatch (the upload was damaged in transit)"; else fail_upload "the service refused the request (400 ${AZERR:-no error code}); not retried"; fi ;;
    *) fail_upload "unexpected answer HTTP ${HTTP} ${AZERR}; not retried" ;;
  esac
  [ "${n}" -lt "${ATTEMPTS}" ] && { warn "upload attempt ${n} of ${ATTEMPTS} failed (${LAST}); retrying with a new blob name"; sleep "$((RETRY_DELAY * n))"; }
done
fail_upload "all ${ATTEMPTS} attempts failed (last: ${LAST})"
