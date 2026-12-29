#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
export DOTNET_ROOT=${DOTNET_ROOT:-"$PWD/../dotnet"} DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
steam=${Steam:-"$HOME/.local/share/Steam/steamapps"}
game=${Game:-"$steam/common/Slay the Spire 2"}
game=$(realpath -- "$game")
ritsu=${RITSU_RUNTIME:-"$steam/workshop/content/2868840/3747602295/compat/0.114.0/STS2-RitsuLib.Runtime.dll"}
shared=${RITSU_SHARED:-"$(dirname -- "$ritsu")/../../shared/STS2-RitsuLib.Shared.dll"}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
if [[ ${1:-} == --site ]]; then
    site="$HOME/.local/share/SlayTheSpire2/sts2_lan_coop"
    cp -- "$site/settings.json" "$work/settings.json"
    mkdir "$work/profile"
    python3 - "$site/catalog" "$work/profile" <<'PY'
import pathlib,sys,shutil
root,out=map(pathlib.Path,sys.argv[1:])
for i,m in enumerate(root.glob('*/*/manifest.json')):
    if m.is_symlink() or not m.is_file() or not m.resolve().is_relative_to(root.resolve()): continue
    shutil.copyfile(m,out/f'{i}.json')
    revisions=m.parent/'revisions'
    if revisions.is_symlink() or any(p.is_symlink() for p in revisions.rglob('*')): raise RuntimeError('unexpected revision link')
    copy=out.parent/'history-copy'/str(i)/m.parent.name
    shutil.copytree(revisions,copy/'revisions')
    shutil.copyfile(m,copy/'manifest.json')
PY
    shift
fi
export HOME="$work/home" XDG_DATA_HOME="$work/data" XDG_CONFIG_HOME="$work/config" XDG_CACHE_HOME="$work/cache" TMPDIR="$work/tmp"
mkdir -p "$HOME" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$TMPDIR" "$work/mods/LanCrew"
"$DOTNET_ROOT/dotnet" build tests -c Release -p:Game="$game" -p:Steam="$steam"
target="$work/mods/LanCrew"
cp -a tests/bin/Release/net9.0/. "$target/"
if [[ -n ${CREW_RELEASE_DIR:-} ]]; then
    cmp "$target/LanCrew.dll" "$CREW_RELEASE_DIR/LanCrew.dll"
    rm -- "$target"/LanCrew.{dll,pdb,json} "$target"/{Apply-ModSync,Organize-Workshop}.ps1
    cp -a "$CREW_RELEASE_DIR/." "$target/"
    echo 'Testing extracted Release with local game assemblies'
fi
cd "$work"
extra=()
if [[ $# -eq 0 || $1 == --all ]]; then
    if [[ ${1:-} == --all ]]; then extra=(solo saves-stage frame-load save-performance recheck-edges menu slots saves lease recovery join-host net net-scheduling sl sl-policy view faults bench); fi
    set -- clean conflict version protocol "${extra[@]}"
    if [[ -f "$game/mods/sts2_lan_coop/sts2_lan_coop.dll" ]]; then set -- "$@" legacy; fi
    if [[ -f $ritsu && -f $shared ]]; then set -- "$@" ritsu; else echo 'SKIP optional Ritsu (set RITSU_RUNTIME and RITSU_SHARED)'; fi
fi
for mode in "$@"; do
    cp -- "$game/release_info.json" release_info.json
    case $mode in
        conflict) mkdir -p mods/Sts2LanLinux; touch mods/Sts2LanLinux/Sts2LanLinux.json ;;
        version) printf '{"version":"v0.115.0","commit":"unknown"}' >release_info.json ;;
        legacy) cp -- "$game/mods/sts2_lan_coop/sts2_lan_coop.dll" runtime.dll ;;
        ritsu) cp -- "$ritsu" runtime.dll; cp -- "$shared" STS2-RitsuLib.Shared.dll ;;
    esac
    echo "ENTRY $mode"
    "$DOTNET_ROOT/dotnet" mods/LanCrew/LanCrew.Tests.dll --entry "$mode"
    rm -rf mods/Sts2LanLinux runtime.dll STS2-RitsuLib.Shared.dll
done
if [[ ${#extra[@]} -gt 0 ]]; then
    echo 'ENTRY saves-stage'
    "$DOTNET_ROOT/dotnet" mods/LanCrew/LanCrew.Tests.dll --saves-stage
fi
