using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Modding;

namespace AgeOfIndustry;

/// <summary>
/// Enforces real shoreline placement for Age of Industry's water-edge stations (Fishing Net, Fishing Rod Stand, Shellfish Trap):
/// must sit outdoors at real water's edge, neither high on dry ground, sunk in deep water, nor in acidic water biomes.
/// </summary>
static class WaterPlacement
{
    const string ModFile = "-AgeOfIndustry.mod";
    const string FishingNet = "14" + ModFile;
    const string FishingRodStand = "16" + ModFile;
    const string ShellfishTrap = "21" + ModFile;

    static readonly HashSet<string> WaterBuildings = new(StringComparer.Ordinal)
    {
        FishingNet,
        FishingRodStand,
        ShellfishTrap,
    };

    /// <summary>Ground strictly below this height counts as submerged in water (WorldWater.Height is 100).</summary>
    const float SubmergedThreshold = WorldWater.Height - 0.5f;

    /// <summary>Deepest ground height allowed at the station center (keeps workers from swimming while tending the shore end).</summary>
    const float MaxCenterDepthY = WorldWater.Height - 10.0f;

    /// <summary>Highest ground height allowed at the station center (prevents placing on high cliffs overhanging water).</summary>
    const float MaxBankHeightY = WorldWater.Height + 12.0f;

    /// <summary>At least one nearby sample must be at or above this height so the station stands near walkable shore or shallows.</summary>
    const float WalkableShoreY = WorldWater.Height - 8.0f;

    const float RingRadius = 26.0f;
    const float ReachRadius = 32.0f;

    static readonly (float Cos, float Sin)[] RingDirs =
    [
        (1f, 0f), (0.70710678f, 0.70710678f), (0f, 1f), (-0.70710678f, 0.70710678f),
        (-1f, 0f), (-0.70710678f, -0.70710678f), (0f, -1f), (0.70710678f, -0.70710678f),
    ];

    public static PlacementRule Rule(ModContext context) => new()
    {
        Waive = static (ask, failure) =>
            failure == PlacementFailure.InvalidGround && WaterBuildings.Contains(ask.Building.Id),
        Refuse = ask => Check(context, ask),
    };

    static string? Check(ModContext context, PlacementAsk ask)
    {
        if (!WaterBuildings.Contains(ask.Building.Id)) return null;

        if (ask.Parent is not null || ask.Carrier is not null)
            return context.Tr("Must be placed outdoors at the water's edge.");

        float cx = ask.Position.X;
        float cz = ask.Position.Z;
        if (!float.IsFinite(cx) || !float.IsFinite(cz) || !float.IsFinite(ask.Position.Y))
            return null;

        if (IsAcidicWater(context, cx, cz))
            return context.Tr("Nothing lives in acidic water.");

        if (!TryHeightAt(context, cx, cz, out float centerY))
            return null;

        float minY = centerY;
        float minX = cx;
        float minZ = cz;
        float maxY = centerY;

        foreach (var (dx, dz) in RingDirs)
        {
            float sx = cx + dx * RingRadius;
            float sz = cz + dz * RingRadius;
            if (!TryHeightAt(context, sx, sz, out float y)) continue;
            if (y < minY) { minY = y; minX = sx; minZ = sz; }
            if (y > maxY) maxY = y;
        }

        // Also sample along the building's forward/backward facing axis so rods and traps reaching out from a bank find water cleanly.
        if (float.IsFinite(ask.Yaw))
        {
            float sin = MathF.Sin(ask.Yaw);
            float cos = MathF.Cos(ask.Yaw);
            foreach (float sign in (ReadOnlySpan<float>)[1f, -1f])
            {
                float sx = cx + sin * ReachRadius * sign;
                float sz = cz + cos * ReachRadius * sign;
                if (!TryHeightAt(context, sx, sz, out float y)) continue;
                if (y < minY) { minY = y; minX = sx; minZ = sz; }
                if (y > maxY) maxY = y;
            }
        }

        if (minY >= SubmergedThreshold)
            return context.Tr("Must be placed at the edge of water.");

        if (IsAcidicWater(context, minX, minZ))
            return context.Tr("Nothing lives in acidic water.");

        if (centerY < MaxCenterDepthY || maxY < WalkableShoreY)
            return context.Tr("Water is too deep here; place near the shore.");

        if (MathF.Max(centerY, ask.Position.Y) > MaxBankHeightY)
            return context.Tr("Too high above the water; place near the shoreline.");

        return null;
    }

    static bool TryHeightAt(ModContext context, float x, float z, out float height)
    {
        height = float.NaN;
        if (!float.IsFinite(x) || !float.IsFinite(z)) return false;
        try
        {
            float y = context.Terrain.HeightAt(x, z);
            if (!float.IsFinite(y)) return false;
            height = y;
            return true;
        }
        catch
        {
            return false;
        }
    }

    static bool IsAcidicWater(ModContext context, float x, float z)
    {
        if (context.Population?.BiomeGroupAt(new Vector2(x, z)) is not { } groupId) return false;
        return context.Data.Find(groupId)?.GetFloat("acidic water") > 0f;
    }
}
