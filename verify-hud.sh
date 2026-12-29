#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export HOME="$work/home" XDG_DATA_HOME="$work/data" XDG_CONFIG_HOME="$work/config" XDG_CACHE_HOME="$work/cache" TMPDIR="$work/tmp"
mkdir -p "$HOME" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$TMPDIR" "$work/project"
cp -r src/icons tests/lobby_sim.gd tests/hud_sim.gd tests/hud_drag_sim.gd tests/ui_sim.gd tests/view_sim.gd "$work/project/"
printf 'config_version=5\n[application]\nconfig/name="Crew UI test"\n' > "$work/project/project.godot"
for test in hud_sim hud_drag_sim ui_sim lobby_sim view_sim; do
    godot --headless --path "$work/project" --script "res://$test.gd" 2>&1 | tee "$work/$test.log"
    if grep -E 'ERROR:|SCRIPT ERROR|WARNING:' "$work/$test.log"; then exit 1; fi
done
grep -q 'closed=500 callbacks=1000 viewport_delta=0 nodes_delta=0' "$work/hud_sim.log"
grep -q 'PASS menu switches=100' "$work/ui_sim.log"
grep -q 'PASS lobby SVG' "$work/lobby_sim.log"
grep -q 'PASS view layout resolutions=6 scales=3; hud caps=3 corners=4; long_chinese_focus=true; lifecycle=200 signals=0' "$work/view_sim.log"
