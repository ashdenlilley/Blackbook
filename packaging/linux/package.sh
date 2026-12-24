#!/bin/bash
# Builds build/blackbook-linux-<version>.tar.gz: package.sh <version>
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
version=$1
name=blackbook-linux-$version
rm -rf build/linux
mkdir -p "build/linux/$name"

# One after the other: the window also brings a copy of the command line tool's files, which are not wanted.
for project in LenovoLegionToolkit.Linux LenovoLegionToolkit.Linux.App; do
  # The service runs all the time, and a compressed program needs 20 MB more memory. The download is as big either way.
  compress=true
  if [ "$project" = LenovoLegionToolkit.Linux ]; then compress=false; fi
  dotnet publish "$project/$project.csproj" -c Release -r linux-x64 --self-contained -o "build/linux/$project" \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=$compress -p:DebugType=None \
    -p:Version="$version" -p:FileVersion="$version"
done

cp build/linux/LenovoLegionToolkit.Linux/blackbook \
  build/linux/LenovoLegionToolkit.Linux.App/{blackbook-app,libSkiaSharp.so,libHarfBuzzSharp.so} \
  packaging/linux/{install.sh,uninstall.sh,blackbook.desktop,blackbook-service.service,blackbook-sleep.service,local.blackbook.policy} \
  LICENSE NOTICE "build/linux/$name"
cp assets/logo.png "build/linux/$name/blackbook.png"
chmod 755 "build/linux/$name"/{blackbook,blackbook-app,install.sh,uninstall.sh}
tar -czf "build/$name.tar.gz" --owner=0 --group=0 -C build/linux "$name"
echo "build/$name.tar.gz"
