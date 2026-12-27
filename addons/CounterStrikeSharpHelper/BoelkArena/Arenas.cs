// Finds the arenas on an arena map (am_*): groups the map's CT and T spawn points into clusters that are
// close to each other. Same approach as K4-Arenas' ArenaFinder (https://github.com/K4ryuu/K4-Arenas),
// written from scratch: a CT and a T spawn closer than ~1.1x the median distance from a spawn to its
// nearest enemy spawn belong to the same arena, then clusters whose centres are close are merged.
// ponytail: no support for maps that use info_teleport_destination instead of spawns (K4's "CYBERSHOKE"
// mode); add it if such a map is ever used.
using System.Numerics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace BoelkArena;

// Where a duel player can start. Yaw null = look towards the middle of the arena. Ct = side of a map spawn, null = learned
public record Spot(Vector3 Position, float? Yaw = null, bool? Ct = null);

// Spots: the map's spawns of both sides plus the places learned from players (some maps, e.g. am_redline, only
// have one spawn per side). Both duel players start on random ones, independent of each other, or (random spawns turned
// off in the frontend) each on a map spawn of their side.
public record Arena(int Id, List<Spot> Spots)
{
    const float LearnSpacing = 200f;
    const float MinSpawnDistance = 100f; // only so that they aren't inside each other

    public float DistanceTo(Vector3 position) => Spots.Min(s => Vector3.Distance(s.Position, position));

    // Adds a place where a player stood, unless there's a spot nearby already
    public bool Learn(Vector3 position)
    {
        if (DistanceTo(position) < LearnSpacing) return false;
        Spots.Add(new Spot(position));
        return true;
    }

    public (Spot T, Spot Ct) PickTwo(bool random)
    {
        if (!random)
        {
            Spot Side(bool ct) => Spots.Where(s => s.Ct == ct).OrderBy(_ => Random.Shared.Next()).First();
            return (Side(false), Side(true));
        }
        var a = Spots[Random.Shared.Next(Spots.Count)];
        var others = Spots.Where(s => Vector3.Distance(s.Position, a.Position) >= MinSpawnDistance).ToList();
        if (others.Count == 0) others = Spots.Where(s => s != a).ToList();
        return (a, others[Random.Shared.Next(others.Count)]);
    }

    public float YawOf(Spot spot)
    {
        if (spot.Yaw is { } yaw) return yaw;
        var middle = new Vector3(Spots.Average(s => s.Position.X), Spots.Average(s => s.Position.Y), 0) - spot.Position;
        return MathF.Atan2(middle.Y, middle.X) * 180 / MathF.PI;
    }
}

public static class ArenaFinder
{
    const float Factor = 1.1f;
    const float MergeFactor = 1.5f;

    public static List<Arena> Find()
    {
        var spawns = Utilities.FindAllEntitiesByDesignerName<SpawnPoint>("info_player_counterterrorist")
            .Concat(Utilities.FindAllEntitiesByDesignerName<SpawnPoint>("info_player_terrorist"))
            .Where(s => s.AbsOrigin != null)
            .ToList();
        static bool IsCt(SpawnPoint s) => s.DesignerName == "info_player_counterterrorist";
        if (!spawns.Any(IsCt) || spawns.All(IsCt)) return [];

        var enemyDistances = spawns
            .Select(s => spawns.Where(o => IsCt(o) != IsCt(s)).Min(o => Distance(s.AbsOrigin!, o.AbsOrigin!)))
            .OrderBy(d => d)
            .ToList();
        var threshold = enemyDistances[enemyDistances.Count / 2] * Factor;

        // Union-find over spawns: a CT and a T spawn within the threshold are in the same arena
        var parent = spawns.ToDictionary(s => s, s => s);
        SpawnPoint Root(SpawnPoint s) => parent[s] == s ? s : parent[s] = Root(parent[s]);
        foreach (var ct in spawns.Where(IsCt))
            foreach (var t in spawns.Where(s => !IsCt(s)))
                if (Distance(ct.AbsOrigin!, t.AbsOrigin!) <= threshold)
                    parent[Root(t)] = Root(ct);

        var clusters = spawns.GroupBy(Root).Select(g => g.ToList()).ToList();
        for (var merged = true; merged;)
        {
            merged = false;
            for (var i = 0; i < clusters.Count && !merged; i++)
                for (var j = i + 1; j < clusters.Count && !merged; j++)
                    if (Distance(Centre(clusters[i]), Centre(clusters[j])) < threshold * MergeFactor)
                    {
                        clusters[i].AddRange(clusters[j]);
                        clusters.RemoveAt(j);
                        merged = true;
                    }
        }

        return clusters
            .Where(c => c.Any(IsCt) && !c.All(IsCt))
            .Select((c, i) => new Arena(i + 1, c.Select(s => new Spot(ToVector3(s.AbsOrigin!), s.AbsRotation?.Y ?? 0, IsCt(s))).ToList()))
            .ToList();
    }

    public static Vector3 ToVector3(Vector v) => new(v.X, v.Y, v.Z);

    static float Distance(Vector a, Vector b) =>
        MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

    static Vector Centre(List<SpawnPoint> c) =>
        new(c.Average(s => s.AbsOrigin!.X), c.Average(s => s.AbsOrigin!.Y), c.Average(s => s.AbsOrigin!.Z));
}
