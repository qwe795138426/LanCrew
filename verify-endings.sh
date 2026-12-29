#!/usr/bin/env bash
# Optional --site copies the original catalog and only its referenced .run files, entirely under mktemp.
set -euo pipefail
cd -- "$(dirname -- "$0")"
export DOTNET_ROOT=${DOTNET_ROOT:-"$PWD/../dotnet"} DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
unset CREW_SITE
if [[ ${1:-} == --site ]]; then
    export CREW_SITE="$work/site"
    python3 - "$HOME/.local/share/SlayTheSpire2" "$CREW_SITE" <<'PY'
import hashlib, json, os, sys, shutil
from pathlib import Path
root,copy=map(Path,sys.argv[1:]); parent=root/'sts2_lan_coop'/'catalog'
scopes=[m.parent.name for m in parent.glob('*/crew-session.txt') if not os.environ.get('CREW_SCOPE') or m.parent.name==os.environ['CREW_SCOPE']]
if len(scopes)!=1: raise RuntimeError('请选择唯一带旧标记的目录，设置 CREW_SCOPE 后重试')
scope=scopes[0]
catalog=parent/scope
saves,=[p for p in (root/'steam').glob('*/modded/profile*/saves') if hashlib.sha256(str(p).encode()).hexdigest()[:16].upper()==scope]
if catalog.is_symlink() or any(p.is_symlink() for p in catalog.rglob('*')): raise RuntimeError('unexpected link')
shutil.copytree(catalog,copy/'catalog'); (copy/'history').mkdir()
for m in (copy/'catalog').glob('*/manifest.json'):
    try:
        rev=json.loads(m.read_bytes())['Revision']
        if not isinstance(rev,str) or len(rev)!=32 or not all(c in '0123456789abcdefABCDEF' for c in rev): continue
        start=int(json.loads((m.parent/'revisions'/rev/'native-run.save').read_bytes())['start_time'])
    except (FileNotFoundError,KeyError,ValueError,TypeError):
        continue  # Keep the damaged record in the copy. It cannot identify a history file.
    path=saves/'history'/f'{start}.run'
    if path.is_file() and not path.is_symlink(): shutil.copyfile(path,copy/'history'/path.name)
PY
fi
steam=${Steam:-"$HOME/.local/share/Steam/steamapps"}
game=${Game:-"$steam/common/Slay the Spire 2"}
ulimit -c 0
export HOME="$work/home" XDG_DATA_HOME="$work/data" XDG_CONFIG_HOME="$work/config" XDG_CACHE_HOME="$work/cache" TMPDIR="$work/tmp"
mkdir -p "$HOME" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$TMPDIR"
"$DOTNET_ROOT/dotnet" build tests -c Release -p:NuGetAudit=false -p:Steam="$steam" -p:Game="$game"
args=("${CREW_RELEASE_DIR:-src/bin/Release/net9.0}/LanCrew.dll" src/icons)
if [[ ${1:-} == --catalog ]]; then args=(--catalog); fi
"$DOTNET_ROOT/dotnet" tests/bin/Release/net9.0/LanCrew.Tests.dll "${args[@]}"
