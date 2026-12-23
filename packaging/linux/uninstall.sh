#!/bin/bash
# Removes what install.sh installed. DESTDIR works below another directory; --yes does not ask.
set -euo pipefail

main() {
  local root=${DESTDIR:-} answer file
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
