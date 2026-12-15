#!/usr/bin/env bash
# One-time manual update for v2Flux installations whose built-in updater is
# broken (versions <= 8.0.5.5). Verifies the ZIP, backs up user data, applies
# the update from a staging directory and rolls back replaced files on failure.
#
# Usage:
#   scripts/manual-update/manual-update.sh \
#       --zip ~/Downloads/v2Flux-linux-64.zip \
#       --install ~/v2Flux \
#       --sums ~/Downloads/SHA256SUMS.txt
#
# Linux only. Windows users use manual-update.ps1.

set -euo pipefail

usage() {
    cat <<'EOF'
Usage: manual-update.sh --zip <file.zip> --install <dir> [options]

Options:
  --zip <file>              release ZIP to install (required)
  --install <dir>           existing v2Flux directory (required)
  --sums <file>             SHA256SUMS.txt from the same release tag
  --expected-sha256 <hex>   expected SHA-256 of the ZIP
  --backup-dir <dir>        where to store guiConfigs/binConfigs backup
  --dry-run                 verify and print the plan, change nothing
  --force                   do not stop when v2rayN is running
  -h, --help                this help
EOF
}

die() {
    printf 'ОШИБКА: %s\n' "$*" >&2
    exit 1
}

ZIP=""
INSTALL=""
SUMS=""
EXPECTED=""
BACKUP_DIR=""
DRY_RUN=0
FORCE=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --zip) ZIP="${2:-}"; shift 2 ;;
        --install) INSTALL="${2:-}"; shift 2 ;;
        --sums) SUMS="${2:-}"; shift 2 ;;
        --expected-sha256) EXPECTED="${2:-}"; shift 2 ;;
        --backup-dir) BACKUP_DIR="${2:-}"; shift 2 ;;
        --dry-run) DRY_RUN=1; shift ;;
        --force) FORCE=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) die "неизвестный аргумент: $1" ;;
    esac
done

[[ -n "$ZIP" ]] || die "укажите --zip"
[[ -n "$INSTALL" ]] || die "укажите --install"
[[ -f "$ZIP" ]] || die "ZIP не найден: $ZIP"
[[ -d "$INSTALL" ]] || die "каталог установки не найден: $INSTALL"

INSTALL="$(cd "$INSTALL" && pwd -P)"
[[ -x "$INSTALL/v2rayN" || -f "$INSTALL/v2rayN" ]] || die "в $INSTALL нет v2rayN; это не папка установки v2Flux"

if [[ "$DRY_RUN" -eq 0 && "$FORCE" -eq 0 ]] && pgrep -x v2rayN >/dev/null 2>&1; then
    die "v2rayN запущен. Закройте приложение (трей -> выход) или передайте --force"
fi

actual_sha="$(sha256sum "$ZIP" | awk '{print $1}')"
if [[ -n "$EXPECTED" ]]; then
    expected_lc="$(printf '%s' "$EXPECTED" | tr '[:upper:]' '[:lower:]')"
    [[ "$actual_sha" == "$expected_lc" ]] || die "SHA-256 не совпал: $actual_sha != $expected_lc"
fi
if [[ -n "$SUMS" ]]; then
    [[ -f "$SUMS" ]] || die "файл сумм не найден: $SUMS"
    zip_name="$(basename "$ZIP")"
    expected_sum="$(awk -v name="$zip_name" '$2 == name { print $1; exit }' "$SUMS")"
    [[ -n "$expected_sum" ]] || die "в $SUMS нет строки для $zip_name"
    [[ "$actual_sha" == "$expected_sum" ]] || die "SHA-256 не совпал с $SUMS: $actual_sha != $expected_sum"
fi
printf 'SHA-256 ZIP: %s (совпал)\n' "$actual_sha"

stage="$(mktemp -d "${TMPDIR:-/tmp}/v2flux-stage.XXXXXX")"
rollback=""
cleanup() {
    rm -rf "$stage"
}
trap cleanup EXIT

unzip -q "$ZIP" -d "$stage"
mapfile -t roots < <(find "$stage" -mindepth 1 -maxdepth 1 -type d -printf '%f\n')
[[ "${#roots[@]}" -eq 1 ]] || die "в архиве должна быть ровно одна верхнеуровневая папка, найдено: ${#roots[@]}"
root="${roots[0]}"
root_dir="$stage/$root"
[[ -f "$root_dir/v2rayN" ]] || die "в архиве нет $root/v2rayN"

protected_rel=(
    "guiConfigs"
    "binConfigs"
    "guiNConfig.json"
    "guiNDB.db"
)

is_protected() {
    local rel="$1" prefix
    for prefix in "${protected_rel[@]}"; do
        if [[ "$rel" == "$prefix" || "$rel" == "$prefix/"* ]]; then
            return 0
        fi
    done
    return 1
}

is_kept_bin() {
    local rel="$1"
    [[ "$rel" == "bin/"* && -e "$INSTALL/$rel" ]]
}

# Plan first so --dry-run is accurate and failures happen before any change.
mapfile -t files < <(cd "$root_dir" && find . -type f -printf '%P\n' | sort)
plan=()
for rel in "${files[@]}"; do
    is_protected "$rel" && continue
    is_kept_bin "$rel" && continue
    plan+=("$rel")
done
[[ "${#plan[@]}" -gt 0 ]] || die "нечего устанавливать: все файлы пропущены"

printf 'Файлов к установке: %d (пропущено защищённых/пользовательских: %d)\n' \
    "${#plan[@]}" "$(( ${#files[@]} - ${#plan[@]} ))"
if [[ "$DRY_RUN" -eq 1 ]]; then
    printf 'DRY RUN: изменения не вносились. Backup был бы создан в %s\n' "${BACKUP_DIR:-$INSTALL/../v2flux-backup-<timestamp>}"
    exit 0
fi

timestamp="$(date +%Y%m%d-%H%M%S)"
if [[ -z "$BACKUP_DIR" ]]; then
    BACKUP_DIR="$INSTALL/../v2flux-backup-$timestamp"
fi
mkdir -p "$BACKUP_DIR"
for rel in guiConfigs binConfigs guiNConfig.json guiNDB.db; do
    if [[ -e "$INSTALL/$rel" ]]; then
        mkdir -p "$BACKUP_DIR/$(dirname "$rel")"
        cp -a "$INSTALL/$rel" "$BACKUP_DIR/$rel"
    fi
done
printf 'Резервная копия данных: %s\n' "$BACKUP_DIR"

# Save every file that will be overwritten so a failed copy can be undone.
rollback="$(mktemp -d "${TMPDIR:-/tmp}/v2flux-rollback.XXXXXX")"
restore_rollback() {
    local rel
    for rel in "${plan[@]}"; do
        if [[ -e "$rollback/$rel" ]]; then
            mkdir -p "$INSTALL/$(dirname "$rel")"
            cp -a "$rollback/$rel" "$INSTALL/$rel"
        else
            rm -f "$INSTALL/$rel"
        fi
    done
    printf 'Изменения отменены, установка восстановлена.\n' >&2
}

for rel in "${plan[@]}"; do
    if [[ -e "$INSTALL/$rel" ]]; then
        mkdir -p "$rollback/$(dirname "$rel")"
        cp -a "$INSTALL/$rel" "$rollback/$rel"
    fi
done

copy_failed=0
(
    cd "$root_dir" || exit 1
    for rel in "${plan[@]}"; do
        mkdir -p "$INSTALL/$(dirname "$rel")" || exit 1
        cp -a "$rel" "$INSTALL/$rel" || exit 1
    done
) || copy_failed=1

if [[ "$copy_failed" -ne 0 ]]; then
    restore_rollback
    rm -rf "$rollback"
    exit 1
fi

for rel in "v2rayN" "AmazTool" "AmazTool.next" "bin/xray/xray" "bin/mihomo/mihomo"; do
    [[ -f "$INSTALL/$rel" ]] && chmod +x "$INSTALL/$rel"
done

rm -rf "$rollback"
printf 'Готово: обновление установлено в %s\n' "$INSTALL"
printf 'Запустите ./v2rayN и проверьте версию: 8.0.5-07+ показывает «Помощь -> О программе», для 8.0.5.6 — README-LINUX.txt.\n'
