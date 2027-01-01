using Meitou.Modding;

namespace VaeVictis;

/// <summary>
/// Configurable gameplay and display settings for Vae Victis - World State Overhaul.
/// </summary>
public sealed class VaeVictisSettings
{
    [Setting("Enable world state overhaul", Hint = "Hold towns and manage takeovers with preserved residents, refuges, captives, and aftermath.", Server = true)]
    public bool Enabled { get; set; } = true;

    [Setting("Resolve ties and loops", Hint = "Evaluate both the original town's and current version's override lists and prevent version loops.", Server = true)]
    public bool ResolveTiesAndLoops { get; set; } = true;

    [Setting("Update buildings on takeover", Hint = "Apply building swaps and ruin states on non-player buildings during a kept takeover.", Server = true)]
    public bool UpdateBuildings { get; set; } = true;

    [Setting("Populate empty homes", Hint = "Move the new version's residents into standing non-player homes left empty after a takeover.", Server = true)]
    public bool PopulateEmptyHomes { get; set; } = true;

    [Setting("Enemy fighter casualty percent", Hint = "Share of enemy fighters who fall during a takeover instead of fleeing to a refuge.", Min = 0, Max = 100, Step = 5, Server = true)]
    public int FighterCasualtyPercent { get; set; } = 35;

    [Setting("Max corpses placed on first visit", Hint = "Maximum fallen bodies placed when the player visits a newly taken town.", Min = 0, Max = 40, Step = 1, Server = true)]
    public int MaxCorpsesOnVisit { get; set; } = 12;

    [Setting("Corpse aftermath window (days)", Hint = "In-game days after a takeover during which fallen bodies are still placed on first visit.", Min = 0, Max = 14, Step = 1, Server = true)]
    public int CorpseWindowDays { get; set; } = 3;

    [Setting("Max refugee squads per refuge town", Hint = "Cap on guest refugee squads sent to any single town before spilling over to the next refuge.", Min = 1, Max = 30, Step = 1, Server = true)]
    public int MaxRefugeSquadsPerTown { get; set; } = 8;

    [Setting("Show takeover news", Hint = "Post a short world-news line when a town changes hands.", Server = true)]
    public bool ShowTakeoverNews { get; set; } = true;
}
