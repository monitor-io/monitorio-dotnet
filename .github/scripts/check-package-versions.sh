#!/usr/bin/env bash
# usage: check-package-versions.sh <directory with the packed .nupkg files>
# Fails unless every Cronitor.Sdk.* integration package in the directory has the version of the
# Cronitor.Sdk package beside it and depends on exactly that Cronitor.Sdk version
# ("X" or the exact range "[X]").
set -euo pipefail
out="${1:?directory with the packed .nupkg files}"

nuspec() { unzip -p "$1" '*.nuspec'; }
version_in() { sed -n 's:.*<version>\(.*\)</version>.*:\1:p' | head -n 1; }

core_package=$(ls "${out}"/Cronitor.Sdk.[0-9]*.nupkg 2>/dev/null | head -n 1 || true)
[ -n "${core_package}" ] || { echo "::error::no Cronitor.Sdk package in ${out}"; exit 1; }
core=$(nuspec "${core_package}" | version_in)

status=0
count=1
for package in "${out}"/Cronitor.Sdk.[A-Za-z]*.nupkg; do
  [ -e "${package}" ] || continue
  count=$((count + 1))
  name=$(basename "${package}")
  version=$(nuspec "${package}" | version_in)
  if [ "${version}" != "${core}" ]; then
    echo "::error::${name} is ${version} but Cronitor.Sdk is ${core}; the packages are released together, give them one version"
    status=1
    continue
  fi
  dependency=$(nuspec "${package}" \
    | sed -n 's:.*<dependency id="Cronitor.Sdk" version="\([^"]*\)".*:\1:p' | sort -u)
  if [ "${dependency}" != "${core}" ] && [ "${dependency}" != "[${core}]" ]; then
    echo "::error::${name} depends on Cronitor.Sdk ${dependency:-nothing}, expected ${core}"
    status=1
  fi
done
[ "${status}" -eq 0 ] && echo "All ${count} packages are ${core}."
exit "${status}"
