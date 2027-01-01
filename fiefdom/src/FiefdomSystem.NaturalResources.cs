using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Allows or ignores a specific natural resource vein (iron, copper, or stone rock) for Fiefdom automatic mining and Work tab staffing.
/// </summary>
public sealed record SetNaturalResourceAllowed(int Town, string Site, bool Allowed) : SimCommand, IPausedCommand;

/// <summary>
/// Restricts a Fiefdom outpost's natural resource mining to veins inside the town's walls (when the town has walls), or allows all veins in reach.
/// </summary>
public sealed record SetInsideWallsMiningOnly(int Town, bool InsideOnly) : SimCommand, IPausedCommand;

/// <summary>
/// Summary of one natural resource vein in a Fiefdom outpost's reach, shown on its building panel and in the Work tab inspector.
/// </summary>
public sealed record NaturalResourceVeinView(
    string SiteId,
    int Town,
    string LineKey,
    string Name,
    int YieldPercent,
    int Distance,
    bool OutsideWalls,
    bool Allowed,
    int Workers,
    int MaxOperators);

public sealed partial class FiefdomSystem
{
    #region Natural resource vein controls and wall awareness

    /// <summary>
    /// Canonical site ids of natural resource veins explicitly ignored by the player (excluded from Fiefdom work posts and TownMining).
    /// Saved from format 55.
    /// </summary>
    readonly SortedSet<string> _ignoredNaturalResources = new(StringComparer.Ordinal);

    void ClearNaturalResourceState() => _ignoredNaturalResources.Clear();

    void WriteNaturalResources(BinaryWriter w)
    {
        w.Write(_ignoredNaturalResources.Count);
        foreach (string id in _ignoredNaturalResources) w.Write(id);
    }

    void ReadNaturalResources(BinaryReader r)
    {
        _ignoredNaturalResources.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString();
            if (!string.IsNullOrEmpty(id)) _ignoredNaturalResources.Add(id);
        }
    }

    void HashNaturalResources(ref StateHasher h)
    {
        h.Add(_ignoredNaturalResources.Count + 5510);
        foreach (string id in _ignoredNaturalResources)
            h.Add(Rng.StableHash(id) + 5511);
    }

    internal bool IsNaturalResourceSite(BuildSite site) =>
        ProductionSystem.IsNatural(site.Id)
        || (site.WallParent is null && string.IsNullOrEmpty(site.Parent) && IsFoliageResourceRecord(site.Record));

    internal bool IsNaturalResourceIgnored(string siteId) =>
        _ignoredNaturalResources.Count > 0 && _ignoredNaturalResources.Contains(siteId);

    /// <summary>
    /// Pure geometric wall-ring test: computes the 2D convex hull of <paramref name="wallPoints"/> (requiring at least four wall/gate pieces)
    /// and intersects the ray from <paramref name="interiorAnchor"/> to <paramref name="targetPos"/> against hull edges. Returns true when the
    /// ray crosses a wall span and <paramref name="targetPos"/> lies more than 10 units beyond the outermost crossed wall edge.
    /// </summary>
    internal static bool IsOutsideTownWallsCore(Vector2 interiorAnchor, IReadOnlyList<Vector2> wallPoints, Vector2 targetPos)
    {
        if (wallPoints.Count < 4) return false;
        Vector2 delta = targetPos - interiorAnchor;
        float dist = delta.Length();
        if (dist <= 15f) return false;

        var hull = ConvexHull2D(wallPoints);
        if (hull.Count < 3) return false;

        Vector2 dir = delta / dist;
        float maxWallT = -1f;
        for (int i = 0; i < hull.Count; i++)
        {
            Vector2 a = hull[i];
            Vector2 b = hull[(i + 1) % hull.Count];
            Vector2 e = b - a;
            float denom = Cross2D(dir, e);
            if (MathF.Abs(denom) < 1e-5f) continue;

            Vector2 oa = a - interiorAnchor;
            float t = Cross2D(oa, e) / denom;
            float u = Cross2D(oa, dir) / denom;
            if (t <= 0f || u < -1e-4f || u > 1.0001f) continue;

            // Ignore a massive unbuilt gap chord (e.g. the open mouth of a U-shaped wall) when no wall actually spans that side.
            if (e.LengthSquared() > 120f * 120f)
            {
                Vector2 va = a - interiorAnchor;
                Vector2 vb = b - interiorAnchor;
                float la = va.Length(), lb = vb.Length();
                if (la > 1f && lb > 1f && Vector2.Dot(va, vb) / (la * lb) < -0.707f)
                    continue;
            }

            if (t > maxWallT) maxWallT = t;
        }
        return maxWallT > 0f && dist > maxWallT + 10f;
    }

    static float Cross2D(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    static List<Vector2> ConvexHull2D(IReadOnlyList<Vector2> points)
    {
        var pts = new List<Vector2>(points.Count);
        for (int i = 0; i < points.Count; i++) pts.Add(points[i]);
        pts.Sort(static (a, b) =>
        {
            int cx = a.X.CompareTo(b.X);
            return cx != 0 ? cx : a.Y.CompareTo(b.Y);
        });

        var hull = new List<Vector2>(pts.Count + 1);
        for (int i = 0; i < pts.Count; i++)
        {
            while (hull.Count >= 2 && Cross2D(hull[^1] - hull[^2], pts[i] - hull[^2]) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(pts[i]);
        }
        int lowerCount = hull.Count;
        for (int i = pts.Count - 2; i >= 0; i--)
        {
            while (hull.Count > lowerCount && Cross2D(hull[^1] - hull[^2], pts[i] - hull[^2]) <= 0f)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(pts[i]);
        }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>
    /// Computes the interior anchor (centroid of complete non-wall town buildings, falling back to <see cref="Centre(PlayerTown)"/>) and the
    /// list of complete wall and gate positions for <paramref name="town"/>.
    /// </summary>
    (Vector2 Anchor, List<Vector2> Walls) TownWallGeometry(World world, PlayerTown town)
    {
        var walls = new List<Vector2>();
        Vector2 buildingSum = Vector2.Zero;
        int buildingCount = 0;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Destroyed || !string.IsNullOrEmpty(site.Parent)) continue;
            bool isWall = GateRecords.Contains(site.Record)
                || site.WallParent is not null
                || (_construction?.IsWallPiece(site.Record) == true);
            var p2 = new Vector2(site.Position.X, site.Position.Z);
            if (isWall)
            {
                walls.Add(p2);
            }
            else if (!IsFoliageResourceRecord(site.Record))
            {
                buildingSum += p2;
                buildingCount++;
            }
        }
        Vector2 anchor = buildingCount > 0 ? buildingSum / buildingCount : Centre(town);
        return (anchor, walls);
    }

    internal bool TownHasWallEnclosure(World world, PlayerTown town)
    {
        if (IsCityProperty(town)) return false;
        var (_, walls) = TownWallGeometry(world, town);
        return walls.Count >= 4 && ConvexHull2D(walls).Count >= 3;
    }

    internal bool IsTownNaturalVein(World world, int townNumber, string siteId)
    {
        if (townNumber <= 0 || string.IsNullOrEmpty(siteId)) return false;
        if (FindTownByNumber(world, townNumber) is not { } town || IsCityProperty(town)) return false;
        string canonical = _production is not null ? EngineHooks.CanonicalSiteId(_production, world, siteId) : siteId;
        foreach (var (site, _) in AllTownNaturalVeins(world, town))
            if (string.Equals(site.Id, canonical, StringComparison.Ordinal))
                return true;
        return false;
    }

    internal bool IsOutsideTownWalls(World world, PlayerTown town, Vector3 pos)
    {
        if (IsCityProperty(town)) return false;
        var (anchor, walls) = TownWallGeometry(world, town);
        return IsOutsideTownWallsCore(anchor, walls, new Vector2(pos.X, pos.Z));
    }

    /// <summary>
    /// Whether natural resource site <paramref name="site"/> is currently excluded from Fiefdom mining in <paramref name="town"/> (either
    /// explicitly ignored by the player, or outside walls while <see cref="TownState.InsideWallsMiningOnly"/> is enabled).
    /// </summary>
    internal bool IsNaturalResourceBlocked(World world, PlayerTown? town, BuildSite site)
    {
        if (town is null || IsCityProperty(town) || !IsNaturalResourceSite(site)) return false;
        if (IsNaturalResourceIgnored(site.Id)) return true;
        if (KeyOf(town) is { } key && TownOf(key).InsideWallsMiningOnly && IsOutsideTownWalls(world, town, site.Position))
            return true;
        return false;
    }

    /// <summary>
    /// Enumerates every operable natural resource vein in <paramref name="town"/>'s reach (both allowed and ignored), in deterministic order.
    /// </summary>
    List<(BuildSite Site, Machine Machine)> AllTownNaturalVeins(World world, PlayerTown town)
    {
        var result = new List<(BuildSite Site, Machine Machine)>();
        if (IsCityProperty(town)) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var widx = GetWorldIndex(world);
        var bucket = widx.ForTown(town.Number);

        foreach (var m in widx.UnboundOperableMachines)
        {
            if (!IsAssignableWorkMachine(m.Data)) continue;
            if (!TryMakeNaturalSite(world, m.Site, town, out var natural)) continue;
            if (seen.Add(natural.Id)) result.Add((natural, m));
        }
        foreach (var (m, site) in bucket.CompleteMachines)
        {
            if (!IsAssignableWorkMachine(m.Data) || !IsNaturalResourceSite(site)) continue;
            if (seen.Add(site.Id)) result.Add((site, m));
        }
        return result;
    }

    /// <summary>
    /// Builds view entries for all natural resource veins belonging to <paramref name="town"/>, sorted inside-walls first, then by highest yield,
    /// then closest to town centre, then site id.
    /// </summary>
    List<NaturalResourceVeinView> BuildTownNaturalVeins(World world, PlayerTown town, TownState state)
    {
        var veins = AllTownNaturalVeins(world, town);
        if (veins.Count == 0) return [];
        var (anchor, walls) = TownWallGeometry(world, town);
        var centre = Centre(town);
        var list = new List<NaturalResourceVeinView>(veins.Count);
        foreach (var (site, m) in veins)
        {
            var p2 = new Vector2(site.Position.X, site.Position.Z);
            bool outside = IsOutsideTownWallsCore(anchor, walls, p2);
            int dist = (int)MathF.Round(Vector2.Distance(centre, p2));
            int yieldPct = (int)MathF.Round(m.Yield * 100f);
            bool allowed = !IsNaturalResourceIgnored(site.Id);
            int workers = 0;
            foreach (var h in _holders.Values)
                if (h.Town == state.Key && h.Site == site.Id && h.Offer == 0 && h.CustomKind is null)
                    workers++;
            list.Add(new NaturalResourceVeinView(
                site.Id,
                town.Number,
                LineOf(site),
                EngineHooks.SiteDisplayName(site),
                yieldPct,
                dist,
                outside,
                allowed,
                workers,
                Math.Max(1, m.Data.MaxOperators)));
        }
        list.Sort(static (a, b) =>
        {
            int c = a.OutsideWalls.CompareTo(b.OutsideWalls);
            if (c != 0) return c;
            c = b.YieldPercent.CompareTo(a.YieldPercent);
            if (c != 0) return c;
            c = a.Distance.CompareTo(b.Distance);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return list;
    }

    bool ApplyNaturalResourceCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetNaturalResourceAllowed cmd:
                ApplySetNaturalResourceAllowed(world, cmd);
                return true;
            case SetInsideWallsMiningOnly inside:
                ApplySetInsideWallsMiningOnly(world, inside);
                return true;
            default:
                return false;
        }
    }

    void ApplySetNaturalResourceAllowed(World world, SetNaturalResourceAllowed cmd)
    {
        if (string.IsNullOrEmpty(cmd.Site)) return;
        if (FindTownByNumber(world, cmd.Town) is not { } town || IsCityProperty(town) || !IsFiefdom(world, town) || KeyOf(town) is not { } key)
            return;
        string siteId = _production is not null ? EngineHooks.CanonicalSiteId(_production, world, cmd.Site) : cmd.Site;
        if (!IsTownNaturalVein(world, town.Number, siteId)) return;
        bool changed = cmd.Allowed ? _ignoredNaturalResources.Remove(siteId) : _ignoredNaturalResources.Add(siteId);
        if (!changed) return;

        string siteName = NameOfSite(world, siteId);
        if (!cmd.Allowed)
            UnassignHoldersOnBlockedResource(world, town, key, siteId);

        TownOf(key).Tell(world.GameHours, cmd.Allowed
            ? $"{ActorPrefix(world, cmd)}allowed Fiefdom mining at {siteName}"
            : $"{ActorPrefix(world, cmd)}ignored natural resource vein {siteName}");
        Log($"{town.Name}: natural resource {siteId} ({siteName}) {(cmd.Allowed ? "allowed" : "ignored")}");
        InvalidatePosts();
        _dirty = true;
    }

    void ApplySetInsideWallsMiningOnly(World world, SetInsideWallsMiningOnly cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || IsCityProperty(town) || !IsFiefdom(world, town) || KeyOf(town) is not { } key)
            return;
        var state = TownOf(key);
        if (state.InsideWallsMiningOnly == cmd.InsideOnly) return;
        state.InsideWallsMiningOnly = cmd.InsideOnly;
        if (cmd.InsideOnly)
        {
            foreach (var (site, _) in AllTownNaturalVeins(world, town))
                if (IsOutsideTownWalls(world, town, site.Position))
                    UnassignHoldersOnBlockedResource(world, town, key, site.Id);
        }
        state.Tell(world.GameHours, cmd.InsideOnly
            ? $"{ActorPrefix(world, cmd)}mining restricted to resource veins inside the town walls"
            : $"{ActorPrefix(world, cmd)}mining allowed at all resource veins in town reach");
        Log($"{town.Name}: inside-walls mining only {(cmd.InsideOnly ? "ON" : "OFF")}");
        InvalidatePosts();
        _dirty = true;
    }

    void UnassignHoldersOnBlockedResource(World world, PlayerTown town, string townKey, string siteId)
    {
        var displaced = new List<(ulong Id, string? Line, string? OldUniform)>();
        foreach (var (hid, holder) in _holders)
        {
            if (holder.Town != townKey || !string.Equals(holder.Site, siteId, StringComparison.Ordinal)) continue;
            displaced.Add((hid, LineOf(world, holder), JobUniformKeyOf(world, hid)));
        }
        InvalidatePosts();
        foreach (var (hid, line, oldUniform) in displaced)
        {
            RemoveHolder(hid);
            DropGiven(world, hid);
            if (string.IsNullOrEmpty(line) || !AddToLine(world, town, townKey, line, hid, tell: false, skipWageCheck: true))
            {
                if (oldUniform is not null) HandInCurrentJobUniform(world, hid, oldUniform);
                if (_residents.TryGetValue(hid, out var r))
                    TownOf(townKey).Tell(world.GameHours, $"{r.Name} stopped mining an ignored resource vein");
            }
        }
    }

    #endregion
}
