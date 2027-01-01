# Vae Victis - World State Overhaul

<img src="art/vae-victis-preview.png" alt="Vae Victis - World State Overhaul" width="320">

A [MeitouClient](https://meitou.kenshi.wiki) code mod that overhauls how world-state town takeovers happen so towns change hands without erasing their residents, breaking player-owned houses, or stalling in mod override loops. Original Kenshi ignores it.

Bug reports and feedback are welcome on the [MeitouClient Discord](https://discord.gg/DVAHH2n9DR) or as an [issue on GitHub](https://github.com/teppuM/Kenshi-Mods-by-Jame/issues), with what happened, your MeitouClient version, and your `log.txt`.

## What it does

In stock Kenshi, when a world state changes a town, the entire town record is swapped out and the previous residents vanish while a fresh population spawns from scratch. Mods that add overrides to the same towns can also cut each other off, break ties in reverse load order, or bounce a town back and forth in a loop.

Vae Victis keeps mod authors in charge of who gets a town and handles how the takeover unfolds while the town is off-screen:

- Evaluates qualifying versions across both the original town list and the current version list, breaks ties deterministically, and prevents version loops until a watched world state actually changes.
- Reads faction racial attitudes, accepted races, slavery stance, and alliances once at startup directly from your loaded game data with nothing hardcoded, so overhaul and faction mods work without manual compatibility patches.
- Decides a concrete fate for every living resident of a visited town: staying under the new owner, remaining as neutral third-party guests (such as Shinobi Thieves, mercenaries, and bar drifters), retreating to the nearest friendly regular settlement ahead of slave camps or prisons, being imprisoned in town cages (named characters prioritized first), being sent to a friendly slave camp, falling in defense of the town with bodies waiting on your first visit, or slipping away as wanderers so no named character ever disappears without a fate.
- Preserves player-owned houses and stored contents across all clans, leaves player outposts and towns claimed or held by other code mods untouched, and fills only empty standing non-player homes with the conquering faction's new residents on first visit.
- Keeps animals belonging to town squads with their squadmates and excludes pre-existing caged prisoners, town slaves, and wild squads from resident handovers.

## Settings and inspection

All settings appear under Settings -> Mods -> Vae Victis and are server-wide in multiplayer so the host controls them for every connected player:

- Enable world state overhaul, resolve ties and loops, update buildings on takeover, populate empty homes, and show takeover news toggles.
- Configurable enemy fighter casualty percent (default 35), maximum corpses placed on first visit (default 12), corpse aftermath window in in-game days (default 3), and maximum refugee squads per refuge town (default 8).
- Console inspection command `vaevictis <status|history|pending|hatred [faction]|check [town]|reply>` (manual `check` is restricted to the host or administrators on multiplayer servers).

## Compatibility, saves, and modder rules

- Requires MeitouClient 0.62.0 or newer.
- Works across single-player, Cooperative multiplayer, and Free Clans multiplayer, and has been verified alongside Reactive World and Universal Wasteland Expansion together without a compatibility patch.
- Safe to add to an existing save: already-changed towns are marked settled on first load so only future world-state changes are handled. Safe to remove later as well (towns keep their current version and the game resumes standard world-state checks).
- Data mods and code mods can customize fates, preferred refuges, version choices, and numeric tuning (`maxCorpses`, `fighterCasualtyPercent`, `corpseWindowDays`, `maxRefugeSquads`) per faction, town, version, or person via `vae-victis.json` or `VaeVictisApi`. See [docs/API.md](docs/API.md).

## Install

1. Download the zip from the [Releases](https://github.com/teppuM/Kenshi-Mods-by-Jame/releases) page and unzip it into Kenshi's `mods` folder, so that you have `Kenshi\mods\VaeVictis\VaeVictis.dll`, `VaeVictis.mod`, and `meitou.json`.
2. Enable `VaeVictis` in the MeitouClient launcher mod list.

Or subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3868329381) and enable it the same way.

## Building

`src/VaeVictis.csproj` builds with the .NET 11 SDK against an official MeitouClient 0.62.0 release folder: `dotnet build -c Release -p:MeitouBin=<release folder>/`.

## License

Public domain under [The Unlicense](LICENSE).
