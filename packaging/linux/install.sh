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
  local data=(libSkiaSharp.so libHarfBuzzSharp.so blackbook.png LICENSE NOTICE)

  cd "$(dirname "${BASH_SOURCE[0]}")"
  [ "$(uname -s) $(uname -m)" = "Linux x86_64" ] || fail "Blackbook needs 64-bit Linux on an Intel or AMD processor (x86_64). Nothing was changed."
  for file in "${programs[@]}" "${data[@]}" blackbook.desktop local.blackbook.policy; do
    [ -f "$file" ] || fail "$file is missing next to install.sh; unpack the whole download again. Nothing was changed."
  done
  if [ -z "$root" ] && [ "$(id -u)" != 0 ]; then
    fail "This needs root; run \"sudo ./install.sh\". Nothing was changed."
  fi
  [ ! -L "$opt" ] || fail "$opt is a link, so this will not write there. Nothing was changed."
  if { [ -e "$link" ] || [ -L "$link" ]; } && [ "$(readlink "$link")" != /opt/blackbook/blackbook ]; then
    fail "$link belongs to something else; move it away first. Nothing was changed."
  fi

  install -d "$opt" "$root/usr/local/bin" "$root/usr/local/share/applications" "$root/usr/share/polkit-1/actions"
  # Whoever can write to this folder decides what pkexec runs as root.
  if [ "$(id -u)" = 0 ]; then chown root:root "$opt"; fi
  chmod 755 "$opt"

  for file in "${programs[@]}"; do put 755 "$file" "$opt/$file"; done
  for file in "${data[@]}"; do put 644 "$file" "$opt/$file"; done
  put 644 blackbook.desktop "$root/usr/local/share/applications/blackbook.desktop"
  put 644 local.blackbook.policy "$root/usr/share/polkit-1/actions/local.blackbook.policy"
  ln -sfn /opt/blackbook/blackbook "$link"

  # Its rule and service come from the program itself. Only this version knows whether they changed.
  if [ -z "$root" ] && [ -f /etc/blackbook/auto.conf ]; then
    "$opt/blackbook" auto update || echo "Run \"sudo blackbook auto on\" again to use automatic power modes." >&2
  fi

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

# Replaces in one step, so that a running program or an interrupted update never leaves half a file.
put() {
  install -m "$1" "$2" "$3.new"
  mv -f "$3.new" "$3"
}

main "$@"
