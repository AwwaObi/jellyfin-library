#!/usr/bin/env bash
set -Eeuo pipefail

stage='starting setup'
log=
record() { if [[ -n $log ]]; then printf '%s\n' "$*" >> "$log" || true; fi; }
fail() { record "$stage: $*"; printf '\n%s\n' "$*" >&2; exit 1; }

# Copies the setup log where it is easy to find: the user's home folder (and Desktop), and the upload
# share, from which the Windows app copies it to the Windows Desktop.
save_log_copies() {
    local home copies=()
    [[ -n $log && -s $log ]] || return 0
    if [[ ${SUDO_USER:-} && $SUDO_USER != root ]] && home=$(getent passwd "$SUDO_USER" | cut -d: -f6) && [[ -d $home ]]; then
        copies+=("$home/jellyfin-setup-log.txt")
        [[ -d $home/Desktop ]] && copies+=("$home/Desktop/jellyfin-setup-log.txt")
    fi
    for copy in "${copies[@]}"; do
        [[ ! -L $copy ]] && cp -- "$log" "$copy" 2>/dev/null && chown -- "$SUDO_USER" "$copy" 2>/dev/null && printf 'Setup log: %s\n' "$copy"
    done
    if [[ -n ${spool:-} && -d $spool && ! -L $spool && ! -L $spool/setup-log.txt ]]; then
        cp -- "$log" "$spool/setup-log.txt" 2>/dev/null && chmod 0644 -- "$spool/setup-log.txt" 2>/dev/null || true
    fi
    return 0
}

finish_on_exit() {
    local result=$?
    trap - EXIT ERR
    if declare -F cleanup >/dev/null; then cleanup || true; fi
    if (( result != 0 )); then
        printf '\nSetup stopped while %s (exit code %s). See the message above.\n' "$stage" "$result" >&2
        if [[ -n $log ]]; then printf 'Diagnostic file: %s\n' "$log" >&2; fi
    fi
    # Stop copying the screen into the log, let the copy finish, then save the log where it can be found.
    # At most 3 s: a service started from this script (OpenRC) can keep the copy's pipe open for good.
    if [[ -n ${tee_pid:-} ]]; then
        exec 1>&3 2>&4
        for _ in {1..30}; do kill -0 "$tee_pid" 2>/dev/null || break; sleep 0.1; done
    fi
    save_log_copies || true
    if [[ ${JELLYFIN_SETUP_CHILD:-0} == 1 ]]; then exit "$result"; fi
    if [[ -t 0 && -t 2 ]] && { (( result != 0 )) || [[ ${JELLYFIN_SETUP_WINDOW:-0} == 1 ]]; }; then
        read -r -p 'Press Enter to close the setup window… ' _ || true
    fi
    exit "$result"
}
trap finish_on_exit EXIT
trap 'record "$stage: unexpected error at line $LINENO"; printf "\nUnable to complete the setup step at line %s.\n" "$LINENO" >&2' ERR
trap 'exit 130' INT
trap 'exit 143' TERM

open_setup_terminal() {
    local script=$1
    shift
    [[ -n ${DISPLAY:-}${WAYLAND_DISPLAY:-} && ${JELLYFIN_SETUP_WINDOW:-0} != 1 ]] || return 1
    local command=(env JELLYFIN_SETUP_WINDOW=1 bash "$script" "$@")
    if command -v gnome-terminal >/dev/null; then
        exec gnome-terminal --wait -- "${command[@]}"
    elif command -v xdg-terminal-exec >/dev/null; then
        exec xdg-terminal-exec "${command[@]}"
    elif command -v deepin-terminal >/dev/null; then
        exec deepin-terminal -e "${command[@]}"
    elif command -v x-terminal-emulator >/dev/null; then
        exec x-terminal-emulator -e "${command[@]}"
    elif command -v konsole >/dev/null; then
        exec konsole -e "${command[@]}"
    fi
    return 1
}

install_packages() {
    if command -v apt-get >/dev/null; then
        if ! apt-get update; then
            printf 'Repository refresh failed. Trying the package lists already on the server.\n' >&2
        fi
        apt-get install -y "$@"
    elif command -v dnf >/dev/null; then
        dnf install -y "$@"
    else
        if command -v zypper >/dev/null; then zypper --non-interactive install "$@"
        elif command -v pacman >/dev/null; then pacman -S --needed --noconfirm "$@"
        elif command -v apk >/dev/null; then apk add "$@"
        else fail 'This package manager is unknown. Install Samba and acl, or use existing SMB shares.'; fi
    fi
}

ensure_acl_tool() {
    command -v setfacl >/dev/null || install_packages acl || fail 'Unable to install the acl package.'
}

ensure_samba_running() {
    if command -v systemctl >/dev/null; then
        local unit loaded
        for unit in smbd.service smb.service samba.service; do
            loaded=$(systemctl show -p LoadState --value "$unit" 2>/dev/null || true)
            if [[ $loaded == loaded ]]; then
                if ! systemctl is-active --quiet "$unit"; then
                    systemctl enable --now "$unit" || systemctl start "$unit" || return 1
                fi
                smbcontrol --configfile="$config_path" smbd reload-config
                return $?
            fi
        done
    fi
    if command -v rc-service >/dev/null && rc-service samba status >/dev/null 2>&1; then
        rc-service samba reload && return 0
    elif command -v rc-service >/dev/null; then
        rc-service samba start && return 0
    fi
    smbcontrol --configfile="$config_path" smbd reload-config
}

allow_smb_from_lan() {
    command -v ip >/dev/null || return 0
    local subnet interface zone rule
    read -r subnet interface < <(ip -o -4 route show scope link | awk -v address="$server" '
        $2=="dev" { for (i=4;i<NF;i++) if ($i=="src" && $(i+1)==address && !found) { print $1, $3; found=1 } }') || true
    case "${subnet:-}" in 10.*/*|192.168.*/*|172.1[6-9].*/*|172.2[0-9].*/*|172.3[01].*/*) ;; *) return 0 ;; esac
    [[ $subnet =~ ^[0-9.]+/[0-9]+$ ]] || return 0
    if command -v ufw >/dev/null && LC_ALL=C ufw status 2>/dev/null | grep -q '^Status: active'; then
        ufw allow from "$subnet" to any port 445 proto tcp
    elif command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
        zone=$(firewall-cmd --get-zone-of-interface="$interface") || return 1
        rule="rule family=\"ipv4\" source address=\"$subnet\" port port=\"445\" protocol=\"tcp\" accept"
        firewall-cmd --zone="$zone" --add-rich-rule="$rule" &&
            firewall-cmd --permanent --zone="$zone" --add-rich-rule="$rule"
    fi
}

finish_setup() {
    if ! allow_smb_from_lan; then
        printf 'The share is ready, but the firewall could not be configured automatically. Test the share from Windows.\n' >&2
    fi
    print_settings
}

suggest_address() {
    command -v ip >/dev/null || return 0
    ip -o -4 addr show scope global | awk '$2 !~ /^(docker|br-|veth|tailscale|virbr)/ && !selected {
        split($4, address, "/"); print address[1]; selected=1
    }'
}

detect_server() {
    local engine list container image name port
    local -a engine_command
    mode='Manual / not detected'
    for engine in docker podman; do
        command -v "$engine" >/dev/null || continue
        engine_command=("$engine")
        list=$("${engine_command[@]}" ps --format '{{.ID}} {{.Image}} {{.Names}}' 2>/dev/null) || list=
        if [[ ${list,,} != *jellyfin* && ${SUDO_UID:-} =~ ^[0-9]+$ && -n ${SUDO_USER:-} && -d /run/user/$SUDO_UID ]]; then
            engine_command=(runuser -u "$SUDO_USER" -- env "XDG_RUNTIME_DIR=/run/user/$SUDO_UID" "$engine")
            list=$("${engine_command[@]}" ps --format '{{.ID}} {{.Image}} {{.Names}}' 2>/dev/null) || list=
        fi
        while read -r container image name; do
            [[ -n $container && ${image,,} == *jellyfin* ]] || continue
            mode="$engine ($name)"
            container_detected=1
            mounts=$("${engine_command[@]}" inspect --format '{{range .Mounts}}{{if eq .Type "bind"}}{{printf "%s\t%s\n" .Source .Destination}}{{end}}{{end}}' "$container" 2>/dev/null) || mounts=
            port=$("${engine_command[@]}" port "$container" 8096/tcp 2>/dev/null | awk -F: '$NF ~ /^[0-9]+$/ && !found {print $NF; found=1}') || port=
            [[ -z $port ]] || suggested_port=$port
            return 0
        done <<< "$list"
    done
    if command -v systemctl >/dev/null && systemctl is-active --quiet jellyfin.service; then mode='Linux service (systemd)'
    elif command -v jellyfin >/dev/null; then mode='Native Linux installation'; fi
    return 0
}

map_folder() {
    local path=$1 source target best= mapped=
    while IFS=$'\t' read -r source target; do
        [[ -n $source && $target == /* && $target != / ]] || continue
        if [[ ( $path == "$target" || $path == "$target/"* ) && ${#target} -gt ${#best} ]]; then
            best=$target
            mapped=${source%/}${path#"$target"}
        fi
    done <<< "$mounts"
    printf '%s' "$mapped"
}

suggest_library() {
    local label=$1 source target candidate physical match= match_path=
    while IFS=$'\t' read -r source target; do
        [[ -n $source && $target == /* && $target != / ]] || continue
        for candidate in "$target" "$target/$label" "$target/${label,,}"; do
            [[ ${candidate##*/} == "$label" || ${candidate##*/} == "${label,,}" ]] || continue
            physical=$(map_folder "$candidate")
            [[ -n $physical && -d $physical ]] || continue
            if [[ -n $match ]]; then
                [[ $match_path -ef $physical ]] || return 0
            else
                match=$candidate
                match_path=$physical
            fi
        done
    done <<< "$mounts"
    printf '%s' "$match"
}

read_library() {
    local label=$1 default target physical
    default=$(suggest_library "$label")
    printf '\n%s folder. Use the path from Jellyfin Dashboard > Libraries.\n' "$label"
    while :; do
        target=$(ask_default "$label folder in Jellyfin (type - to skip)" "$default")
        if [[ -z $target || $target == - ]]; then return 0; fi
        target=${target%/}
        if [[ $target != /* || $target == *//* || $target/ == */../* || $target/ == */./* || $target == *$'\t'* || $target == *$'\r'* ]]; then
            printf 'Enter a full absolute path, such as /media/%s.\n' "$label" >&2
            continue
        fi
        physical=$(map_folder "$target")
        if [[ -z $physical ]]; then
            if [[ $container_detected == 0 ]]; then physical=$target
            else physical=$(ask_default "$label folder on the Linux host (outside the container)" ''); fi
        fi
        if [[ $physical != /* ]]; then printf 'Enter a full Linux folder path.\n' >&2; continue; fi
        if [[ ! -d $physical ]]; then
            if [[ ! -d ${physical%/*} || -e $physical ]]; then
                printf 'The parent folder must already exist. Check the path and try again.\n' >&2; continue
            fi
            if ! confirm "Create $physical?"; then continue; fi
            validate_media_path "$(realpath -e -- "${physical%/*}")/${physical##*/}" || continue
            mkdir -m 0755 -- "$physical" || fail 'Unable to create the media folder.'
        fi
        physical=$(realpath -e -- "$physical") || fail 'Unable to resolve the media folder.'
        validate_media_path "$physical" || continue
        library_labels+=("$label")
        if [[ $label == Movies ]]; then library_kinds+=(movies); else library_kinds+=(tv); fi
        host_paths+=("$physical")
        jellyfin_paths+=("$target")
        printf '%s: %s -> %s\n' "$label" "$target" "$physical"
        return 0
    done
}

# Reads the libraries straight from Jellyfin's own configuration (root/default/<Library>/):
# the type from its "<type>.collection" file, the folders from options.xml or *.mblink files.
detect_libraries() {
    local config= base dir name kind label path physical suffix count=0
    local -a roots=() paths=()
    if [[ -n $mounts ]]; then
        config=$(printf '%s\n' "$mounts" | awk -F '\t' '$2 == "/config" {print $1; exit}')
    fi
    [[ -z $config ]] || roots+=("$config/data/root/default" "$config/root/default")
    roots+=(/var/lib/jellyfin/root/default /var/lib/jellyfin/data/root/default)
    for base in "${roots[@]}"; do [[ -d $base ]] && break; base=; done
    [[ -n $base ]] || return 1
    printf '\nJellyfin libraries found in %s:\n' "$base"
    for dir in "$base"/*/; do
        [[ -d $dir ]] || continue
        dir=${dir%/}
        name=${dir##*/}
        kind=$(find "$dir" -maxdepth 1 -name '*.collection' -printf '%f\n' 2>/dev/null | head -n 1)
        kind=${kind%.collection}
        case "$kind" in
            tvshows) kind=tv ;;
            movies) kind=movies ;;
            ''|mixed)
                # A Mixed library (or one without a type file) may hold shows; the user decides.
                if confirm_manual_only "  $name has mixed content. Share it and search it for shows?"; then kind=tv
                else printf '  %s: skipped\n' "$name"; continue; fi ;;
            *) printf '  %s (%s): skipped, only Shows and Movies libraries are shared\n' "$name" "$kind"; continue ;;
        esac
        paths=()
        if [[ -f $dir/options.xml ]]; then
            while IFS= read -r path; do
                path=${path//&lt;/<}; path=${path//&gt;/>}; path=${path//&quot;/\"}; path=${path//&apos;/\'}; path=${path//&amp;/&}
                [[ -n $path ]] && paths+=("$path")
            done < <(grep -o '<Path>[^<]*</Path>' "$dir/options.xml" | sed 's|^<Path>||; s|</Path>$||')
        fi
        if (( ${#paths[@]} == 0 )); then
            while IFS= read -r path; do [[ -n $path ]] && paths+=("$path"); done < <(cat "$dir"/*.mblink 2>/dev/null; printf '\n')
        fi
        label=$(printf '%s' "$name" | tr -cd 'A-Za-z0-9')
        [[ -n $label ]] || label="Library$((count + 1))"
        suffix=
        for path in "${paths[@]}"; do
            path=${path%/}
            physical=$(map_folder "$path")
            [[ -n $physical || $container_detected == 1 ]] || physical=$path
            if [[ -z $physical || ! -d $physical ]]; then
                printf '  %s: %s is not reachable on this server, skipped\n' "$name" "$path"; continue
            fi
            physical=$(realpath -e -- "$physical") || continue
            if ! validate_media_path "$physical" 2>/dev/null; then
                printf '  %s: %s cannot be shared, skipped\n' "$name" "$physical"; continue
            fi
            while [[ " ${library_labels[*]} Upload " == *" $label$suffix "* ]]; do suffix=$(( ${suffix:-1} + 1 )); done
            library_labels+=("$label$suffix")
            library_kinds+=("$kind")
            host_paths+=("$physical")
            jellyfin_paths+=("$path")
            count=$((count + 1))
            printf '  %s (%s): %s -> %s\n' "$label$suffix" "$( [[ $kind == tv ]] && echo Shows || echo Movies )" "$path" "$physical"
        done
    done
    (( count > 0 ))
}

validate_media_path() {
    case "$1" in /|//|/home|/srv|/mnt|/media|/var|/root|/root/*|/etc|/etc/*|/proc|/proc/*|/sys|/sys/*|/dev|/dev/*|/var/lib/docker|/var/lib/docker/*|/var/lib/containers|/var/lib/containers/*)
        printf 'Choose a media folder inside the drive.\n' >&2; return 1 ;;
    esac
    if [[ $1 == *[%#\;]* || $1 == *$'\n'* || $1 == *$'\r'* || $1 == *$'\t'* || $1 == *\\* ]]; then
        printf 'Choose a path without Samba configuration characters.\n' >&2; return 1
    fi
}

# Without --manual, setup takes every detected value and answers its own questions; only the Samba
# password is asked (by smbpasswd), the first time.
ask_default() {
    local label=$1 default=$2 value
    if (( ! manual )); then printf '%s: %s\n' "$label" "$default" >&2; printf '%s' "$default"; return 0; fi
    read -r -p "$label [$default]: " value || fail 'Unable to read input. Run this file in a Linux terminal.'
    printf '%s' "${value:-$default}"
}

confirm() {
    local reply
    if (( ! manual )); then printf '%s yes\n' "$1" >&2; return 0; fi
    read -r -p "$1 [y/N]: " reply || fail 'Unable to read confirmation from the terminal.'
    case "$reply" in y|Y|yes|Yes) return 0 ;; *) return 1 ;; esac
}

# For choices that should stay off unless the user picks them (--manual).
confirm_manual_only() {
    if (( ! manual )); then printf '%s no (run with --manual to choose)\n' "$1" >&2; return 1; fi
    confirm "$1"
}

share_exists() {
    awk -v name="$share" '
        tolower($0) ~ /^[[:space:]]*\[/ {
            section=$0; sub(/^[[:space:]]*\[/,"",section); sub(/\].*$/,"",section)
            if (tolower(section)==tolower(name)) found=1
        }
        END {exit !found}'
}

print_settings() {
    local index settings_file
    printf '\nOpen Jellyfin Library on Windows and go to Settings > Edit Destination or Add Server.\n'
    printf 'Jellyfin server URL: %s\n' "$jellyfin_url"
    for index in "${!library_labels[@]}"; do
        printf '%s folder in Jellyfin: %s\n' "${library_labels[index]}" "${jellyfin_paths[index]}"
        printf '%s Windows share: %s\n' "${library_labels[index]}" "${windows_shares[index]}"
    done
    printf '\nThe library shares are read-only. Upload share: %s\n' "$upload_share"
    printf 'If Explorer asks you to sign in, use your Samba account: %s\n' "$smb_user"
    if settings_file=$(mktemp -t jellyfin-windows.XXXXXX.txt); then
        {
            printf 'JellyfinLibrarySettings=3\nServer=%s\nUploadShare=%s\n' "$jellyfin_url" "$upload_share"
            # One line per library: label|kind|Windows share|folder in Jellyfin (the folder is last, it may contain |).
            for index in "${!library_labels[@]}"; do
                printf 'Library=%s|%s|%s|%s\n' "${library_labels[index]}" "${library_kinds[index]}" \
                    "${windows_shares[index]}" "${jellyfin_paths[index]}"
            done
        } > "$settings_file"
        if [[ ${SUDO_UID:-} =~ ^[0-9]+$ ]]; then chown -- "$SUDO_UID" "$settings_file" || true; fi
        # A copy on the upload share lets the Windows app set itself up from the server address and password alone.
        if [[ -d $spool && ! -L $spool && ! -L $spool/jellyfin-settings.txt ]]; then
            cp -- "$settings_file" "$spool/jellyfin-settings.txt" && chmod 0644 -- "$spool/jellyfin-settings.txt" || true
        fi
        printf '\nOn Windows: open Jellyfin Library, choose Connect to Server, and enter %s and the Samba password.\n' "$server"
        printf '(Settings file, if you set up the app by hand: %s)\n' "$settings_file"
    fi
}

config_override= manual=0
original_args=("$@")
usage='Usage: bash setup-jellyfin-share.sh [--manual] [--smb-conf /path/smb.conf]'
while (( $# )); do
    case "$1" in
        --manual) manual=1; shift ;;
        --smb-conf) (( $# >= 2 )) || fail "$usage"; config_override=$2; shift 2 ;;
        *) fail "$usage" ;;
    esac
done

[[ "$(uname -s)" == Linux ]] || fail 'Run this file on the Linux server.'
script_path=$(realpath -e -- "${BASH_SOURCE[0]}")
if [[ ! -t 0 && ! -p /dev/stdin && ! -f /dev/stdin ]]; then
    open_setup_terminal "$script_path" "${original_args[@]}" || fail 'Extract the ZIP, open a terminal in that folder and run: bash setup-jellyfin-share.sh'
fi
if [[ "$(id -u)" != 0 ]]; then
    command -v sudo >/dev/null || fail 'Run setup from an administrator account on the Linux server.'
    if sudo -- env JELLYFIN_SETUP_CHILD=1 bash "$script_path" "${original_args[@]}"; then exit 0; else exit $?; fi
fi

log=$(mktemp -t jellyfin-setup.XXXXXX.log) || fail 'Unable to create the diagnostic file.'
if [[ ${SUDO_GID:-} =~ ^[0-9]+$ ]]; then chgrp -- "$SUDO_GID" "$log" && chmod 0640 -- "$log" || true; fi
# Everything shown on screen also goes into the log, so one file holds the whole run.
exec 3>&1 4>&2
exec > >(tee -a "$log") 2>&1
tee_pid=$!
record "Setup started $(date -Is) $( (( manual )) && echo '(manual)' || echo '(automatic)')"
stage='detecting the server'
distribution=$(awk -F= '$1=="PRETTY_NAME" {gsub(/^"|"$/, "", $2); print $2; exit}' /etc/os-release 2>/dev/null || true)
mounts= suggested_port=8096 container_detected=0
detect_server
printf 'Linux: %s\nJellyfin: %s\n' "${distribution:-Unknown}" "$mode"
record "Linux: ${distribution:-Unknown}; Jellyfin: $mode"
if [[ -n $mounts ]]; then
    printf 'Container folder mappings (host -> Jellyfin):\n'
    printf '%s\n' "$mounts" | awk -F '\t' 'NF == 2 && $2 !~ /^\/(config|cache|etc|usr)(\/|$)/ {print "  " $1 " -> " $2}'
fi

printf '%s\n' 'Share a Jellyfin Library Folder with Windows' \
    'Setup checks for Samba and installs it using your package manager if needed.'

detected_address=$(suggest_address || true)
if (( ! manual )) && [[ -z $detected_address ]]; then
    fail "The server's network address could not be found. Run setup again and type it: bash setup-jellyfin-share.sh --manual"
fi
server=$(ask_default 'Server address on the network' "$detected_address")
[[ $server =~ ^[A-Za-z0-9][A-Za-z0-9.-]*$ ]] || fail 'Enter an IPv4 address or hostname only.'
jellyfin_url=$(ask_default 'Jellyfin URL as accessed from Windows' "http://$server:$suggested_port")
[[ $jellyfin_url =~ ^https?://[^[:space:]@?#]+$ ]] || fail 'Enter the full HTTP or HTTPS URL without sign-in details.'

stage='selecting the media folders'
library_labels=() library_kinds=() host_paths=() jellyfin_paths=() windows_shares=() shares=() new_shares=()
if detect_libraries && confirm 'Share these libraries with Windows (read-only)?'; then
    :
else
    (( manual )) || fail "Jellyfin's library list was not found. Run setup again with your folders: bash setup-jellyfin-share.sh --manual"
    library_labels=() library_kinds=() host_paths=() jellyfin_paths=()
    printf '\nUse the paths in Jellyfin Dashboard > Libraries. Anime uses a Shows or Mixed library. Movies uses a Movies library. Type - to skip a folder.\n'
    read_library Anime
    read_library Movies
    # More Shows libraries (such as a separate TV library) are searched for existing shows too.
    while confirm 'Add another Shows library?'; do
        extra=$(ask_default 'Library name, letters and digits only' 'Shows')
        extra=$(printf '%s' "$extra" | tr -cd 'A-Za-z0-9')
        if [[ -z $extra || $extra == Movies ]]; then printf 'Choose another name.\n' >&2; continue; fi
        suffix=
        while [[ " ${library_labels[*]} Upload " == *" $extra$suffix "* ]]; do suffix=$(( ${suffix:-1} + 1 )); done
        read_library "$extra$suffix"
    done
fi
(( ${#host_paths[@]} > 0 )) || fail 'Choose at least one media folder.'
for first in "${!host_paths[@]}"; do
    for second in "${!host_paths[@]}"; do
        (( first < second )) || continue
        if [[ ${host_paths[first]} == "${host_paths[second]}" || ${host_paths[first]} == "${host_paths[second]}/"* ||
              ${host_paths[second]} == "${host_paths[first]}/"* || ${jellyfin_paths[first]} == "${jellyfin_paths[second]}" ]]; then
            fail "Library folders must be separate, with no folder inside another: ${host_paths[first]} and ${host_paths[second]}"
        fi
    done
done

smb_user=$(ask_default 'Windows share account (setup creates it if needed)' 'jellyfin-windows')
[[ $smb_user =~ ^[A-Za-z_][A-Za-z0-9_.-]*$ ]] || fail 'Enter a valid Linux account name.'
user_id=$(id -u "$smb_user" 2>/dev/null || true)
[[ $user_id != 0 ]] || fail 'Use a dedicated account or a regular non-root account for the share.'
printf '\nShare account: %s\n' "$smb_user"
confirm 'Set up Samba and grant this account access to the selected folders?' || { printf 'Setup canceled.\n'; exit 0; }

stage='installing or checking Samba'
if ! command -v smbd >/dev/null || ! command -v testparm >/dev/null; then
    if command -v ss >/dev/null && [[ -n "$(ss -H -ltn 'sport = :445' 2>/dev/null)" ]]; then
        fail 'Another file-sharing service already uses port 445. Share the library folder through that service and use its share path in the Windows app.'
    fi
    printf '\nInstalling Samba…\n'
    install_packages samba || fail 'Unable to install Samba. Check the server'\''s network connection and package repository.'
fi
for tool in smbd testparm smbcontrol pdbedit smbpasswd realpath runuser mktemp awk cp cmp mv sha256sum; do
    command -v "$tool" >/dev/null || fail "The $tool command is required to complete Samba setup."
done
if [[ -z $user_id ]]; then
    nologin_path=$(command -v nologin) || fail 'Unable to find nologin to create the share account.'
    useradd --system --no-create-home --shell "$nologin_path" -- "$smb_user" || fail 'Unable to create the share account.'
fi
stage='checking media folder permissions'
for host_path in "${host_paths[@]}"; do
    ensure_acl_tool
    printf 'Granting read access to %s…\n' "$host_path"
        parent=${host_path%/*}
        ancestors=()
        while [[ -n $parent ]]; do ancestors=("$parent" "${ancestors[@]}"); parent=${parent%/*}; done
        for parent in "${ancestors[@]}"; do
            if ! runuser -u "$smb_user" -- test -x "$parent"; then
                setfacl -m "u:$smb_user:--x" -- "$parent" || fail "Unable to grant access through $parent. Check if the drive supports Linux permissions."
            fi
        done
        find -P "$host_path" -xdev -type d -exec setfacl -m "u:$smb_user:r-x,d:u:$smb_user:r-x" -- {} + || fail 'Unable to set folder permissions. Check that the drive supports ACLs.'
        find -P "$host_path" -xdev -type f -exec setfacl -m "u:$smb_user:r--" -- {} + || fail 'Unable to set permissions on the library files.'
        runuser -u "$smb_user" -- sh -c 'test -r "$1" && test -x "$1"' sh "$host_path" ||
            fail 'The share account cannot read this folder.'
    if [[ $smb_user != jellyfin ]] && id -u jellyfin >/dev/null 2>&1; then
        ensure_acl_tool
        find -P "$host_path" -xdev -type d -exec setfacl -m 'd:u:jellyfin:r-x' -- {} + ||
            fail 'Unable to grant Jellyfin read access to new files.'
    fi
done

stage='reading the Samba configuration'
config_path=$config_override
if [[ -z $config_path ]]; then
    config_path=$(smbd -b | awk '/^[[:space:]]*CONFIGFILE:/ && !found {sub(/^[[:space:]]*CONFIGFILE:[[:space:]]*/, ""); print; found=1}')
    config_path=${config_path:-/etc/samba/smb.conf}
fi
[[ $config_path == /* && -f $config_path ]] || fail 'smb.conf was not found. Use --smb-conf to specify its path.'
config_path=$(realpath -e -- "$config_path")
config_dir=${config_path%/*}
config_hash=$(sha256sum < "$config_path")
if ! current=$(testparm -s "$config_path" 2>>"$log"); then fail 'Fix the existing Samba configuration before adding shares.'; fi
for index in "${!library_labels[@]}"; do
    host_path=${host_paths[index]}
    base="Jellyfin${library_labels[index]}"
    share=$base suffix=2 reuse=0
    while share_exists <<< "$current"; do
        existing_path=$(testparm -s --section-name="$share" --parameter-name=path "$config_path" 2>>"$log")
        existing_users=$(testparm -s --section-name="$share" '--parameter-name=valid users' "$config_path" 2>>"$log")
        existing_read_only=$(testparm -s --section-name="$share" '--parameter-name=read only' "$config_path" 2>>"$log")
        existing_guest=$(testparm -s --section-name="$share" '--parameter-name=guest ok' "$config_path" 2>>"$log")
        if [[ $existing_path == "$host_path" && $existing_users == "$smb_user" && ${existing_guest,,} == no ]]; then
            existing_read_list=$(testparm -s --section-name="$share" '--parameter-name=read list' "$config_path" 2>>"$log")
            existing_write_list=$(testparm -s --section-name="$share" '--parameter-name=write list' "$config_path" 2>>"$log")
            if [[ ${existing_read_only,,} == yes && $existing_read_list == "$smb_user" && -z $existing_write_list ]]; then reuse=1; fi
            break
        fi
        share="$base$suffix"
        suffix=$((suffix + 1))
    done
    shares[index]=$share
    printf -v 'windows_shares[index]' '\\\\%s\\%s' "$server" "$share"
    if [[ $reuse == 0 ]]; then new_shares+=("$index"); fi
done

upload_name=JellyfinUpload
runtime="$config_dir/jellyfin-library-upload"
old_spool="$runtime/incoming"
# Uploads wait on the media drive, beside the first library folder, not on the system disk.
upload_root=${host_paths[0]%/*}
[[ -n $upload_root ]] || fail 'Choose a media folder inside a drive folder, not directly under /.'
spool="$upload_root/.jellyfin-upload"
for host_path in "${host_paths[@]}"; do
    [[ $spool != "$host_path" && $spool != "$host_path/"* ]] || fail 'The upload folder would be inside a library folder.'
done
printf -v upload_share '\\\\%s\\%s' "$server" "$upload_name"
if [[ ! -x /usr/bin/python3 ]] && ! command -v python3 >/dev/null; then
    install_packages python3 || fail 'Unable to install Python 3 for the upload service.'
fi
[[ -f ${script_path%/*}/publish-media.py ]] || fail 'Extract the whole ZIP. publish-media.py must be beside this script.'
[[ ! -L $runtime && ! -L $spool ]] || fail 'The upload service directories must be real folders.'
install -d -m 0711 -- "$runtime" || fail 'Unable to create the upload service directory.'
smb_group=$(id -g "$smb_user") || fail 'Unable to read the share account group.'
install -d -m 0700 -o "$smb_user" -g "$smb_group" -- "$spool" || fail 'Unable to create the upload folder on the media drive.'
runuser -u "$smb_user" -- sh -c 'test -w "$1" && test -x "$1"' sh "$spool" ||
    fail 'The share account cannot use the upload folder on the media drive.'
share=$upload_name
if share_exists <<< "$current"; then
    actual=$(testparm -s --section-name="$share" --parameter-name=path "$config_path" 2>>"$log")
    actual_user=$(testparm -s --section-name="$share" '--parameter-name=valid users' "$config_path" 2>>"$log")
    [[ $actual_user == "$smb_user" ]] || fail 'JellyfinUpload is already used by another account.'
    if [[ $actual != "$spool" ]]; then
        [[ $actual == "$old_spool" ]] || fail 'JellyfinUpload is already used by another folder.'
        move_upload=1
    fi
else
    add_upload=1
fi

protect_shares=()
while read -r share; do
    [[ $share =~ ^Jellyfin[A-Za-z0-9]+$ && $share != JellyfinUpload ]] || continue
    actual=$(testparm -s --section-name="$share" --parameter-name=path "$config_path" 2>>"$log")
    actual_user=$(testparm -s --section-name="$share" '--parameter-name=valid users' "$config_path" 2>>"$log")
    [[ $actual_user == "$smb_user" ]] || continue
    for host_path in "${host_paths[@]}"; do
        [[ $actual == "$host_path" ]] || continue
        actual_mode=$(testparm -s --section-name="$share" '--parameter-name=read only' "$config_path" 2>>"$log")
        actual_read=$(testparm -s --section-name="$share" '--parameter-name=read list' "$config_path" 2>>"$log")
        actual_write=$(testparm -s --section-name="$share" '--parameter-name=write list' "$config_path" 2>>"$log")
        if [[ ${actual_mode,,} != yes || $actual_read != "$smb_user" || -n $actual_write ]]; then
            protect_shares+=("$share")
        fi
    done
done < <(awk '/^[[:space:]]*\[/ {sub(/^.*\[/,""); sub(/\].*$/,""); print}' <<< "$current")

stage='registering the Samba account'
accounts=$(pdbedit --configfile="$config_path" -L) || fail 'Unable to read Samba accounts.'
if ! printf '%s\n' "$accounts" | awk -F: -v user="$smb_user" '$1 == user {found=1} END {exit !found}'; then
    printf '\nSet a Samba password for %s. Windows requests it when you first open the share.\n' "$smb_user"
    smbpasswd -c "$config_path" -a "$smb_user" || fail 'Unable to register the Samba account.'
fi
stage='enabling the local upload service'
publisher=$(command -v python3)
install -m 0644 -- "${script_path%/*}/publish-media.py" "$runtime/publish-media.py"
# alass beside publish-media.py lets the server sync subtitles to the video (it also needs ffmpeg and ffprobe);
# without it the Windows app syncs them itself. Its license goes with it.
if [[ -f ${script_path%/*}/alass-linux64 ]]; then
    install -m 0755 -- "${script_path%/*}/alass-linux64" "$runtime/alass-linux64" ||
        fail 'Unable to install alass-linux64 for subtitle sync.'
    [[ ! -f ${script_path%/*}/alass-LICENSE.txt ]] ||
        install -m 0644 -- "${script_path%/*}/alass-LICENSE.txt" "$runtime/alass-LICENSE.txt" || true
    if [[ ! -x /usr/lib/jellyfin-ffmpeg/ffmpeg ]] && ! { command -v ffmpeg && command -v ffprobe; } >/dev/null; then
        printf 'Subtitle sync on the server also needs ffmpeg (apt install ffmpeg); until then the Windows app syncs subtitles.\n'
    fi
else
    printf 'alass-linux64 is not beside this script: subtitles are synced by the Windows app, not on the server.\n'
fi
unit_quote() {
    local argument=$1
    argument=${argument//\\/\\\\}; argument=${argument//\"/\\\"}; argument=${argument//%/%%}
    printf '"%s"' "$argument"
}
command_line= writable_paths=
unit_args=("$publisher" "$runtime/publish-media.py" "$spool")
for index in "${!library_labels[@]}"; do unit_args+=("${library_labels[index]}" "${library_kinds[index]}" "${host_paths[index]}"); done
for argument in "${unit_args[@]}"; do
    command_line+=" $(unit_quote "${argument//\$/\$\$}")"
done
# The service moves an upload into its library with a rename, which only works inside one mount. When every
# library sits in the upload folder's parent, that parent is the single writable path; otherwise each folder is.
shared_parent=1 readonly_paths=
for path in "${host_paths[@]}"; do [[ $path == "$upload_root/"* ]] || shared_parent=0; done
if (( shared_parent )); then
    writable_paths=" $(unit_quote "$upload_root")"
    # Everything else in that parent (other apps' folders) stays read-only for the service. The leading "-"
    # lets the service start even if one of these folders is deleted later.
    for entry in "$upload_root"/* "$upload_root"/.[!.]* "$upload_root"/..?*; do
        [[ -e $entry && ! -L $entry && $entry != "$spool" ]] || continue
        keep=0
        for path in "${host_paths[@]}"; do [[ $path == "$entry" || $path == "$entry/"* ]] && keep=1; done
        (( keep )) || readonly_paths+=" $(unit_quote "-$entry")"
    done
else for path in "$spool" "${host_paths[@]}"; do writable_paths+=" $(unit_quote "$path")"; done; fi
cat > "$runtime/jellyfin-library-upload.service" <<EOF
[Unit]
Description=Publish completed Jellyfin media uploads
# Many uploads in a row start it many times; systemd's start limit would otherwise stop it for good.
StartLimitIntervalSec=0
[Service]
Type=oneshot
ExecStart=$command_line
# A run that hangs would hold every later upload: while it is "activating" the folder watch and the timer
# only fold into it. Past this it is ended, and the timer starts a fresh run (unfinished requests stay queued).
# Generous, because a long batch of subtitle syncs (up to 15 minutes each) is normal work.
TimeoutStartSec=2h
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ReadWritePaths=$writable_paths
${readonly_paths:+ReadOnlyPaths=$readonly_paths}
RestrictAddressFamilies=AF_UNIX
EOF
cat > "$runtime/jellyfin-library-upload.timer" <<'EOF'
[Unit]
Description=Process incoming Jellyfin media files
[Timer]
OnBootSec=1min
# Counted from each start, so it keeps firing even after a failed run (OnUnitInactiveSec would not).
OnUnitActiveSec=2min
[Install]
WantedBy=timers.target
EOF
# Runs as soon as something changes in the upload folder; the timer above is only a slow fallback.
cat > "$runtime/jellyfin-library-upload.path" <<EOF
[Unit]
Description=Watch the Jellyfin upload folder
[Path]
PathChanged=${spool//%/%%}
Unit=jellyfin-library-upload.service
# A burst of uploads must not trip the trigger limit (it would stop watching until restarted).
TriggerLimitIntervalSec=0
[Install]
WantedBy=paths.target
EOF
systemctl link "$runtime/jellyfin-library-upload.service" "$runtime/jellyfin-library-upload.timer" \
    "$runtime/jellyfin-library-upload.path" || fail 'Unable to register the upload service with systemd.'
systemctl daemon-reload || fail 'Unable to reload systemd.'
systemctl enable jellyfin-library-upload.timer jellyfin-library-upload.path || fail 'Unable to enable the upload service on Debian.'
systemctl reset-failed jellyfin-library-upload.service jellyfin-library-upload.path 2>/dev/null || true
systemctl restart jellyfin-library-upload.timer jellyfin-library-upload.path || fail 'Unable to start the upload service on Debian.'

stage='starting or updating Samba'
if (( ${#new_shares[@]} == 0 && ${#protect_shares[@]} == 0 && ${add_upload:-0} == 0 && ${move_upload:-0} == 0 )); then
    ensure_samba_running || fail 'Unable to start the existing Samba share.'
    printf '\nThe existing share is ready to use.\n'
    finish_setup
    exit 0
fi

lock="$config_dir/.jellyfin-share-setup.lock"
mkdir -- "$lock" || fail 'Unable to lock the Samba configuration folder for editing.'
draft=
backup=
installed=0
complete=0
installed_hash=
cleanup() {
    local rollback
    if [[ $installed == 1 && $complete == 0 ]]; then
        if [[ "$(sha256sum < "$config_path")" != "$installed_hash" ]]; then
            printf 'The configuration changed after installation. Backup: %s\n' "$backup" >&2
        elif rollback=$(mktemp -- "$config_dir/.jellyfin-rollback.XXXXXX") &&
           cp -a -- "$backup" "$rollback" && mv -f -- "$rollback" "$config_path"; then
            smbcontrol --configfile="$config_path" smbd reload-config >/dev/null 2>&1 || true
            printf 'Restored the previous Samba configuration. Backup: %s\n' "$backup" >&2
        else
            printf 'Unable to restore the Samba configuration automatically. Backup: %s\n' "$backup" >&2
        fi
    fi
    [[ -z $draft || ! -e $draft ]] || rm -f -- "$draft" || true
    rmdir -- "$lock" || true
}

backup=$(mktemp -- "$config_dir/.smb.conf.jellyfin-backup.XXXXXX")
draft=$(mktemp -- "$config_dir/.smb.conf.jellyfin-draft.XXXXXX")
cp -a -- "$config_path" "$backup"
[[ $(sha256sum < "$backup") == "$config_hash" ]] || fail 'The Samba configuration changed during setup. Run setup again.'
if ! current=$(testparm -s "$backup" 2>>"$log"); then fail 'Unable to read the Samba configuration backup.'; fi
cp -a -- "$backup" "$draft"
for index in "${new_shares[@]}"; do
    share=${shares[index]}
    if share_exists <<< "$current"; then
        if [[ " ${protect_shares[*]} " == *" $share "* ]]; then continue; fi
        fail 'A share name appeared during setup. Run setup again.'
    fi
    printf '\n[%s]\n    path = %s\n    valid users = %s\n    read list = %s\n    write list =\n    read only = yes\n    guest ok = no\n    browseable = yes\n' \
        "$share" "${host_paths[index]}" "$smb_user" "$smb_user" >> "$draft"
done
for share in "${protect_shares[@]}"; do
    printf '\n[%s]\n    read list = %s\n    write list =\n    read only = yes\n' "$share" "$smb_user" >> "$draft"
done
if [[ ${add_upload:-0} == 1 ]]; then
    printf '\n[%s]\n    path = %s\n    valid users = %s\n    read only = no\n    guest ok = no\n    follow symlinks = no\n    wide links = no\n' \
        "$upload_name" "$spool" "$smb_user" >> "$draft"
elif [[ ${move_upload:-0} == 1 ]]; then
    printf '\n[%s]\n    path = %s\n' "$upload_name" "$spool" >> "$draft"
fi
if ! testparm -s "$draft" >/dev/null 2>>"$log"; then fail 'Samba rejected the proposed configuration.'; fi
effective=$(testparm -s --section-name="$upload_name" --parameter-name=path "$draft" 2>>"$log")
[[ $effective == "$spool" ]] || fail 'The upload share path differs from the upload folder.'
for index in "${new_shares[@]}"; do
    effective=$(testparm -s --section-name="${shares[index]}" --parameter-name=path "$draft" 2>>"$log")
    [[ $effective == "${host_paths[index]}" ]] || fail 'A Samba share path differs from the selected folder.'
done
for share in "${shares[@]}" "${protect_shares[@]}"; do
    actual_mode=$(testparm -s --section-name="$share" '--parameter-name=read only' "$draft" 2>>"$log")
    actual_read=$(testparm -s --section-name="$share" '--parameter-name=read list' "$draft" 2>>"$log")
    actual_write=$(testparm -s --section-name="$share" '--parameter-name=write list' "$draft" 2>>"$log")
    [[ ${actual_mode,,} == yes && $actual_read == "$smb_user" && -z $actual_write ]] || fail 'Unable to verify read-only access for every library share.'
done

cmp -s -- "$config_path" "$backup" || fail 'The Samba configuration changed during setup. Run setup again.'
installed_hash=$(sha256sum < "$draft")
installed=1
mv -f -- "$draft" "$config_path"
if ! ensure_samba_running; then fail 'Unable to start Samba or reload its configuration.'; fi
complete=1
for share in "${protect_shares[@]}"; do
    smbcontrol --configfile="$config_path" smbd close-share "$share" ||
        fail 'The configuration is now read-only, but an existing connection could not be closed. Restart Samba before using the shares.'
done
# Uploads still waiting in the old upload folder move to the new one, so the service publishes them.
if [[ ${move_upload:-0} == 1 && -d $old_spool && ! -L $old_spool ]]; then
    moved=0
    for ready in "$old_spool"/*.ready; do
        [[ -f $ready && ! -L $ready ]] || continue
        key=${ready##*/}; key=${key%.ready}
        [[ $key =~ ^[a-f0-9]{32}$ && -f $old_spool/$key.upload && ! -L $old_spool/$key.upload ]] || continue
        [[ ! -e $spool/$key.upload && ! -e $spool/$key.ready ]] || continue
        if mv -- "$old_spool/$key.upload" "$spool/$key.upload" && mv -- "$ready" "$spool/$key.ready"; then
            chown -- "$smb_user:$smb_group" "$spool/$key.upload" "$spool/$key.ready" || true
            moved=$((moved + 1))
        fi
    done
    (( moved == 0 )) || printf 'Moved %s waiting upload(s) to the new upload folder.\n' "$moved"
fi
printf '\nShares are ready. Previous Samba configuration: %s\n' "$backup"
finish_setup
