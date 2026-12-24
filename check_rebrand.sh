#!/bin/sh
# Blackbook: fails when the upstream name leaks back into user-visible strings.
# Run after every upstream merge; Crowdin commits rewrite the .resx files.
# Keys that credit the original project are allowed to keep its name.
cd "$(dirname "$0")" || exit 2
perl -ne '
  $n = $1 if /<data name="([^"]+)"/;
  next if $n =~ /^(DonatePage_|MainWindow_SupportIndicator|AboutPage_ModifiedNotice$)/;
  if ($n =~ /^(AppName|AboutPage_AppName)$/ && /<value>(.*)<\/value>/ && $1 ne "Blackbook") { print "$ARGV:$.: $n is \"$1\"\n"; $bad = 1 }
  if (/Lenovo Legion Toolkit|\bLLT\b/ && !/<data name|https?:/) { print "$ARGV:$.: old name under $n\n"; $bad = 1 }
  close ARGV if eof;
  END { exit($bad ? 1 : 0) }
' LenovoLegionToolkit.WPF/Resources/Resource*.resx || exit 1
if grep -n "Lenovo Legion Toolkit" make_installer.iss make_installer_action.iss | grep -v "MyAppExeName\|\.lnk"; then exit 1; fi
if grep -rnE "Lenovo Legion Toolkit|\bLLT\b" --include=*.cs --exclude-dir=bin --exclude-dir=obj LenovoLegionToolkit.CLI LenovoLegionToolkit.CLI.Lib; then exit 1; fi
# The updater installs upstream's signed build over this fork, so it is switched off twice.
if ! grep -qE "^ *public bool Disable .*= true;" LenovoLegionToolkit.Lib/Utils/UpdateChecker.cs; then
  echo "UpdateChecker.cs: Disable no longer defaults to true"; exit 1
fi
if ! grep -qE "^ *IoCContainer\.Resolve<UpdateChecker>\(\)\.Disable = true;" LenovoLegionToolkit.WPF/App.xaml.cs; then
  echo "App.xaml.cs: updates are no longer turned off at startup"; exit 1
fi
echo "rebrand check passed"
