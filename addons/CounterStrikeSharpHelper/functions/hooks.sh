#! /bin/bash
## vim: noet:sw=0:sts=0:ts=4

::registerHook before~App::buildLaunchCommand CounterStrikeSharpHelper::initVars
::registerHook after~App::buildLaunchCommand  CounterStrikeSharpHelper::shareWorkshop
::registerHook after~App::buildLaunchCommand  CounterStrikeSharpHelper::updateInstance

# Workshop maps (host_workshop_map <id>) are downloaded by each server into its own
# game/bin/linuxsteamrt64/steamapps/workshop - so every instance would download every map
# again. Link that steamapps directory to one shared directory instead, for all instances
# (not only CSS_ENABLE ones). Maps an instance already downloaded are moved over once.
# ponytail: two servers downloading the same new map at the same moment share one manifest
# (appworkshop_730.acf); fine at a LAN, per-instance manifests if that ever breaks.
CounterStrikeSharpHelper::shareWorkshop () {
	local shared="$USER_DIR/$APP/workshop/steamapps"
	local link="$INSTANCE_DIR/game/bin/linuxsteamrt64/steamapps"
	[[ -L $link ]] && return
	mkdir -p "$shared"
	if [[ -d $link ]]; then
		cp -rn "$link"/. "$shared"/ && rm -rf "$link" || return
	fi
	ln -s "$shared" "$link"
}

# Set CSS_ENABLE=1 in the instance's server.conf (or MSM's environment) to opt
# an instance into this addon. Leaving it unset is a no-op, same as SM_PLUGINS
# in SourcemodHelper.
CounterStrikeSharpHelper::updateInstance () {
	[[ $CSS_ENABLE ]] || {
		rmdir "$CSS_TMP_DIR" 2>/dev/null
		return
	}

	# CounterStrikeSharp's .NET runtime crashes ("stack smashing detected", SIGSEGV) while the
	# server process exits, after the game has already shut down cleanly. Harmless, but every stop
	# would leave a ~300 MB core dump in /var/lib/systemd/coredump - so don't write one.
	LAUNCH_CMD="prlimit --core=0 $LAUNCH_CMD"

	# CS2 only writes its round backup files (PugSharp's round restore) when launched with this
	[[ $CSS_PUGSHARP ]] && LAUNCH_CMD+=" -allow_round_backup_files"

	warning <<-EOF
		The CounterStrikeSharp helper addon is early-stage and UNTESTED against
		a live CS2 server. It will overwrite Metamod/CounterStrikeSharp files in
		**$CSS_TARGET_DIR** and patch its gameinfo.gi on every launch.
	EOF

	(
		cd "$CSS_TMP_DIR"
		CounterStrikeSharpHelper::installMetamod || return
		CounterStrikeSharpHelper::installCounterStrikeSharp || return
		CounterStrikeSharpHelper::installPugSharp || return
		CounterStrikeSharpHelper::installBoelkStatus || return
		CounterStrikeSharpHelper::installBoelkArena || return
	) || return

	cp -r "$CSS_TMP_DIR"/* "$CSS_TARGET_DIR"
	CounterStrikeSharpHelper::patchGameinfo

	# Move to last_state directory for easier debugging (mirrors SourcemodHelper)
	rm -rf "$CSS_HOME/last_state"
	mv "$CSS_TMP_DIR" "$CSS_HOME/last_state"
}

CounterStrikeSharpHelper::installMetamod () {
	echo "Fetching latest Metamod:Source 2.x (Source2/CS2) Linux build ..."
	local url
	url="$(CounterStrikeSharpHelper::latestAssetUrl alliedmodders/metamod-source 'mmsource-2\..*-linux\.tar\.gz$')"
	[[ $url ]] || {
		error <<< "Could not find a Metamod:Source 2.x Linux release on GitHub."
		return 1
	}
	CounterStrikeSharpHelper::unpackTar "$url"
}

CounterStrikeSharpHelper::installCounterStrikeSharp () {
	echo "Fetching latest CounterStrikeSharp (with-runtime, Linux) build ..."
	local url
	url="$(CounterStrikeSharpHelper::latestAssetUrl roflmuffin/CounterStrikeSharp 'counterstrikesharp-with-runtime-linux-.*\.zip$')"
	[[ $url ]] || {
		error <<< "Could not find a CounterStrikeSharp Linux release on GitHub."
		return 1
	}
	CounterStrikeSharpHelper::unpackZip "$url"

	# See CounterStrikeSharpHelper::clearExecStack in functions/utils.sh - without
	# this, Metamod fails to load the plugin on systems that refuse an executable
	# stack, showing up as `<ERROR>` in `meta list` with no obvious cause.
	CounterStrikeSharpHelper::clearExecStack "addons/counterstrikesharp/bin/linuxsteamrt64/counterstrikesharp.so"
}

# Set CSS_PUGSHARP=1 (alongside CSS_ENABLE=1) in the instance's server.conf
# to also install https://github.com/Lan2Play/PugSharp, a CounterStrikeSharp
# plugin for running pug/matchmaking-style servers. Uses the plain
# "PugSharp_linux_*" release asset (not the "with_cssharp"-bundled ones),
# since CounterStrikeSharp is already installed by this addon separately.
#
# Pinned to PUGSHARP_VERSION: PugSharp's own DLLs are then replaced by a build of the same
# version's source with PugSharp/knife-round.patch applied (match config "knife_round": true -
# a knife round instead of team 1 picking the side; "bot_match": true - debug option, bots play
# the match by themselves). Needs dotnet (like BoelkStatus) and git
# (for git apply). If that build fails, the stock release runs, without knife round.
# To update PugSharp: bump the version and make the patch apply to its source again.
PUGSHARP_VERSION=v0.1.19-beta
CounterStrikeSharpHelper::installPugSharp () {
	[[ $CSS_PUGSHARP ]] || return 0
	echo "Fetching PugSharp $PUGSHARP_VERSION (Linux) build ..."
	CounterStrikeSharpHelper::unpackZip \
		"https://github.com/Lan2Play/PugSharp/releases/download/$PUGSHARP_VERSION/PugSharp_linux_${PUGSHARP_VERSION#v}.zip" || {
		error <<< "Could not download PugSharp $PUGSHARP_VERSION from GitHub."
		return 1
	}

	# PugSharp's live.cfg has 5v5 economy and round times: put CS2's own wingman values after them.
	# Only these - the rest of that file would e.g. reset the match config's max_rounds.
	[[ $PRESET == wingman ]] &&
		{ echo; grep -E '^(cash_team_|mp_(freezetime|maxmoney|roundtime))' \
			"$CSS_TARGET_DIR/cfg/gamemode_competitive2v2.cfg"; } >> cfg/PugSharp/live.cfg

	# CS2's gamemode cfgs add a bot on every map load. After the map vote's switch the players still
	# hold their slots, the bot takes the last one, GOTV gets none and the server crashes.
	# CS2 runs these files right after the gamemode cfgs, before any bot joins.
	echo "bot_quota 0" | tee cfg/gamemode_competitive_server.cfg > cfg/gamemode_competitive2v2_server.cfg

	local dotnet="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
	local patch="$THIS_DIR/addons/CounterStrikeSharpHelper/PugSharp/knife-round.patch"
	local out="$CSS_HOME/pugsharp-build"
	# Built once per version + patch, not on every start
	if ! cmp -s "$patch" "$out/$PUGSHARP_VERSION.patch"; then
		echo "Building PugSharp $PUGSHARP_VERSION with knife round patch ..."
		local src="$CSS_HOME/pugsharp-src" tarball
		tarball="$(CounterStrikeSharpHelper::downloadFile "https://github.com/Lan2Play/PugSharp/archive/refs/tags/$PUGSHARP_VERSION.tar.gz")"
		rm -rf "$src" "$out" && mkdir -p "$src" &&
			tar xzf "$tarball" -C "$src" --strip-components=1 &&
			git -C "$src" apply "$patch" &&
			"$dotnet" build "$src/PugSharp/PugSharp.csproj" -c Release -o "$out" --nologo -v quiet >/dev/null &&
			cp "$patch" "$out/$PUGSHARP_VERSION.patch" || {
			warning <<< "Could not build the patched PugSharp - running the stock release, without knife round."
			rm -rf "$out"
			return 0
		}
	fi
	cp "$out"/PugSharp*.dll addons/counterstrikesharp/plugins/PugSharp/
}

# Set CSS_BOELK_ARENA_URL (alongside CSS_ENABLE=1) to build and install the BoelkArena plugin
# from this addon's BoelkArena/ directory: continuous 1v1 arena duels on arena maps (am_*, e.g.
# WORKSHOP_MAP_ID=3232857701), each duel POSTed to that URL for the backend's ELO. Like
# BoelkStatus, a failed build only skips it. Replaces K4-Arenas, which older versions of this
# addon installed - it is removed from the instance here.
CounterStrikeSharpHelper::installBoelkArena () {
	[[ $CSS_BOELK_ARENA_URL ]] || return 0
	local dotnet="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
	local src="$THIS_DIR/addons/CounterStrikeSharpHelper/BoelkArena"
	local out="$CSS_HOME/boelkarena-build"
	echo "Building BoelkArena plugin ..."
	"$dotnet" build "$src" -c Release -o "$out" --nologo -v quiet >/dev/null || {
		warning <<< "Could not build the BoelkArena plugin with **$dotnet** - skipping it (no arenas)."
		return 0
	}
	mkdir -p addons/counterstrikesharp/plugins/BoelkArena addons/counterstrikesharp/configs/plugins/BoelkArena
	cp "$out"/BoelkArena.{dll,deps.json} addons/counterstrikesharp/plugins/BoelkArena/

	# Only Url comes from here; round types and server commands edited in the instance's config are kept.
	# (grep: CounterStrikeSharp-written configs start with a // comment line, which jq can't parse.)
	local cfg="addons/counterstrikesharp/configs/plugins/BoelkArena/BoelkArena.json"
	{ grep -sv '^\s*//' "$CSS_TARGET_DIR/$cfg" || echo '{}'; } \
		| jq --arg url "$CSS_BOELK_ARENA_URL" '.Url = $url | .ConfigVersion //= 1' > "$cfg"

	rm -rf "$CSS_TARGET_DIR"/addons/counterstrikesharp/{plugins/K4-Arenas,shared/K4-ArenaSharedApi}
	return 0
}

# Set CSS_BOELK_STATUS_URL (alongside CSS_ENABLE=1) to build and install the
# BoelkStatus plugin from this addon's BoelkStatus/ directory. It POSTs the
# player list to that URL on connect/disconnect/team switch and every 3 seconds,
# and the final scoreboard at match end. Optional, written to its config:
#   CSS_BOELK_EVERYONE_ADMIN=1      every player gets @css/root (e.g. for !rcon)
#   CSS_BOELK_MAP_COMMANDS="..."    server commands run on every map start
#   CSS_PUGSHARP_MATCH_CONFIG=path  PugSharp match config (JSON), copied to
#                                   PugSharp/Config/boelk-match.json and loaded
#                                   once after the server has started
# Needs the .NET SDK matching CounterStrikeSharp's runtime (currently 10):
# `dotnet` on PATH, in ~/.dotnet, or set DOTNET=/path/to/dotnet. If the build
# fails the server still starts, just without the plugin.
CounterStrikeSharpHelper::installBoelkStatus () {
	[[ $CSS_BOELK_STATUS_URL ]] || return 0
	local dotnet="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
	local src="$THIS_DIR/addons/CounterStrikeSharpHelper/BoelkStatus"
	local out="$CSS_HOME/boelkstatus-build"
	echo "Building BoelkStatus plugin ..."
	"$dotnet" build "$src" -c Release -o "$out" --nologo -v quiet >/dev/null || {
		warning <<< "Could not build the BoelkStatus plugin with **$dotnet** - skipping it."
		return 0
	}
	mkdir -p addons/counterstrikesharp/plugins/BoelkStatus addons/counterstrikesharp/configs/plugins/BoelkStatus
	cp "$out"/BoelkStatus.{dll,deps.json} addons/counterstrikesharp/plugins/BoelkStatus/

	local pugsharpFile=""
	if [[ $CSS_PUGSHARP && $CSS_PUGSHARP_MATCH_CONFIG ]]; then
		pugsharpFile="boelk-match.json"
		mkdir -p PugSharp/Config
		cp "$CSS_PUGSHARP_MATCH_CONFIG" "PugSharp/Config/$pugsharpFile"
	fi
	# mp_autokick 0 on every server type: nobody is ever kicked or banned for team kills / team damage
	# tv_delay 0: GOTV is live (CS2 defaults to 105 s in competitive, 60 s in wingman)
	# sv_deltaticks_enforce 0: else CS2 kicks GOTV viewers ("Client delta ticks out of order") despite a perfect connection
	jq -n \
		--arg url "$CSS_BOELK_STATUS_URL" \
		--argjson admin "$([[ $CSS_BOELK_EVERYONE_ADMIN ]] && echo true || echo false)" \
		--arg commands "mp_autokick 0; tv_delay 0; sv_deltaticks_enforce 0; $CSS_BOELK_MAP_COMMANDS" \
		--arg pugsharp "$pugsharpFile" \
		'{Url: $url, EveryoneAdmin: $admin, MapStartCommands: $commands, PugSharpConfigFile: $pugsharp, ConfigVersion: 1}' \
		> addons/counterstrikesharp/configs/plugins/BoelkStatus/BoelkStatus.json
}

# CS2 (Source 2) does not auto-discover Metamod the way Source 1 games did -
# gameinfo.gi needs an explicit search path added beneath Game_LowViolence.
# Source: https://docs.cssharp.dev/docs/guides/getting-started.html
CounterStrikeSharpHelper::patchGameinfo () {
	local gameinfo="$CSS_TARGET_DIR/gameinfo.gi"
	[[ -f $gameinfo ]] || {
		warning <<< "**$gameinfo** not found - add \"Game csgo/addons/metamod\" to it manually."
		return
	}
	local patched_re='Game[[:space:]]+csgo/addons/metamod([[:space:]]|$)'
	grep -qE "$patched_re" "$gameinfo" && return
	[[ -w $gameinfo ]] || {
		warning <<< "**$gameinfo** is not writable - add \"Game csgo/addons/metamod\" to it manually."
		return
	}
	sed -i '/Game_LowViolence[[:space:]]\+csgo_lv/a\\t\t\tGame\tcsgo/addons/metamod' "$gameinfo"
	grep -qE "$patched_re" "$gameinfo" || warning <<-EOF
		Could not automatically patch **$gameinfo** (unexpected file format).
		Add "Game csgo/addons/metamod" on a line below "Game_LowViolence csgo_lv" manually.
	EOF
}
