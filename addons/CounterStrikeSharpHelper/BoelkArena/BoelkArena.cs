// Continuous 1v1 arena duels with ELO, for arena maps (am_*). Replaces K4-Arenas.
//
// The CS2 round never ends (mp_ignore_round_win_conditions); duels start whenever players are free:
//   - A duel ends when one of the two dies (any cause): the other one wins. The winner gets full health
//     and armor and waits alive in their arena; the loser waits dead.
//   - As soon as 4 or more players are waiting, they are shuffled into new pairs (avoiding rematches
//     where possible); with an odd count one keeps waiting.
//   - With 2-3 waiting, they are paired right away, except two who just fought each other: they only get a
//     rematch once no other duel is running. With 3 waiting, the last loser sits out, so the winner plays
//     the one who waited ("winner stays").
//   - Unless turned off in the frontend's Settings tab, both start at random places in the arena, independent of each other: any of the map's spawns there, or a
//     place where someone stood in an earlier duel (LearnSpots).
//   - Each duel picks a random round type both players have enabled (!rounds; types turned off in the
//     frontend's Settings tab are never played), and one random weapon
//     from that round type's list - the same weapon for both.
//   - Whoever has a menu open (!rounds, !weapon) isn't matched until it's closed; menus wait for the end of a duel.
// Round types (name, weapons, armor) are in this plugin's config file, see BoelkArenaConfig.
//
// ELO: every finished duel is POSTed to the backend (winner, loser), which computes the ratings.
// Tags: the scoreboard clan tag shows "ARENA 3 | <tag>" or "WAIT | <tag>", where <tag> (ELO number or
// rank short name) comes from the backend. The backend pushes its full ELO state over <backend>/ws/events
// after every change; the plugin stays connected (and fetches GET /api/elo once per (re)connect).
// Bots are rated too; the backend tells them apart by name (they all have SteamID 0).
//
// Filler bot (off unless enabled in the frontend): with an uneven number of human players, adds one bot
// (bot_quota 1) so everyone gets an opponent. CS2 only lets bots join on maps with a navigation mesh:
// am_mirage_mid (3272916833) has one, am_redline (3232857701) only an empty one.
// Debug bots: css_bots <n> fills the arenas with n bots instead, until css_bots 0 or a map change.
//
// Config: addons/counterstrikesharp/configs/plugins/BoelkArena/BoelkArena.json; the CounterStrikeSharpHelper
// addon sets Url from CSS_BOELK_ARENA_URL on every start and keeps everything else.
using System.Collections.Concurrent;
using System.Drawing;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace BoelkArena;

public class RoundType
{
    public string Name { get; set; } = "";
    public List<string> Weapons { get; set; } = []; // one is picked per duel, same for both; [] = knife only
    public List<string> Secondary { get; set; } = []; // optional, also one per duel for both
    public bool Armor { get; set; } = true;
    public bool Helmet { get; set; } = true;
    public bool EnabledByDefault { get; set; } = true;
    public bool Knife { get; set; } = true; // also give a knife
    public int Health { get; set; } = 100;
    public bool HeadshotOnly { get; set; } = false; // hits anywhere else do no damage
    public bool Invisible { get; set; } = false; // player models invisible (the "Shadow" round)
    public bool Custom { get; set; } = false; // each player gets their own weapon, picked with !weapon
    // Give the weapon again RefillSeconds after it's used up (grenades thrown, taser fired)
    public bool Refill { get; set; } = false;
    public float RefillSeconds { get; set; } = 2f;
}

public class BoelkArenaConfig : BasePluginConfig
{
    [JsonPropertyName("Url")] public string Url { get; set; } = "";

    // Run on every map start: never-ending round, no warmup, no buying or default weapons, no respawning
    [JsonPropertyName("ServerCommands")]
    public string ServerCommands { get; set; } =
        "mp_warmuptime 0; mp_warmup_end; mp_ignore_round_win_conditions 1; mp_roundtime 60; mp_roundtime_defuse 60; " +
        "mp_roundtime_hostage 60; mp_timelimit 0; mp_maxrounds 0; mp_halftime 0; mp_freezetime 0; " +
        "mp_respawn_on_death_t 0; mp_respawn_on_death_ct 0; mp_respawn_immunitytime 0; mp_join_grace_time 0; " +
        "mp_death_drop_gun 0; mp_death_drop_grenade 0; mp_buytime 0; mp_maxmoney 0; mp_playercashawards 0; " +
        "mp_teamcashawards 0; mp_free_armor 0; mp_autoteambalance 0; mp_limitteams 0; " +
        "mp_ct_default_primary \"\"; mp_t_default_primary \"\"; mp_ct_default_secondary \"\"; mp_t_default_secondary \"\"; " +
        "sv_disable_radar 1; mp_forcecamera 0; sv_deadtalk 1; sv_talk_enemy_dead 1; sv_talk_enemy_living 1";

    [JsonPropertyName("RoundTypes")]
    public List<RoundType> RoundTypes { get; set; } =
    [
        new() { Name = "Rifle", Weapons = ["weapon_ak47", "weapon_m4a1_silencer", "weapon_m4a1", "weapon_galilar", "weapon_famas", "weapon_sg556", "weapon_aug"] },
        new() { Name = "Sniper", Weapons = ["weapon_awp", "weapon_ssg08", "weapon_scar20", "weapon_g3sg1"] },
        new() { Name = "Shotgun", Weapons = ["weapon_xm1014", "weapon_nova", "weapon_mag7", "weapon_sawedoff"] },
        new() { Name = "SMG", Weapons = ["weapon_mac10", "weapon_mp9", "weapon_mp7", "weapon_p90", "weapon_mp5sd", "weapon_bizon", "weapon_ump45"] },
        new() { Name = "LMG", Weapons = ["weapon_m249", "weapon_negev"] },
        new() { Name = "Pistol", Weapons = ["weapon_deagle", "weapon_glock", "weapon_usp_silencer", "weapon_hkp2000", "weapon_elite", "weapon_tec9", "weapon_p250", "weapon_cz75a", "weapon_fiveseven", "weapon_revolver"] },
        new() { Name = "Scout", Weapons = ["weapon_ssg08"] },
        new() { Name = "AWP", Weapons = ["weapon_awp"] },
        new() { Name = "Deagle", Weapons = ["weapon_deagle"], Armor = false, Helmet = false },
        new() { Name = "Headshot only", Weapons = ["weapon_deagle"], Armor = false, Helmet = false, HeadshotOnly = true },
        new() { Name = "Knife", Weapons = [], Armor = false, Helmet = false },
        new() { Name = "Frag nade", Weapons = ["weapon_hegrenade"], Health = 20, Armor = false, Helmet = false, Knife = false, Refill = true },
        new() { Name = "Molotov", Weapons = ["weapon_molotov"], Armor = false, Helmet = false, Knife = false, Refill = true, RefillSeconds = 3f },
        new() { Name = "Custom", Custom = true },
        new() { Name = "Shadow", Weapons = [], Armor = false, Helmet = false, Invisible = true },
        new() { Name = "Taser", Weapons = ["weapon_taser"], Armor = false, Helmet = false, Knife = false, Refill = true, RefillSeconds = 1.5f },
    ];
}

public class BoelkArenaPlugin : BasePlugin, IPluginConfig<BoelkArenaConfig>
{
    public override string ModuleName => "BoelkArena";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleDescription => "Continuous 1v1 arena duels with ELO from the boelk-lan backend";

    public BoelkArenaConfig Config { get; set; } = new();
    public void OnConfigParsed(BoelkArenaConfig config) => Config = config;

    // ---------------------------------------------------------------- duel state (main thread only)

    class Duel(Arena arena, CCSPlayerController t, CCSPlayerController ct, RoundType type, string? weapon, string? secondary, bool randomSpawns)
    {
        public Arena Arena = arena;
        public float StartedAt = Server.CurrentTime;
        public bool RespawnRetried;
        public CCSPlayerController T = t, Ct = ct;
        public readonly (Spot T, Spot Ct) Spots = arena.PickTwo(randomSpawns);
        public RoundType Type = type;
        public string? Weapon = weapon, Secondary = secondary;
        public bool Has(CCSPlayerController p) => p == T || p == Ct;
        public CCSPlayerController Other(CCSPlayerController p) => p == T ? Ct : T;
    }

    // Waiting player; Arena = the arena a waiting winner is still standing in (kept free of other duels)
    class Waiter(CCSPlayerController player, Arena? arena)
    {
        public CCSPlayerController Player = player;
        public Arena? Arena = arena;
    }

    List<Arena> _arenas = [];
    readonly List<Duel> _duels = [];
    readonly List<Waiter> _waiting = [];
    readonly Dictionary<int, int> _lastOpponent = new(); // player slot -> slot of their last opponent
    readonly HashSet<int> _pendingSetup = []; // respawned for a duel, set up on spawn
    CCSPlayerController? _lastLoser;

    Duel? DuelOf(CCSPlayerController p) => _duels.FirstOrDefault(d => d.Has(p));
    static bool IsPlaying(CCSPlayerController p) => p is { IsValid: true, IsHLTV: false } && p.Team > CsTeam.Spectator;
    // LifeState, not Health: a player who joined a team but never spawned has a pawn with 100 health while dead
    static bool IsAlive(CCSPlayerController p) =>
        p.PlayerPawn.Value is { } pawn && pawn.LifeState == (byte)LifeState_t.LIFE_ALIVE && pawn.Health > 0;

    public override void Load(bool hotReload)
    {
        RegisterListener<Listeners.OnMapStart>(_ =>
        {
            _debugBots = 0;
            _botQuota = -1; // map start resets bot_quota (CSS_BOELK_MAP_COMMANDS)
            _arenas = [];
            _duels.Clear();
            _waiting.Clear();
            _menus.Clear();
            _intros.Clear();
            AddTimer(1f, SetupMap, TimerFlags.STOP_ON_MAPCHANGE);
        });
        LoadRoundPrefs();
        RegisterListener<Listeners.OnTick>(TickPopups);
        RegisterListener<Listeners.OnPlayerTakeDamagePre>(OnTakeDamage);
        // Matching runs every second (not as a one-shot timer after each change: those die on map
        // changes and left matching stuck). Waiting players get matched within a second.
        AddTimer(1f, Match, TimerFlags.REPEAT);
        if (Backend is { } backend) Task.Run(() => ListenForUpdates(backend));
        if (hotReload) SetupMap();
        Logger.LogInformation("BoelkArena: reporting to {Url}", Config.Url);
    }

    public override void Unload(bool hotReload) => _stop.Cancel();

    void SetupMap()
    {
        Server.ExecuteCommand(Config.ServerCommands);
        _arenas = ArenaFinder.Find();
        LoadSpots();
        Logger.LogInformation("BoelkArena: {Count} arena(s) on {Map}", _arenas.Count, Server.MapName);
        Restart();
    }

    // Everyone back to waiting (map start, new CS2 round); players still alive are slain
    void Restart()
    {
        _duels.Clear();
        _waiting.Clear();
        _pendingSetup.Clear();
        foreach (var p in Utilities.GetPlayers().Where(IsPlaying))
        {
            _waiting.Add(new Waiter(p, null));
            if (IsAlive(p)) p.PlayerPawn.Value!.CommitSuicide(false, true);
        }
        UpdateAllTags();
    }

    void Match()
    {
        if (_arenas.Count == 0) return; // map not set up yet
        if (!RoundRunning()) return;
        CheckSpawns();
        CheckRefills();
        LearnSpots();
        _waiting.RemoveAll(w => !IsPlaying(w.Player));
        // Not while choosing in a menu: its keys would move them around in the duel
        List<Waiter> Ready() => _waiting.Where(w => !_menus.ContainsKey(w.Player.Slot)).ToList();
        var candidates = Ready();
        if (candidates.Count < 2) return;
        // 4+: shuffle everyone. 3: the last loser sits out, so the winner plays the one who waited.
        if (candidates.Count == 3) candidates.RemoveAll(w => w.Player == _lastLoser);

        foreach (var (a, b) in Pair(candidates))
        {
            // Two who just fought each other only get a rematch once no other duel is running (then there's
            // nobody else to shuffle them with)
            if (Ready().Count < 4 && _duels.Count > 0 && IsRematch(a, b)) continue;
            var arena = a.Arena ?? b.Arena ?? FreeArenas().OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
            if (arena == null)
            {
                Logger.LogWarning("BoelkArena: no free arena for {A} vs {B}", a.Player.PlayerName, b.Player.PlayerName);
                break;
            }
            _waiting.Remove(a);
            _waiting.Remove(b);
            StartDuel(arena, a.Player, b.Player);
        }
        UpdateAllTags();
    }

    int _roundStuck; // seconds

    // CS2 sometimes goes back to warmup or never ends the freeze time, e.g. when the only player leaves and rejoins:
    // everybody stands frozen in their duel. Neither happens in a running arena round, so start a new one.
    bool RoundRunning()
    {
        if (GameRules() is not { } rules || !(rules.WarmupPeriod || rules.FreezePeriod) || !Utilities.GetPlayers().Any(IsPlaying))
        {
            _roundStuck = 0;
            return true;
        }
        if (++_roundStuck % 5 == 3) // again 5 seconds later if that didn't help
        {
            Logger.LogWarning("BoelkArena: the round is stuck (warmup: {Warmup}, freeze time: {Freeze}), restarting it", rules.WarmupPeriod, rules.FreezePeriod);
            Server.ExecuteCommand("mp_warmuptime 0; mp_freezetime 0; mp_warmup_end; mp_restartgame 1");
        }
        return false;
    }

    static CCSGameRules? GameRules() => Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;

    // A duel player is still dead after the duel started (respawn didn't work): try again, and after 5 seconds give up on
    // the duel (both back to waiting, unrated) instead of leaving the other one standing alone forever
    void CheckSpawns()
    {
        foreach (var duel in _duels.ToList())
        {
            // (A duel player who dies ends the duel, so a dead one here was never spawned)
            var missing = new[] { duel.T, duel.Ct }.Where(p => p.IsValid && !IsAlive(p)).ToList();
            if (missing.Count == 0 || Server.CurrentTime - duel.StartedAt < 1.5f) continue;
            if (Server.CurrentTime - duel.StartedAt < 5f)
            {
                // Once only: respawning a player who is in fact alive breaks their model (invisible player)
                if (!duel.RespawnRetried)
                {
                    duel.RespawnRetried = true;
                    missing.ForEach(p => { _pendingSetup.Add(p.Slot); p.Respawn(); });
                }
                continue;
            }
            Logger.LogWarning("BoelkArena: could not respawn {Players} for their duel, cancelling it", string.Join(", ", missing.Select(p => p.PlayerName)));
            _duels.Remove(duel);
            foreach (var p in new[] { duel.T, duel.Ct }.Where(IsPlaying))
            {
                _pendingSetup.Remove(p.Slot);
                _waiting.Add(new Waiter(p, IsAlive(p) ? duel.Arena : null));
            }
        }
    }

    // Random pairs; of a few shuffles, the one with the fewest rematches of the last duel
    List<(Waiter, Waiter)> Pair(List<Waiter> players)
    {
        List<(Waiter, Waiter)> best = [];
        var bestRematches = int.MaxValue;
        for (var attempt = 0; attempt < 10 && bestRematches > 0; attempt++)
        {
            var shuffled = players.OrderBy(_ => Random.Shared.Next()).ToList();
            var pairs = Enumerable.Range(0, shuffled.Count / 2).Select(i => (shuffled[2 * i], shuffled[2 * i + 1])).ToList();
            var rematches = pairs.Count(p => IsRematch(p.Item1, p.Item2));
            if (rematches < bestRematches) (best, bestRematches) = (pairs, rematches);
        }
        return best;
    }

    bool IsRematch(Waiter a, Waiter b) => _lastOpponent.GetValueOrDefault(a.Player.Slot, -1) == b.Player.Slot;

    // Refill rounds (grenades, ...): checked every second; a duel player without the round's weapon gets it
    // back RefillSeconds after it went missing. (The taser stays in the hand after firing, see OnWeaponFire.)
    readonly Dictionary<int, float> _missingSince = new(); // player slot -> time the weapon was first missing

    void CheckRefills()
    {
        foreach (var duel in _duels)
        {
            if (!duel.Type.Refill || duel.Weapon is not { } weapon) continue;
            foreach (var p in new[] { duel.T, duel.Ct })
            {
                if (!p.IsValid || !IsAlive(p) || _pendingSetup.Contains(p.Slot)) continue;
                var has = p.PlayerPawn.Value!.WeaponServices?.MyWeapons.Any(w => w.Value?.DesignerName == weapon) ?? true;
                if (has)
                    _missingSince.Remove(p.Slot);
                else if (!_missingSince.TryGetValue(p.Slot, out var since))
                    _missingSince[p.Slot] = Server.CurrentTime;
                else if (Server.CurrentTime - since >= duel.Type.RefillSeconds)
                {
                    _missingSince.Remove(p.Slot);
                    p.GiveNamedItem(weapon);
                }
            }
        }
    }

    // ---------------------------------------------------------------- learned start places

    // Map name -> [x, y, z] of the learned places in all its arenas (each belongs to the closest one)
    Dictionary<string, List<float[]>> _learned = new();
    string SpotsFile => Path.Combine(ModuleDirectory, "learned-spots.json");

    void LoadSpots()
    {
        if (_arenas.Count == 0) return;
        try
        {
            if (File.Exists(SpotsFile))
                _learned = JsonSerializer.Deserialize<Dictionary<string, List<float[]>>>(File.ReadAllText(SpotsFile)) ?? new();
        }
        catch (Exception ex) { Logger.LogWarning("BoelkArena: could not read {File}: {Error}", SpotsFile, ex.Message); }
        foreach (var s in _learned.GetValueOrDefault(Server.MapName) ?? [])
        {
            var position = new Vector3(s[0], s[1], s[2]);
            _arenas.MinBy(a => a.DistanceTo(position))!.Learn(position);
        }
        Logger.LogInformation("BoelkArena: {Count} start places", _arenas.Sum(a => a.Spots.Count));
    }

    // Every second: where a duel player stands upright on the ground, another one can start
    void LearnSpots()
    {
        var learned = false;
        foreach (var duel in _duels.Where(d => Server.CurrentTime - d.StartedAt > 3f))
            foreach (var p in new[] { duel.T, duel.Ct })
            {
                if (!p.IsValid || !IsAlive(p) || _pendingSetup.Contains(p.Slot)) continue;
                var pawn = p.PlayerPawn.Value!;
                var flags = (PlayerFlags)pawn.Flags;
                if (pawn.AbsOrigin == null || !flags.HasFlag(PlayerFlags.FL_ONGROUND) || flags.HasFlag(PlayerFlags.FL_DUCKING)) continue;
                var position = ArenaFinder.ToVector3(pawn.AbsOrigin);
                if (!duel.Arena.Learn(position)) continue;
                if (!_learned.TryGetValue(Server.MapName, out var list)) _learned[Server.MapName] = list = [];
                list.Add([position.X, position.Y, position.Z]);
                learned = true;
            }
        if (learned) File.WriteAllText(SpotsFile, JsonSerializer.Serialize(_learned));
    }

    IEnumerable<Arena> FreeArenas() =>
        _arenas.Where(a => _duels.All(d => d.Arena != a) && _waiting.All(w => w.Arena != a));

    void StartDuel(Arena arena, CCSPlayerController t, CCSPlayerController ct)
    {
        var type = PickRoundType(t, ct);
        var duel = new Duel(arena, t, ct, type, Pick(type.Weapons), Pick(type.Secondary), _randomSpawns);
        _duels.Add(duel);
        _lastOpponent[t.Slot] = ct.Slot;
        _lastOpponent[ct.Slot] = t.Slot;

        foreach (var (p, team) in new[] { (t, CsTeam.Terrorist), (ct, CsTeam.CounterTerrorist) })
        {
            if (p.Team != team) p.SwitchTeam(team); // SwitchTeam keeps an alive player alive
            if (IsAlive(p))
                SetupPlayer(p, duel);
            else
            {
                // Respawn a moment after the team switch: in the same frame it doesn't take effect yet
                _pendingSetup.Add(p.Slot);
                AddTimer(0.5f, () => { if (p.IsValid && !IsAlive(p) && DuelOf(p) == duel) p.Respawn(); }, TimerFlags.STOP_ON_MAPCHANGE);
            }
            var weapon = type.Custom ? $"{Short(CustomWeapon(p))} - change with !weapon" : Short(duel.Weapon);
            p.PrintToChat($" {ChatColors.Green}[Arena {arena.Id}]{ChatColors.Default} vs {ChatColors.Gold}{duel.Other(p).PlayerName}{ChatColors.Default} - {type.Name} ({weapon})");
        }
    }

    static string? Pick(List<string> list) => list.Count == 0 ? null : list[Random.Shared.Next(list.Count)];

    // Headshot only rounds. Not mp_damage_headshot_only: that applies to every arena. Falling and !kill still work.
    HookResult OnTakeDamage(CCSPlayerPawn victim, CTakeDamageInfo info)
    {
        if (victim.OriginalController.Value is not { } p || DuelOf(p) is not { Type.HeadshotOnly: true }) return HookResult.Continue;
        var byPlayer = info.Attacker.Value is { DesignerName: "player" } attacker && attacker.Index != victim.Index;
        return byPlayer && info.GetHitGroup() != HitGroup_t.HITGROUP_HEAD ? HookResult.Handled : HookResult.Continue;
    }

    // Teleport into the arena, the round type's health/armor, the duel's weapons
    void SetupPlayer(CCSPlayerController p, Duel duel)
    {
        var pawn = p.PlayerPawn.Value;
        if (pawn == null) return;
        _missingSince.Remove(p.Slot);
        var spot = p == duel.T ? duel.Spots.T : duel.Spots.Ct;
        pawn.Teleport(new Vector(spot.Position.X, spot.Position.Y, spot.Position.Z), new QAngle(0, duel.Arena.YawOf(spot), 0), new Vector(0, 0, 0));
        ResetPlayer(p, duel.Type.Armor, duel.Type.Helmet, duel.Type.Health);
        SetVisible(pawn, !duel.Type.Invisible);
        p.RemoveWeapons();
        var weapon = duel.Type.Custom ? CustomWeapon(p) : duel.Weapon;
        if (duel.Type.Knife || weapon == null) p.GiveNamedItem("weapon_knife");
        if (duel.Secondary != null) p.GiveNamedItem(duel.Secondary);
        if (weapon != null) p.GiveNamedItem(weapon);
        ClearDecals(p);
        ShowIntro(p, duel.Other(p));
    }

    // Blood and bullet holes, only on this player's screen. The console commands for it need sv_cheats, this message doesn't
    void ClearDecals(CCSPlayerController p)
    {
        if (p.IsBot) return;
        try
        {
            using var message = UserMessage.FromId((int)EBaseGameEvents.GE_ClearWorldDecalsEvent);
            message.SetUInt("flagstoclear", uint.MaxValue); // every kind
            message.Send(p);
        }
        catch (Exception ex) { Logger.LogWarning("BoelkArena: could not clear the decals: {Error}", ex.Message); } // e.g. changed by a CS2 update
    }

    static void SetVisible(CCSPlayerPawn pawn, bool visible)
    {
        pawn.Render = Color.FromArgb(visible ? 255 : 0, 255, 255, 255);
        Utilities.SetStateChanged(pawn, "CBaseModelEntity", "m_clrRender");
    }

    void ResetPlayer(CCSPlayerController p, bool armor, bool helmet, int health = 100)
    {
        var pawn = p.PlayerPawn.Value;
        if (pawn == null) return;
        pawn.Health = health;
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
        Server.NextWorldUpdate(() =>
        {
            if (!p.IsValid || p.PlayerPawn.Value is not { } pw) return;
            pw.ArmorValue = armor ? 100 : 0;
            Utilities.SetStateChanged(pw, "CCSPlayerPawn", "m_ArmorValue");
            if (pw.ItemServices != null)
            {
                _ = new CCSPlayer_ItemServices(pw.ItemServices.Handle) { HasHelmet = helmet };
                Utilities.SetStateChanged(pw, "CBasePlayerPawn", "m_pItemServices");
            }
        });
    }

    // A duel is over: the winner waits alive (full health) in the arena, the loser waits dead
    void EndDuel(Duel duel, CCSPlayerController loser, bool rated)
    {
        _duels.Remove(duel);
        var winner = duel.Other(loser);
        if (IsPlaying(winner))
        {
            _waiting.Add(new Waiter(winner, IsAlive(winner) ? duel.Arena : null));
            if (IsAlive(winner)) ResetPlayer(winner, duel.Type.Armor, duel.Type.Helmet);
        }
        if (IsPlaying(loser)) _waiting.Add(new Waiter(loser, null));
        _lastLoser = loser;
        if (rated)
        {
            _streaks[Key(winner)] = _streaks.GetValueOrDefault(Key(winner)) + 1;
            _streaks.Remove(Key(loser));
            ReportDuel(winner, loser, duel.Arena);
        }
        UpdateAllTags();
    }

    // Player gone or spectating: their duel ends unrated, they stop waiting
    void Leave(CCSPlayerController p)
    {
        _pendingSetup.Remove(p.Slot);
        _menus.Remove(p.Slot);
        _intros.Remove(p.Slot);
        if (DuelOf(p) is { } duel) EndDuel(duel, p, rated: false);
        _waiting.RemoveAll(w => w.Player == p);
    }

    // ---------------------------------------------------------------- game events

    // A new CS2 round (only after mp_restartgame or the 60 min round time): start over
    [GameEventHandler]
    public HookResult OnRoundStart(EventRoundStart e, GameEventInfo info)
    {
        AddTimer(0.2f, Restart, TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawn(EventPlayerSpawn e, GameEventInfo info)
    {
        var p = e.Userid;
        if (p is not { IsValid: true }) return HookResult.Continue;
        Server.NextFrame(() =>
        {
            if (!p.IsValid) return;
            if (_pendingSetup.Remove(p.Slot) && DuelOf(p) is { } duel)
                SetupPlayer(p, duel);
            else if (DuelOf(p) == null && IsAlive(p))
                p.PlayerPawn.Value!.CommitSuicide(false, true); // spawned outside a duel (team join)
        });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerDeath(EventPlayerDeath e, GameEventInfo info)
    {
        var victim = e.Userid;
        if (victim is not { IsValid: true }) return HookResult.Continue;
        if (DuelOf(victim) is { } duel)
            EndDuel(duel, victim, rated: true);
        else if (_waiting.FirstOrDefault(w => w.Player == victim) is { } w)
            w.Arena = null; // a waiting winner died somehow: their arena is free again
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerTeam(EventPlayerTeam e, GameEventInfo info)
    {
        var p = e.Userid;
        if (p is not { IsValid: true } || p.IsHLTV || e.Disconnect) return HookResult.Continue;
        var team = (CsTeam)e.Team;
        Server.NextFrame(() =>
        {
            if (!p.IsValid) return;
            if (team <= CsTeam.Spectator)
                Leave(p);
            else
                Wait(p);
        });
        return HookResult.Continue;
    }

    void Wait(CCSPlayerController p)
    {
        if (DuelOf(p) != null || _waiting.Any(w => w.Player == p)) return;
        _waiting.Add(new Waiter(p, null));
        UpdateAllTags();
    }

    [GameEventHandler]
    public HookResult OnPlayerConnectFull(EventPlayerConnectFull e, GameEventInfo info)
    {
        var p = e.Userid;
        UpdateBotQuota();
        // Put new players straight into a team, so they join the waiting list
        AddTimer(1f, () =>
        {
            if (p is not { IsValid: true, IsHLTV: false }) return;
            if (p.Team == CsTeam.None) p.ChangeTeam(CsTeam.Terrorist);
            else if (IsPlaying(p)) Wait(p); // rejoined: CS2 puts them back into their old team without a team event
        }, TimerFlags.STOP_ON_MAPCHANGE);
        AddTimer(4f, () => { if (p is { IsValid: true, IsBot: false, IsHLTV: false }) PrintHelp(p); }, TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerDisconnect(EventPlayerDisconnect e, GameEventInfo info)
    {
        if (e.Userid is { IsValid: true } p) Leave(p);
        AddTimer(0.1f, UpdateBotQuota, TimerFlags.STOP_ON_MAPCHANGE); // still listed during the event
        return HookResult.Continue;
    }

    // Grenade refill: as soon as the thrown grenade goes off. (The every-second check in CheckRefills alone
    // missed molotovs: a thrown one can stay listed in the inventory.)
    [GameEventHandler]
    public HookResult OnHeDetonate(EventHegrenadeDetonate e, GameEventInfo info) { RefillNow(e.Userid); return HookResult.Continue; }

    [GameEventHandler]
    public HookResult OnMolotovDetonate(EventMolotovDetonate e, GameEventInfo info) { RefillNow(e.Userid); return HookResult.Continue; }

    void RefillNow(CCSPlayerController? p)
    {
        if (p is not { IsValid: true } || !IsAlive(p) || DuelOf(p) is not { Type.Refill: true, Weapon: { } weapon }) return;
        _missingSince.Remove(p.Slot);
        p.RemoveItemByDesignerName(weapon); // a thrown one may still be listed
        p.GiveNamedItem(weapon);
    }

    // Taser refill: a fired taser stays in the hand (recharging), so CheckRefills can't see it's used up -
    // replace it with a fresh one RefillSeconds after each shot
    [GameEventHandler]
    public HookResult OnWeaponFire(EventWeaponFire e, GameEventInfo info)
    {
        var p = e.Userid;
        if (e.Weapon != "weapon_taser" || p is not { IsValid: true }) return HookResult.Continue;
        if (DuelOf(p) is not { Type.Refill: true, Weapon: "weapon_taser" } duel) return HookResult.Continue;
        const string duelWeapon = "weapon_taser";
        AddTimer(duel.Type.RefillSeconds, () =>
        {
            if (!p.IsValid || DuelOf(p) != duel || !IsAlive(p)) return;
            p.RemoveItemByDesignerName(duelWeapon);
            p.GiveNamedItem(duelWeapon);
        }, TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    // ---------------------------------------------------------------- round type preferences (!rounds)

    // SteamID64 -> round type name -> enabled; players without a choice get EnabledByDefault
    Dictionary<string, Dictionary<string, bool>> _roundPrefs = new();
    string RoundPrefsFile => Path.Combine(ModuleDirectory, "round-prefs.json");

    void LoadRoundPrefs()
    {
        try
        {
            if (File.Exists(RoundPrefsFile))
                _roundPrefs = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, bool>>>(File.ReadAllText(RoundPrefsFile)) ?? new();
            if (File.Exists(CustomWeaponsFile))
                _customWeapons = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(CustomWeaponsFile)) ?? new();
        }
        catch (Exception ex) { Logger.LogWarning("BoelkArena: could not read {File}: {Error}", RoundPrefsFile, ex.Message); }
    }

    bool Enabled(CCSPlayerController p, RoundType type) =>
        p.IsBot ? type.EnabledByDefault
        : _roundPrefs.GetValueOrDefault(p.SteamID.ToString())?.GetValueOrDefault(type.Name, type.EnabledByDefault) ?? type.EnabledByDefault;

    // Without the ones turned off in the frontend (all of them off = all on)
    List<RoundType> AllowedRounds() =>
        Config.RoundTypes.Where(t => !_disabledRounds.Contains(t.Name)).ToList() is { Count: > 0 } allowed ? allowed : Config.RoundTypes;

    // Random round type both players have enabled; if they have none in common, any default one
    RoundType PickRoundType(CCSPlayerController a, CCSPlayerController b)
    {
        var allowed = AllowedRounds();
        var common = allowed.Where(t => Enabled(a, t) && Enabled(b, t)).ToList();
        if (common.Count == 0) common = allowed.Where(t => t.EnabledByDefault).ToList();
        if (common.Count == 0) common = allowed;
        return common.Count == 0 ? new RoundType { Name = "Knife" } : common[Random.Shared.Next(common.Count)];
    }

    [ConsoleCommand("css_rounds", "Choose which arena round types you want to play")]
    [ConsoleCommand("css_guns", "Choose which arena round types you want to play")]
    [ConsoleCommand("css_round", "Choose which arena round types you want to play")]
    public void OnRounds(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller is not { IsValid: true, IsBot: false } p) return;
        OpenMenu(p, new Menu("Round types", "on/off", AllowedRounds().Select(type => new MenuOption(
            () => $"<font color='{(Enabled(p, type) ? "lime" : "grey")}'>{(Enabled(p, type) ? "ON" : "OFF")}</font> {WebUtility.HtmlEncode(type.Name)}",
            () =>
            {
                var key = p.SteamID.ToString();
                if (!_roundPrefs.TryGetValue(key, out var prefs)) _roundPrefs[key] = prefs = new();
                prefs[type.Name] = !Enabled(p, type);
                File.WriteAllText(RoundPrefsFile, JsonSerializer.Serialize(_roundPrefs));
            })).ToList()));
    }

    // ---------------------------------------------------------------- center popup menu

    // Same controls and look as the map vote in our PugSharp patch: W/S move, D selects (E would also open the
    // buy menu), plus A for back/close
    record MenuOption(Func<string> Label, Action Select);

    class Menu(string title, string action, List<MenuOption> options, Menu? back = null)
    {
        public string Title = title, Action = action;
        public List<MenuOption> Options = options;
        public Menu? Back = back;
        public int Position;
    }

    class OpenedMenu(CCSPlayerController player, Menu menu)
    {
        public CCSPlayerController Player = player;
        public Menu Menu = menu;
        public PlayerButtons? Held; // buttons down in the last tick, so a key counts once per press; null = not shown yet
        public float LastInput, ShownAt;
        public bool Active; // takes input; gray until then
    }

    const float MenuInputDelay = 1f; // no input right after it pops up: people are often still moving from their duel
    const float MenuIdleSeconds = 20f; // then it closes by itself, so nobody waits for an absent opponent
    readonly Dictionary<int, OpenedMenu> _menus = new(); // player slot -> their menu

    void OpenMenu(CCSPlayerController p, Menu menu)
    {
        if (menu.Options.Count == 0) return;
        _menus[p.Slot] = new OpenedMenu(p, menu);
        if (DuelOf(p) != null) p.PrintToChat($" {ChatColors.Green}[Arena]{ChatColors.Default} The menu opens after this duel");
    }

    void CloseMenu(CCSPlayerController p)
    {
        if (_menus.Remove(p.Slot, out var open) && open.Held != null) p.PrintToCenterHtml(" ", 1);
        if (_menus.Count == 0 && _intros.Count == 0) SetGameRestart(false);
    }

    // ---------------------------------------------------------------- opponent popup at the start of a duel

    const float IntroSeconds = 2f;
    const int MinStreak = 6; // more than 5 wins in a row
    readonly Dictionary<int, (CCSPlayerController Player, string Html, float Until)> _intros = new(); // player slot -> popup
    readonly Dictionary<string, int> _streaks = new(); // player key -> duels won in a row

    void ShowIntro(CCSPlayerController p, CCSPlayerController opponent)
    {
        if (p.IsBot || !opponent.IsValid) return;
        var elo = _ratings is { } ratings ? $" ({ratings.GetValueOrDefault(Key(opponent), StartRating)} ELO)" : "";
        var html = $"<font class='fontSize-l'>vs <font color='#ffd700'>{WebUtility.HtmlEncode(opponent.PlayerName)}</font>{elo}</font>";
        var streak = _streaks.GetValueOrDefault(Key(p));
        if (streak >= MinStreak) html += $"<br><font class='fontSize-ml'><font color='lime'>You're on a streak: {streak} wins in a row!</font></font>";
        _intros[p.Slot] = (p, html, Server.CurrentTime + IntroSeconds);
    }

    void TickIntros()
    {
        foreach (var (slot, (p, html, until)) in _intros.ToList())
        {
            // Over with the duel, as a menu may come up then
            if (!p.IsValid || Server.CurrentTime > until || DuelOf(p) == null) _intros.Remove(slot);
            else p.PrintToCenterHtml(html, 1);
        }
    }

    // CS2 hides center popups again every second unless the game is "restarting" (workaround from FlashingHtmlHudFix)
    static void SetGameRestart(bool on)
    {
        var rules = GameRules();
        if (rules != null) rules.GameRestart = on && rules.RestartRoundTime < Server.CurrentTime;
    }

    // Every tick: popups sent only once fade out
    void TickPopups()
    {
        if (_menus.Count == 0 && _intros.Count == 0) return;
        SetGameRestart(true);
        TickIntros();
        foreach (var (slot, open) in _menus.ToList())
        {
            var p = open.Player;
            if (!p.IsValid)
            {
                _menus.Remove(slot);
                continue;
            }
            if (DuelOf(p) != null) continue; // shown once the duel is over

            var buttons = p.Pawn.Value?.MovementServices != null ? p.Buttons : 0;
            // First tick: whatever is held right now isn't meant for the menu
            if (open.Held == null) open.ShownAt = Server.CurrentTime;
            if (!open.Active && Server.CurrentTime - open.ShownAt >= MenuInputDelay)
            {
                open.Active = true;
                p.ExecuteClientCommand("play sounds/ui/buttonclick");
            }
            var pressed = open.Active ? buttons & ~(open.Held ?? buttons) : 0;
            if (open.Held == null || pressed != 0) open.LastInput = Server.CurrentTime;
            open.Held = buttons;

            var menu = open.Menu;
            var step = pressed.HasFlag(PlayerButtons.Forward) ? -1 : pressed.HasFlag(PlayerButtons.Back) ? 1 : 0;
            menu.Position = (menu.Position + step + menu.Options.Count) % menu.Options.Count;
            if (pressed.HasFlag(PlayerButtons.Moveright))
                menu.Options[menu.Position].Select();
            else if (pressed.HasFlag(PlayerButtons.Moveleft) && menu.Back != null)
                open.Menu = menu.Back;
            else if (pressed.HasFlag(PlayerButtons.Moveleft) || Server.CurrentTime - open.LastInput > MenuIdleSeconds)
                CloseMenu(p);

            if (_menus.GetValueOrDefault(slot) == open) p.PrintToCenterHtml(Render(open.Menu, open.Active), 1);
        }
        if (_menus.Count == 0 && _intros.Count == 0) SetGameRestart(false);
    }

    static string Render(Menu menu, bool active)
    {
        const int visible = 4; // a fifth line at this text size ends up outside of the popup
        var yellow = active ? "<font color='#ffd700'>" : "<font color='#888888'>";
        var first = Math.Clamp(menu.Position - visible / 2, 0, Math.Max(0, menu.Options.Count - visible));
        var lines = menu.Options.Skip(first).Take(visible)
            .Select((o, i) => active && first + i == menu.Position ? $"{yellow}&gt;</font> {o.Label()}" : o.Label());
        var html = $"<font class='fontSize-l'>{menu.Title} {menu.Position + 1}/{menu.Options.Count}</font><br><font class='fontSize-sm'>{yellow}W/S</font> move, " +
            $"{yellow}D</font> {menu.Action}, {yellow}A</font> {(menu.Back == null ? "close" : "back")}</font><br><font class='fontSize-ml'>{string.Join("<br>", lines)}</font>";
        return active ? html : $"<font color='#888888'>{html}</font>";
    }

    // ---------------------------------------------------------------- custom weapon (!weapon)

    static readonly (string Category, string[] Weapons)[] WeaponCategories =
    [
        ("Rifles", ["weapon_ak47", "weapon_m4a1_silencer", "weapon_m4a1", "weapon_galilar", "weapon_famas", "weapon_sg556", "weapon_aug"]),
        ("Snipers", ["weapon_awp", "weapon_ssg08", "weapon_scar20", "weapon_g3sg1"]),
        ("SMGs", ["weapon_mac10", "weapon_mp9", "weapon_mp7", "weapon_p90", "weapon_mp5sd", "weapon_bizon", "weapon_ump45"]),
        ("Shotguns", ["weapon_xm1014", "weapon_nova", "weapon_mag7", "weapon_sawedoff"]),
        ("Heavy", ["weapon_m249", "weapon_negev"]),
        ("Pistols", ["weapon_deagle", "weapon_glock", "weapon_usp_silencer", "weapon_hkp2000", "weapon_elite", "weapon_tec9", "weapon_p250", "weapon_cz75a", "weapon_fiveseven", "weapon_revolver"]),
        ("Other", ["weapon_knife", "weapon_taser", "weapon_hegrenade", "weapon_molotov"]),
    ];

    // SteamID64 -> weapon for "Custom" rounds; players without a pick get a random rifle
    Dictionary<string, string> _customWeapons = new();
    string CustomWeaponsFile => Path.Combine(ModuleDirectory, "custom-weapons.json");

    string CustomWeapon(CCSPlayerController p) =>
        _customWeapons.GetValueOrDefault(p.SteamID.ToString()) ?? Pick(WeaponCategories[0].Weapons.ToList())!;

    static string Short(string? weapon) => weapon?.Replace("weapon_", "") ?? "knife";

    [ConsoleCommand("css_weapon", "Choose your weapon for Custom arena rounds")]
    [ConsoleCommand("css_custom", "Choose your weapon for Custom arena rounds")]
    public void OnWeapon(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller is not { IsValid: true, IsBot: false } p) return;
        var categories = new Menu($"Weapon: {Short(CustomWeapon(p))}", "open", []);
        foreach (var (category, weapons) in WeaponCategories)
        {
            var menu = new Menu(category, "select", weapons.Select(weapon => new MenuOption(() => Short(weapon), () =>
            {
                _customWeapons[p.SteamID.ToString()] = weapon;
                File.WriteAllText(CustomWeaponsFile, JsonSerializer.Serialize(_customWeapons));
                p.PrintToChat($" {ChatColors.Green}[Arena]{ChatColors.Default} Custom rounds: {ChatColors.Gold}{Short(weapon)}");
                CloseMenu(p);
            })).ToList(), categories);
            categories.Options.Add(new MenuOption(() => category, () => _menus[p.Slot].Menu = menu));
        }
        OpenMenu(p, categories);
    }

    // Also shown to everyone who joins
    [ConsoleCommand("css_help", "Lists the arena chat commands")]
    public void OnHelp(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller is { IsValid: true, IsBot: false }) PrintHelp(caller);
    }

    static void PrintHelp(CCSPlayerController p)
    {
        p.PrintToChat($" {ChatColors.Green}[Arena]{ChatColors.Default} Commands:");
        foreach (var (command, text) in new[]
        {
            ("!rounds", "choose your round types"),
            ("!weapon", "choose your weapon for Custom rounds"),
            ("!close", "close the menu"),
            ("!kill", "suicide, loses the duel"),
            ("!help", "show this list"),
        })
            p.PrintToChat($" {ChatColors.Gold}{command}{ChatColors.Default} - {text}");
    }

    // !kill: suicide. In a duel that counts as a loss (the opponent wins, rated).
    [ConsoleCommand("css_kill", "Kills yourself")]
    public void OnKill(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller is { IsValid: true } && IsAlive(caller)) caller.PlayerPawn.Value!.CommitSuicide(false, true);
    }

    [ConsoleCommand("css_close", "Closes the open menu")]
    public void OnClose(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller is { IsValid: true }) CloseMenu(caller);
    }

    // ---------------------------------------------------------------- backend: ELO reports, tags, settings

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };
    readonly CancellationTokenSource _stop = new();

    // Player key (SteamID64, bots "bot:<name>", see backend elo.ts playerKey) -> tag text. Replaced as a
    // whole on every state received (so a reset in the frontend clears it); written by the background
    // listener and HTTP callbacks, read on the main thread.
    volatile ConcurrentDictionary<string, string> _tags = new();
    const int StartRating = 1000; // as in the backend's elo.ts
    volatile Dictionary<string, int>? _ratings; // player key -> ELO, replaced as a whole; null = backend never reached
    volatile string _defaultTag = "1000"; // players without a rating yet
    volatile bool _fillBot;
    volatile bool _randomSpawns = true;
    volatile List<string> _disabledRounds = []; // round type names

    static string Key(CCSPlayerController p) => p.IsBot ? $"bot:{p.PlayerName}" : p.SteamID.ToString();

    // The duel webhook is http://<backend>/api/instances/<name>/duel-events; the ranking lives at
    // <backend>/api/elo, the push socket at ws://<backend>/ws/events
    string? Backend => Config.Url.IndexOf("/api/", StringComparison.Ordinal) is var i and >= 0 ? Config.Url[..i] : null;

    void ReportDuel(CCSPlayerController winner, CCSPlayerController loser, Arena arena)
    {
        if (string.IsNullOrWhiteSpace(Config.Url) || !winner.IsValid || !loser.IsValid) return;
        var body = new
        {
            @event = "duel",
            arena = $"ARENA {arena.Id}",
            winner = new { steamId = winner.SteamID.ToString(), name = winner.PlayerName, isBot = winner.IsBot },
            loser = new { steamId = loser.SteamID.ToString(), name = loser.PlayerName, isBot = loser.IsBot },
        };
        var url = Config.Url;
        Task.Run(async () =>
        {
            // ponytail: a failed send loses this duel's rating change; no retry queue
            try
            {
                var response = await Http.PostAsJsonAsync(url, body);
                var result = await response.Content.ReadFromJsonAsync<DuelResponse>();
                foreach (var (key, tag) in result?.Tags ?? []) _tags[key] = tag;
                Server.NextFrame(UpdateAllTags);
            }
            catch { }
        });
    }

    async Task ListenForUpdates(string backend)
    {
        var eventsUrl = new Uri(System.Text.RegularExpressions.Regex.Replace(backend, "^http", "ws") + "/ws/events");
        var buffer = new byte[64 * 1024];
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(eventsUrl, _stop.Token);
                Apply(await Http.GetFromJsonAsync<EloResponse>(backend + "/api/elo", _stop.Token)); // catch up
                while (socket.State == WebSocketState.Open)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await socket.ReceiveAsync(buffer, _stop.Token);
                        message.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    if (part.MessageType == WebSocketMessageType.Close) break;

                    using var doc = JsonDocument.Parse(message.ToArray());
                    if (doc.RootElement.TryGetProperty("type", out var type) && type.GetString() == "elo")
                        Apply(doc.RootElement.GetProperty("data").Deserialize<EloResponse>());
                }
            }
            catch { } // backend down or restarted: keep the last tags and settings, reconnect
            try { await Task.Delay(2000, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    void Apply(EloResponse? state)
    {
        if (state == null) return;
        _tags = new(state.Ranking.ToDictionary(p => p.SteamId, p => p.Tag));
        _ratings = state.Ranking.ToDictionary(p => p.SteamId, p => (int)Math.Round(p.Rating));
        _defaultTag = state.DefaultTag;
        _fillBot = state.Settings.FillBot;
        _randomSpawns = state.Settings.RandomSpawns ?? true;
        _disabledRounds = state.Settings.DisabledRounds ?? [];
        Server.NextFrame(() => { UpdateAllTags(); UpdateBotQuota(); });
    }

    void UpdateAllTags()
    {
        foreach (var player in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false }))
        {
            var where = DuelOf(player) is { } duel ? $"ARENA {duel.Arena.Id}" : "WAIT";
            var tag = $"{where} | {_tags.GetValueOrDefault(Key(player), _defaultTag)}";
            if (player.Clan == tag) continue;
            player.Clan = tag;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_szClan");
        }
    }

    // Prints every player's current clan tag and duel to the server console (for checking)
    [ConsoleCommand("css_arena_tags", "Lists the arena/ELO clan tags and duels of all players")]
    public void OnArenaTags(CCSPlayerController? caller, CommandInfo info)
    {
        foreach (var p in Utilities.GetPlayers().Where(p => p is { IsValid: true, IsHLTV: false }))
            info.ReplyToCommand($"[{p.Clan}] {p.PlayerName}{(DuelOf(p) is { } d ? $" vs {d.Other(p).PlayerName} ({d.Type.Name})" : "")}");
        info.ReplyToCommand($"{_arenas.Count} arenas, {_duels.Count} duels, {_waiting.Count} waiting");
    }

    int _debugBots; // css_bots, 0 = off
    int _botQuota = -1;

    // Server console (also the one in the frontend) or admins: the bots' duels are rated like all others
    [ConsoleCommand("css_bots", "Debug: fills the arenas with bots: css_bots <count>, 0 = off")]
    [RequiresPermissions("@css/root")]
    public void OnBots(CCSPlayerController? caller, CommandInfo info)
    {
        if (!int.TryParse(info.GetArg(1), out var count) || count < 0)
        {
            info.ReplyToCommand("Usage: css_bots <count>, 0 = off");
            return;
        }
        _debugBots = count;
        // CS2 otherwise waits for a human before any bot joins
        Server.ExecuteCommand($"bot_join_after_player {(count > 0 ? 0 : 1)}");
        UpdateBotQuota();
        info.ReplyToCommand(count > 0 ? $"Adding {count} debug bots (their duels change the ELO)" : "Debug bots off");
        // CS2 refuses bots without any message
        if (count > 0)
            AddTimer(3f, () =>
            {
                if (_debugBots > 0 && !Utilities.GetPlayers().Any(p => p is { IsValid: true, IsBot: true, IsHLTV: false }))
                    Logger.LogWarning("BoelkArena: no bots joined - {Map} probably has no navigation mesh. Try am_mirage_mid (workshop 3272916833)", Server.MapName);
            }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    void UpdateBotQuota()
    {
        var humans = Utilities.GetPlayers().Count(p => p is { IsValid: true, IsBot: false, IsHLTV: false });
        var quota = _debugBots > 0 ? _debugBots : _fillBot ? humans % 2 : 0;
        if (quota == _botQuota) return;
        _botQuota = quota;
        Server.ExecuteCommand($"bot_quota_mode normal; bot_quota {quota}");
    }

    record RankingEntry([property: JsonPropertyName("steamId")] string SteamId, [property: JsonPropertyName("tag")] string Tag,
        [property: JsonPropertyName("rating")] double Rating);
    record Settings([property: JsonPropertyName("fillBot")] bool FillBot,
        [property: JsonPropertyName("disabledRounds")] List<string>? DisabledRounds,
        [property: JsonPropertyName("randomSpawns")] bool? RandomSpawns);
    record EloResponse(
        [property: JsonPropertyName("ranking")] List<RankingEntry> Ranking,
        [property: JsonPropertyName("settings")] Settings Settings,
        [property: JsonPropertyName("defaultTag")] string DefaultTag);
    record DuelResponse([property: JsonPropertyName("tags")] Dictionary<string, string> Tags);
}
