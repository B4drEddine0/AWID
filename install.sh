#!/bin/sh
# Installs the AWID CLI (awid) for the current user on Linux or macOS.
#
# Install or upgrade to the latest release:
#     curl -sSfL https://awid.dev/install.sh | sh
#
# With options (pipe to sh -s -- to pass arguments):
#     curl -sSfL https://awid.dev/install.sh | sh -s -- -v 0.1.0
#     curl -sSfL https://awid.dev/install.sh | sh -s -- --uninstall
#
# Options:
#   -v, --version <ver>      Install this release (e.g. 0.1.0) instead of the latest one.
#   -d, --install-dir <dir>  Folder for awid. Defaults to ~/.local/bin.
#   --uninstall              Remove awid and its PATH entry. Settings are kept.

set -eu

RELEASES_BASE='https://awid.dev/releases'
EXE_NAME='awid'
PRODUCT_NAME='AWID CLI'

# --- Argument parsing ---

VERSION=''
INSTALL_DIR=''
DO_UNINSTALL=0

while [ $# -gt 0 ]; do
    case "$1" in
        -v|--version)    VERSION="${2:?$1 requires a value}"; shift 2 ;;
        -d|--install-dir) INSTALL_DIR="${2:?$1 requires a value}"; shift 2 ;;
        --uninstall)     DO_UNINSTALL=1; shift ;;
        --)              shift; break ;;
        -*)              printf 'Unknown option: %s\n' "$1" >&2; exit 1 ;;
        *)               break ;;
    esac
done

step() { printf '==> %s\n' "$1"; }
warn() { printf 'Warning: %s\n' "$1" >&2; }
die()  { printf '\nAWID installer: %s\n' "$1" >&2; exit 1; }

# --- Platform detection ---

detect_platform() {
    os=$(uname -s 2>/dev/null || true)
    arch=$(uname -m 2>/dev/null || true)

    case "$os" in
        Linux)  os_rid='linux' ;;
        Darwin) os_rid='osx' ;;
        *)      die "Unsupported operating system: ${os:-unknown}. AWID supports Linux and macOS." ;;
    esac

    case "$arch" in
        x86_64)        arch_rid='x64' ;;
        aarch64|arm64) arch_rid='arm64' ;;
        *) die "Unsupported processor architecture: ${arch:-unknown}. AWID is built for x64 and ARM64." ;;
    esac

    PLATFORM_RID="${os_rid}-${arch_rid}"
}

# --- Default install directory ---

resolve_install_dir() {
    if [ -z "$INSTALL_DIR" ]; then
        INSTALL_DIR="${HOME:-/tmp}/.local/bin"
    fi
    case "$INSTALL_DIR" in
        /*) ;;
        *) die "--install-dir must be an absolute path: $INSTALL_DIR" ;;
    esac
}

# --- Downloads ---

download() {
    url="$1"
    dest="$2"
    if command -v curl >/dev/null 2>&1; then
        curl -sSfL --retry 3 -o "$dest" -A 'awid-installer' "$url" \
            || die "Download failed ($url)."
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$dest" -U 'awid-installer' "$url" \
            || die "Download failed ($url)."
    else
        die "curl or wget is required. Please install one and try again."
    fi
}

# --- Manifest parsing ---
# The manifest is serialised with JsonSerializer (WriteIndented=true), so each field is on its own line.

manifest_string() {
    # Extract a top-level string field from the manifest.
    field="$1"; file="$2"
    grep '"'"$field"'"' "$file" | head -1 | sed 's/.*: *"\([^"]*\)".*/\1/'
}

manifest_int() {
    # Extract a top-level integer field from the manifest.
    field="$1"; file="$2"
    grep '"'"$field"'"' "$file" | head -1 | sed 's/[^0-9]*\([0-9]*\).*/\1/'
}

manifest_file_field() {
    # Extract a string field from the files array entry whose "name" matches archive_name.
    # Relies on the known indented format produced by our publisher.
    archive_name="$1"; field="$2"; file="$3"
    awk '/"'"$archive_name"'"/{f=1} f && /"'"$field"'"/{
        gsub(/^[^:]*: *"/, ""); gsub(/".*$/, ""); print; exit
    }' "$file"
}

manifest_file_size() {
    archive_name="$1"; file="$2"
    awk '/"'"$archive_name"'"/{f=1} f && /"size"/{
        gsub(/[^0-9]/, ""); if (length > 0) { print; exit }
    }' "$file"
}

# --- Checksum verification ---

sha256_of() {
    file="$1"
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$file" | cut -d' ' -f1
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$file" | cut -d' ' -f1
    else
        die "sha256sum or shasum is required. Please install one and try again."
    fi
}

verify_checksum() {
    archive="$1"; archive_name="$2"; checksum_file="$3"
    manifest_sha256="$4"; expected_size="$5"

    # Read the .sha256 file (format: "<hash>  <name>")
    checksum_line=$(head -1 "$checksum_file")
    file_sha256=$(printf '%s' "$checksum_line" | sed 's/ .*//')
    file_name=$(printf '%s' "$checksum_line" | sed 's/^[^ ]* [ *]*//')

    if [ "$file_name" != "$archive_name" ]; then
        die "The checksum file for $archive_name is not in the expected format."
    fi
    # The .sha256 file and the manifest must agree.
    if [ "$file_sha256" != "$manifest_sha256" ]; then
        die "The published checksums for $archive_name disagree. Nothing was installed."
    fi
    # Size check.
    if [ -n "$expected_size" ] && [ "$expected_size" -gt 0 ] 2>/dev/null; then
        actual_size=$(wc -c < "$archive" | tr -d ' \t')
        if [ "$actual_size" != "$expected_size" ]; then
            die "The download of $archive_name is incomplete ($actual_size of $expected_size bytes)."
        fi
    fi
    # Hash the downloaded file.
    actual_sha256=$(sha256_of "$archive")
    if [ "$actual_sha256" != "$file_sha256" ]; then
        die "Checksum mismatch for $archive_name. The file was not installed."
    fi
}

# --- Archive extraction ---
# Extracts awid from a .tar.gz, refusing archives that contain anything else.

extract_binary() {
    archive="$1"; archive_name="$2"; dest_dir="$3"
    # Inspect entry names before extracting: reject absolute paths, path traversal, Windows drive paths.
    tar_list=$(tar tzf "$archive" 2>/dev/null) || die "Failed to list $archive_name."
    for entry_name in $tar_list; do
        case "$entry_name" in
            /*)          die "$archive_name contains an absolute-path entry. The archive was not installed." ;;
            ../*|..)     die "$archive_name contains a path-traversal entry. The archive was not installed." ;;
            */../*|*/..) die "$archive_name contains a path-traversal component. The archive was not installed." ;;
            [A-Za-z]:*)  die "$archive_name contains a Windows drive-path entry. The archive was not installed." ;;
        esac
    done
    tar xzf "$archive" -C "$dest_dir" 2>/dev/null || die "Failed to extract $archive_name."
    binary="$dest_dir/$EXE_NAME"
    if [ ! -f "$binary" ]; then
        die "$archive_name does not contain the awid binary. The file was not installed."
    fi
    # Verify the archive contains only the binary (no other files, no subdirectories with files).
    count=$(find "$dest_dir" -type f | wc -l | tr -d ' \t')
    if [ "$count" != "1" ]; then
        die "$archive_name contains more than one file. The file was not installed."
    fi
    chmod +x "$binary"
}

# --- Version verification ---

get_reported_version() {
    binary="$1"
    output=$("$binary" --version 2>&1) || die "'$binary --version' failed: $output"
    # Output format: "awid <version> ..."
    printf '%s' "$output" | sed 's/^awid \([^ ]*\).*/\1/'
}

# --- PATH management ---
# Adds the install directory to PATH in the user's shell configuration files.

path_line() {
    dir="$1"
    printf 'export PATH="%s:$PATH"' "$dir"
}

shell_config_files() {
    # Returns a space-separated list of config files to update, in priority order.
    # Shell-specific files come first; .profile is the POSIX fallback that zsh does not source by default.
    # On macOS, bash login shells read ~/.bash_profile (not ~/.bashrc), so it comes first on Darwin.
    #
    # Detection uses $SHELL (the user's configured login shell).  When $SHELL is unset or a generic
    # 'sh' - as can happen when the script is piped through 'curl ... | sh' - /etc/passwd is
    # consulted as a fallback so that the correct RC file is selected even in that case.
    _scf_path="${SHELL:-}"
    case "$(basename "$_scf_path" 2>/dev/null || printf '')" in
        zsh|bash) ;;
        *)
            _scf_user=$(id -un 2>/dev/null || printf '')
            _scf_pw=$(awk -F: -v u="$_scf_user" '$1 == u { print $7; exit }' /etc/passwd 2>/dev/null || printf '')
            [ -n "$_scf_pw" ] && _scf_path="$_scf_pw"
            ;;
    esac
    shell_name=$(basename "${_scf_path:-/bin/sh}" 2>/dev/null || printf 'sh')
    _os=$(uname -s 2>/dev/null || printf '')
    case "$shell_name" in
        bash)
            case "$_os" in
                Darwin) printf '%s' "${HOME:-/nonexistent}/.bash_profile ${HOME:-/nonexistent}/.bashrc ${HOME:-/nonexistent}/.profile" ;;
                *)      printf '%s' "${HOME:-/nonexistent}/.bashrc ${HOME:-/nonexistent}/.bash_profile ${HOME:-/nonexistent}/.profile" ;;
            esac
            ;;
        zsh)  printf '%s' "${HOME:-/nonexistent}/.zshrc ${HOME:-/nonexistent}/.profile" ;;
        *)    printf '%s' "${HOME:-/nonexistent}/.profile" ;;
    esac
}

dir_in_path() {
    # Returns 0 if dir is an exact component of PATH, 1 otherwise.
    dir="$1"
    old_ifs="$IFS"; IFS=:
    for component in $PATH; do
        if [ "$component" = "$dir" ]; then
            IFS="$old_ifs"; return 0
        fi
    done
    IFS="$old_ifs"; return 1
}

add_to_path() {
    dir="$1"
    line=$(path_line "$dir")

    # 1. Already reachable in this session - nothing to do.
    if dir_in_path "$dir"; then
        step "$dir is already in PATH."
        PATH="$dir:$PATH"; export PATH
        return
    fi

    # Compute the config file list once; reused by both checks below.
    _atp_files=$(shell_config_files)
    # The preferred file is the first (highest-priority) entry.
    _atp_preferred=''
    for _f in $_atp_files; do _atp_preferred="$_f"; break; done

    # 2. Already written to the preferred config file by a previous install - just need a new shell.
    #    Only the preferred file is checked: an AWID marker in a lower-priority file (e.g. ~/.profile
    #    written by an older install on a zsh system) must not suppress writing to ~/.zshrc.
    if [ -f "$_atp_preferred" ] && grep -qF "AWID installer" "$_atp_preferred" 2>/dev/null; then
        step "$dir is configured in $(basename "$_atp_preferred"). Open a new terminal or run:"
        printf '    . %s\n' "$_atp_preferred"
        PATH="$dir:$PATH"; export PATH
        return
    fi

    # 3. Try to write to the first writable config file.
    added=0
    added_to=''
    for f in $_atp_files; do
        dir_f=$(dirname "$f")
        if [ -d "$dir_f" ]; then
            if printf '\n# Added by AWID installer\n%s\n' "$line" >> "$f" 2>/dev/null; then
                added=1; added_to="$f"; break
            fi
        fi
    done
    if [ "$added" = "1" ]; then
        step "Added $dir to PATH in $added_to."
        printf '    Run: . %s\n' "$added_to"
        printf '    Or open a new terminal to use awid.\n'
    else
        warn "Could not update shell configuration. Add this to your shell's rc file manually:"
        warn "  $line"
    fi

    # Update PATH for this session too.
    PATH="$dir:$PATH"
    export PATH
}

remove_from_path() {
    dir="$1"
    for f in $(shell_config_files); do
        if [ -f "$f" ]; then
            # Remove lines containing either the AWID-installer comment block or the specific export line.
            grep -v "AWID installer" "$f" | grep -v "$(path_line "$dir")" > "$f.awid-tmp" 2>/dev/null \
                && mv "$f.awid-tmp" "$f" || rm -f "$f.awid-tmp"
        fi
    done
}

# --- Main install/uninstall logic ---

install_cli() {
    detect_platform
    resolve_install_dir

    if [ "$(id -u 2>/dev/null || printf '1')" = "0" ]; then
        warn "Running as root. AWID will be installed for the root user only."
    fi

    # Normalise the requested version (strip a leading 'v').
    requested=''
    if [ -n "$VERSION" ]; then
        requested=$(printf '%s' "$VERSION" | sed 's/^v//')
        case "$requested" in
            [0-9]*.[0-9]*.[0-9]*) ;;
            *) die "Invalid version '$VERSION'. Use a form such as 0.1.0." ;;
        esac
        step "Looking up AWID $requested..."
        manifest_url="$RELEASES_BASE/v/$requested/manifest.json"
    else
        step "Looking up the latest AWID release..."
        manifest_url="$RELEASES_BASE/latest.json"
    fi

    work=$(mktemp -d)
    # Clean up the work directory on exit, interrupt or termination.
    # (The trap runs the shell command string, so variables are captured by reference at fire time.)
    trap 'rm -rf "$work"' EXIT INT TERM

    manifest_file="$work/manifest.json"
    download "$manifest_url" "$manifest_file"

    # Validate the manifest schema.
    schema=$(manifest_int 'schema' "$manifest_file")
    if [ "$schema" != "1" ]; then
        die "awid.dev published release information this installer does not understand. Download the installer again."
    fi
    release_version=$(manifest_string 'version' "$manifest_file")
    case "$release_version" in
        [0-9]*.[0-9]*.[0-9]*) ;;
        *) die "Unexpected release version '$release_version'." ;;
    esac
    if [ -n "$requested" ] && [ "$release_version" != "$requested" ]; then
        die "Asked for $requested but awid.dev described $release_version. Nothing was installed."
    fi

    archive_name="awid-$release_version-$PLATFORM_RID.tar.gz"
    checksum_name="$archive_name.sha256"

    # Every download URL is built here from the fixed base and the version;
    # nothing in the manifest can redirect it.
    archive_url="$RELEASES_BASE/v/$release_version/$archive_name"
    checksum_url="$RELEASES_BASE/v/$release_version/$checksum_name"

    manifest_sha256=$(manifest_file_field "$archive_name" 'sha256' "$manifest_file")
    manifest_size=$(manifest_file_size "$archive_name" "$manifest_file")

    if [ -z "$manifest_sha256" ] || [ "${#manifest_sha256}" -ne 64 ]; then
        die "Release $release_version has no $archive_name, or its checksum is missing. If the release was published moments ago, try again in a few minutes."
    fi

    # Check whether the target already exists and is replaceable.
    target="$INSTALL_DIR/$EXE_NAME"
    replacing=0
    if [ -f "$target" ]; then
        existing_ver=$(get_reported_version "$target" 2>/dev/null || printf '')
        if [ -z "$existing_ver" ]; then
            die "$target exists but does not appear to be the $PRODUCT_NAME (could not get its version). Remove it or choose another --install-dir."
        fi
        replacing=1
    fi

    step "Downloading $archive_name..."
    archive_path="$work/$archive_name"
    checksum_path="$work/$checksum_name"
    download "$archive_url" "$archive_path"
    download "$checksum_url" "$checksum_path"
    verify_checksum "$archive_path" "$archive_name" "$checksum_path" "$manifest_sha256" "$manifest_size"
    step "Checksum verified (SHA-256)."

    extract_dir="$work/extract"
    mkdir -p "$extract_dir"
    extract_binary "$archive_path" "$archive_name" "$extract_dir"
    staged="$extract_dir/$EXE_NAME"

    staged_version=$(get_reported_version "$staged")
    if [ "$staged_version" != "$release_version" ]; then
        die "The downloaded executable reports version $staged_version, expected $release_version. Nothing was installed."
    fi

    mkdir -p "$INSTALL_DIR"
    cp "$staged" "$target"
    chmod +x "$target"

    if [ "$replacing" = "1" ]; then
        step "Replaced $target."
    else
        step "Installed $target."
    fi

    add_to_path "$INSTALL_DIR"

    # Confirm the binary is reachable on PATH (best effort - PATH may not be updated until a new shell).
    installed_version=$(get_reported_version "$target")
    printf '\n%s is installed.\n' "$PRODUCT_NAME $installed_version"

    # macOS Gatekeeper note for unsigned binaries.
    case "$PLATFORM_RID" in
        osx-*)
            printf '\nNote: on macOS, Gatekeeper may block awid on first run. If that happens:\n'
            printf '  xattr -d com.apple.quarantine "%s"\n' "$target"
            printf 'Or allow it in System Settings > Privacy & Security.\n'
            ;;
    esac

    printf '\nNext steps:\n'
    printf '  awid http 5173   share a local port (no account needed)\n'
    printf '  awid login       your own subdomains and AWID Deploy\n'
}

uninstall_cli() {
    detect_platform
    resolve_install_dir

    target="$INSTALL_DIR/$EXE_NAME"
    if [ -f "$target" ]; then
        rm -f "$target"
        step "Removed $target."
    else
        step "$target is not installed."
    fi

    remove_from_path "$INSTALL_DIR"
    rmdir "$INSTALL_DIR" 2>/dev/null || true

    printf '\n%s is uninstalled.\n' "$PRODUCT_NAME"
    config="${HOME:-/nonexistent}/.config/awid"
    if [ -d "$config" ]; then
        printf 'Your settings and stored access token were kept in %s.\n' "$config"
        printf 'Delete that folder to remove them, and revoke the token in the dashboard if you no longer need it.\n'
    fi
}

if [ "$DO_UNINSTALL" = "1" ]; then
    uninstall_cli
else
    install_cli
fi
