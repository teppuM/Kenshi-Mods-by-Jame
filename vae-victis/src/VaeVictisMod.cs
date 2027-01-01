using System.Globalization;
using Meitou.Data;
using Meitou.Modding;
using Meitou.Simulation;

namespace VaeVictis;

/// <summary>
/// Entry point for Vae Victis - World State Overhaul.
/// Scans loaded faction dialogue attitudes once at startup, loads any active mods' vae-victis.json rule files in load order,
/// registers the deterministic takeover system, settings, networked command codec, and inspection console command.
/// </summary>
public sealed class VaeVictisMod : IMod, IModDependents
{
    public const string ModId = "vae_victis";
    public const string Version = "0.1.0";

    static volatile string s_lastReply = "(no command run yet)";

    public void Initialize(ModContext context)
    {
        var settings = new VaeVictisSettings();
        context.AddSettings(settings);

        VaeVictisApi.ClearFileLayers();
        int ruleFiles = LoadActiveRuleFiles(context);

        var scanner = DialogueHatredScanner.Build(context.Population);
        int hatredFactions = scanner.Profiles.Values.Count(p =>
            p.KillRaces.Count > 0 || p.CaptureRaces.Count > 0 || p.RobotLimbsAttitude != SightAttitude.None);

        context.AddSystem(ModId, ctx => new VaeVictisSystem(ctx.Data, settings, scanner, context.Log), SystemAnchor.End);
        context.RegisterCommand("vv_cmd", new VaeVictisCommandCodec(), AllowCommand);

        context.AddConsoleCommand(
            "vaevictis",
            "vaevictis <status|history|pending|hatred [faction]|check [town]|reply>",
            "Inspect Vae Victis town holds, faction hatred profiles, pending aftermath, and changeover history.",
            HandleCommand);

        context.Log(string.Create(CultureInfo.InvariantCulture,
            $"Vae Victis {Version} loaded: {scanner.Profiles.Count} factions ({hatredFactions} with racial sight attitudes), {ruleFiles} rule file(s)."));
    }

    public void DependentFailed(string modId) => VaeVictisApi.UnregisterAll(modId);

    internal static void PublishCommandReply(string text) => s_lastReply = text;

    internal static bool AllowCommand(World world, VaeVictisCommand cmd)
    {
        if (cmd.Args.Length > 16) return false;
        return cmd.Verb switch
        {
            "status" or "history" or "pending" or "hatred" => true,
            "check" => world.Settings.Server is null
                || (world.Players.SeatOf(cmd) is { } seat && (seat.Id == 0 || seat.SeesClockVoters)),
            _ => false,
        };
    }

    static string HandleCommand(ConsoleCommandContext cmd)
    {
        if (cmd.Arguments.Count == 0)
            return "Usage: vaevictis <status|history|pending|hatred [faction]|check [town]|reply>";

        string verb = cmd.Arguments[0].Trim().ToLowerInvariant();
        if (verb == "reply") return s_lastReply;

        string[] args = cmd.Arguments.Skip(1).ToArray();
        cmd.Enqueue(new VaeVictisCommand(verb, args) { Tick = cmd.Tick + 1 });
        return $"Queued vaevictis {verb} for tick {cmd.Tick + 1}.";
    }

    /// <summary>
    /// Discovers and loads <c>vae-victis.json</c> files from every active mod in <see cref="GameDatabase.Files"/> load order
    /// (local <c>mods/</c> takes precedence over Workshop).
    /// </summary>
    static int LoadActiveRuleFiles(ModContext context)
    {
        var searchRoots = new List<string>();
        string? localMods = null;
        string? workshop = null;
        if (context.KenshiDataDir is { Length: > 0 } dataDir)
        {
            string? kenshiRoot = Directory.GetParent(dataDir)?.FullName;
            if (kenshiRoot is not null)
            {
                string candMods = Path.Combine(kenshiRoot, "mods");
                if (Directory.Exists(candMods)) localMods = Path.GetFullPath(candMods);

                string? steamApps = Directory.GetParent(Directory.GetParent(kenshiRoot)?.FullName ?? "")?.FullName;
                if (steamApps is not null)
                {
                    string candWorkshop = Path.Combine(steamApps, "workshop", "content", "233860");
                    if (Directory.Exists(candWorkshop)) workshop = Path.GetFullPath(candWorkshop);
                }
            }
        }

        // Order: non-Workshop sibling root (e.g. custom local mods dir) -> Kenshi/mods -> Steam Workshop last so local overrides always win.
        if (Directory.GetParent(context.Folder)?.FullName is { } sibling && Directory.Exists(sibling))
        {
            string fullSibling = Path.GetFullPath(sibling);
            if (workshop is null || !string.Equals(fullSibling, workshop, StringComparison.OrdinalIgnoreCase))
                searchRoots.Add(fullSibling);
        }

        if (localMods is not null && !searchRoots.Any(r => string.Equals(r, localMods, StringComparison.OrdinalIgnoreCase)))
            searchRoots.Add(localMods);
        if (workshop is not null && !searchRoots.Any(r => string.Equals(r, workshop, StringComparison.OrdinalIgnoreCase)))
            searchRoots.Add(workshop);

        // Index folders in deterministic order without overwriting earlier roots so local mods/ always wins over Workshop.
        // Only active mods present in context.Data.Files (mods.cfg load order) are loaded; code mods without a .mod file
        // register via VaeVictisApi.RegisterRules so inactive folders on disk can never cause multiplayer rule drift.
        var byStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in searchRoots)
        {
            try
            {
                var dirs = Directory.GetDirectories(root);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                foreach (string dir in dirs)
                {
                    string ruleFile = Path.Combine(dir, "vae-victis.json");
                    if (!File.Exists(ruleFile)) continue;

                    string folderName = Path.GetFileName(dir);
                    byStem.TryAdd(folderName, ruleFile);
                    var modFiles = Directory.GetFiles(dir, "*.mod");
                    Array.Sort(modFiles, StringComparer.OrdinalIgnoreCase);
                    foreach (string modFile in modFiles)
                        byStem.TryAdd(Path.GetFileNameWithoutExtension(modFile), ruleFile);
                }
            }
            catch
            {
                // Ignore unreadable directories.
            }
        }

        int loaded = 0;
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = context.Data.Files;
        for (int i = 0; i < files.Count; i++)
        {
            string f = files[i];
            string stem = f.EndsWith(".mod", StringComparison.OrdinalIgnoreCase) ? f[..^4] : f;
            if (!byStem.TryGetValue(stem, out string? rulePath) || !loadedPaths.Add(rulePath)) continue;

            try
            {
                if (VaeVictisApi.LoadRuleFile(stem, rulePath, i))
                {
                    loaded++;
                    context.Log($"Vae Victis: loaded rules from {stem} ({rulePath}).");
                }
            }
            catch (Exception ex)
            {
                context.LogError($"Vae Victis: failed to read {rulePath}: {ex.Message}");
            }
        }

        return loaded;
    }
}
