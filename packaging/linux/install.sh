#!/bin/bash
# Installs Blackbook, or replaces an older version. DESTDIR installs below another directory instead.
set -euo pipefail
umask 022

fail() {
  echo "$*" >&2
  exit 1
}

main() {
  local root=${DESTDIR:-} file
  local opt=$root/opt/blackbook link=$root/usr/local/bin/blackbook
  local programs=(blackbook blackbook-app uninstall.sh)
  local units=(blackbook-service.service blackbook-sleep.service)
  local data=(libSkiaSharp.so libHarfBuzzSharp.so blackbook.png LICENSE NOTICE)

  cd "$(dirname "${BASH_SOURCE[0]}")"
  [ "$(uname -s) $(uname -m)" = "Linux x86_64" ] || fail "Blackbook needs 64-bit Linux on an Intel or AMD processor (x86_64). Nothing was changed."
  for file in "${programs[@]}" "${data[@]}" "${units[@]}" blackbook.desktop local.blackbook.policy; do
    [ -f "$file" ] || fail "$file is missing next to install.sh; unpack the whole download again. Nothing was changed."
  done
  if [ -z "$root" ] && [ "$(id -u)" != 0 ]; then
    fail "This needs root; run \"sudo ./install.sh\". Nothing was changed."
  fi
  [ ! -L "$opt" ] || fail "$opt is a link, so this will not write there. Nothing was changed."
  if { [ -e "$link" ] || [ -L "$link" ]; } && [ "$(readlink "$link")" != /opt/blackbook/blackbook ]; then
    fail "$link belongs to something else; move it away first. Nothing was changed."
  fi

  install -d "$opt" "$root/usr/local/bin" "$root/usr/local/share/applications" "$root/usr/share/polkit-1/actions" "$root/etc/systemd/system"
  # Whoever can write to this folder decides what pkexec runs as root.
  if [ "$(id -u)" = 0 ]; then chown root:root "$opt"; fi
  chmod 755 "$opt"

  for file in "${programs[@]}"; do put 755 "$file" "$opt/$file"; done
  for file in "${data[@]}"; do put 644 "$file" "$opt/$file"; done
  put 644 blackbook.desktop "$root/usr/local/share/applications/blackbook.desktop"
  put 644 local.blackbook.policy "$root/usr/share/polkit-1/actions/local.blackbook.policy"
  ln -sfn /opt/blackbook/blackbook "$link"

  local is_new=yes
  if [ -e "$root/etc/systemd/system/${units[0]}" ]; then is_new=; fi
  for file in "${units[@]}"; do put 644 "$file" "$root/etc/systemd/system/$file"; done
  if [ -z "$root" ]; then start_service "$is_new" "${units[0]}"; fi

  echo "Blackbook $("$opt/blackbook" --version) is installed. Open it from the applications menu, or run \"blackbook --help\"."
  echo "To remove it, run \"sudo /opt/blackbook/uninstall.sh\"."
  if ! command -v pkexec >/dev/null; then
    echo
    echo "The window needs pkexec to change settings, and it is not installed. Install it with:"
    echo "  Ubuntu, Debian:  sudo apt install pkexec   (older versions: policykit-1)"
    echo "  Fedora:          sudo dnf install polkit"
    echo "  Arch:            sudo pacman -S polkit"
  fi
  echo
  echo "Checking this system:"
  # What it finds does not undo the installation.
  "$opt/blackbook" doctor || true
}

# An update keeps the settings, and also the choice of someone who disabled or stopped the service.
start_service() {
  if [ ! -d /run/systemd/system ]; then
    echo "This system does not run systemd, so automatic power modes and saved tuning will not work." >&2
    return
  fi
  systemctl daemon-reload
  if [ -n "$1" ]; then
    systemctl enable "$2"
  elif ! systemctl --quiet is-enabled "$2"; then
    echo "The background service stays disabled. To use it again, run \"sudo systemctl enable --now $2\"."
    systemctl try-restart "$2"
    return
  else
    # Brings the links up to date with this version.
    systemctl --quiet reenable "$2"
  fi
  systemctl restart "$2" || echo "The background service did not start; look into \"journalctl -u $2\"." >&2
}

# Replaces in one step, so that a running program or an interrupted update never leaves half a file.
put() {
  install -m "$1" "$2" "$3.new"
  mv -f "$3.new" "$3"
}

main "$@"
