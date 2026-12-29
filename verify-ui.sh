#!/usr/bin/env bash
# Source-linked UI tests only. Run each model from a clean disposable directory.
set -euo pipefail
cd -- "$(dirname -- "$0")"
export DOTNET_ROOT=${DOTNET_ROOT:-"$PWD/../dotnet"} DOTNET_TieredCompilation=0
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
export HOME="$work/home" DOTNET_CLI_HOME="$work/cli" XDG_CONFIG_HOME="$work/config" XDG_DATA_HOME="$work/data" XDG_CACHE_HOME="$work/cache" TMPDIR="$work/tmp"
mkdir -p "$HOME" "$TMPDIR" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
harness(){
    local tag=$1 project=$2; shift 2
    mkdir -p "$work/$tag/sts2_lan_coop"
    "$DOTNET_ROOT/dotnet" build "tests/$project.csproj" -c Release --disable-build-servers \
        -p:BaseIntermediateOutputPath="$work/$tag-obj/" -p:OutputPath="$work/$tag-bin/" -p:UseSharedCompilation=false "$@"
    (cd "$work/$tag" && "$DOTNET_ROOT/dotnet" "$work/$tag-bin/${project##*/}.dll")
}
harness menu menu/MenuHarness
(cd "$work/menu" && "$DOTNET_ROOT/dotnet" "$work/menu-bin/MenuHarness.dll" --join)
harness sync menu/MenuHarness -p:RealSync=true
harness picker menu/MenuHarness -p:RealPicker=true
harness view view/ViewHarness
harness saves saves-ui/SavesUiHarness
