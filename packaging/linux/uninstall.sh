#!/bin/bash
# Removes what install.sh installed. DESTDIR works below another directory; --yes does not ask.
set -euo pipefail

main() {
  local root=${DESTDIR:-} answer file target
  local opt=$root/opt/blackbook link=$root/usr/local/bin/blackbook

  if [ -z "$root" ] && [ "$(id -u)" != 0 ]; then
    echo "This needs root; run \"sudo $0\". Nothing was removed." >&2
    exit 1
  fi

  echo "Settings that you changed stay active. To get the normal power settings back, run \"sudo blackbook reset\" first."
  echo "GPU tuning and CPU voltage changes end with the next restart."
  if [ "${1:-}" != --yes ]; then
    read -r -p "Remove Blackbook now? [y/N] " answer || answer=
    if [[ $answer != [yY]* ]]; then
      echo "Nothing was removed."
      exit 1
    fi
  fi

  # Everything that "blackbook auto on" made; without help of the program, which may be broken. The rule first, so that nothing starts the service again.
  rm -f "$root/etc/udev/rules.d/90-blackbook-auto.rules"{,.new}
  if [ -z "$root" ] && [ -e /etc/systemd/system/blackbook-auto.service ]; then
    udevadm control --reload || true
    systemctl disable --now blackbook-auto.service || true
  fi
  for target in suspend hibernate hybrid-sleep suspend-then-hibernate; do
    rm -f "$root/etc/systemd/system/$target.target.wants/blackbook-auto.service"
  done
  rm -f "$root/etc/systemd/system/blackbook-auto.service"{,.new} "$root/etc/blackbook/auto.conf"{,.new} "$root/run/blackbook/auto-source"{,.new}
  rmdir "$root/etc/blackbook" "$root/run/blackbook" 2>/dev/null || true
  if [ -z "$root" ] && [ -d /run/systemd/system ]; then systemctl daemon-reload || true; fi

  if [ "$(readlink "$link" 2>/dev/null)" = /opt/blackbook/blackbook ]; then rm -f "$link"; fi
  rm -f "$root/usr/local/share/applications/blackbook.desktop" "$root/usr/share/polkit-1/actions/local.blackbook.policy"
  for file in blackbook blackbook-app libSkiaSharp.so libHarfBuzzSharp.so blackbook.png LICENSE NOTICE uninstall.sh; do
    rm -f "$opt/$file" "$opt/$file.new"
  done
  if [ -d "$opt" ] && ! rmdir "$opt" 2>/dev/null; then
    echo "$opt stays, because it holds files that Blackbook did not install."
  fi
  echo "Blackbook is removed. Your measurements (blackbook-measurements.jsonl in your home directory) are kept."
}

main "$@"
