#!/usr/bin/env bash
# Copies the compiled mount into s&box's own mounts folder, laid out like the built-in mounts:
#   <sbox>/mounts/GtaSa/package.local.gtasa.dll
#   <sbox>/mounts/GtaSa/Assets/shaders/gtasa.shader_c
#   <sbox>/mounts/GtaSa/Mounts/gtasa/
#
# Open the project in the s&box editor first (after any code change), so it compiles the code and the shader.
# A Steam update or "verify files" will remove this again: run the script once more afterwards.
#
# Usage: ./install-to-game.sh [path to the s&box install]
set -euo pipefail

project="$(cd "$(dirname "$0")" && pwd)"
sbox="${1:-}"

if [[ -z "$sbox" ]]; then
	for lib in "$HOME/.local/share/Steam" "$HOME/.steam/steam" /mnt/*/Steam /mnt/*/SteamLibrary; do
		if [[ -x "$lib/steamapps/common/sbox/sbox" ]]; then sbox="$lib/steamapps/common/sbox"; break; fi
	done
fi
[[ -n "$sbox" && -d "$sbox/mounts" ]] || { echo "Could not find s&box. Pass its folder as the first argument." >&2; exit 1; }

# The editor keeps what it compiles in its cache (a 32-byte checksum, then the DLL); the newest copy of this
# mount there is the latest code. Older editors wrote it to .bin instead.
dll=""
cache="$(grep -l -a 'package.local.gtasa' "$sbox"/.source2/precompile/*.cache 2>/dev/null | xargs -r ls -t 2>/dev/null | head -1 || true)"
if [[ -n "$cache" ]]; then
	dll="$(mktemp -d)/package.local.gtasa.dll"
	tail -c +33 "$cache" > "$dll"
	[[ "$(head -c 2 "$dll")" == "MZ" ]] || dll=""
fi
[[ -n "$dll" ]] || dll="$(find "$project/.sbox" "$project/.bin" -name 'package.local.gtasa.dll' -printf '%T@ %p\n' 2>/dev/null | sort -nr | head -1 | cut -d' ' -f2-)"
[[ -n "$dll" ]] || { echo "No compiled package.local.gtasa.dll yet. Open the project in the s&box editor once, then run this again." >&2; exit 1; }

mapfile -t shaders < <(find "$project" -name 'gtasa*.shader_c' -not -path '*/mounts/*' 2>/dev/null)
[[ ${#shaders[@]} -gt 0 ]] || echo "Warning: no compiled shader (gtasa.shader_c) found. Models may render with an error material." >&2

# The game copy has no .scss files: the UI's styles must be embedded in the code (embed-styles.py).
for scss in "$project"/Code/UI/*.razor.scss; do
	[[ "$scss" -nt "$project/Code/UI/GtaStyles.cs" ]] && echo "Warning: $(basename "$scss") changed since GtaStyles.cs was made: run ./embed-styles.py, let the editor recompile, then install again." >&2
done

target="$sbox/mounts/GtaSa"
mkdir -p "$target/Assets/shaders" "$target/Mounts/gtasa"
cp -f "$dll" "$target/"
for s in "${shaders[@]}"; do cp -f "$s" "$target/Assets/shaders/"; done

echo "Installed into $target"
ls -la "$target" "$target/Assets/shaders"
