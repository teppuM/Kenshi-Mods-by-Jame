# Unified Food Storage

<img src="art/unified-food-storage-icon.jpg" alt="Unified Food Storage" width="320">

A lightweight [MeitouClient](https://meitou.kenshi.wiki) code mod that dynamically unifies general food storage containers and animal feeders across all loaded food mods. Original Kenshi ignores it.

Bug reports and feedback are welcome on the [MeitouClient Discord](https://discord.gg/DVAHH2n9DR) or as an [issue on GitHub](https://github.com/teppuM/Kenshi-Mods-by-Jame/issues), with what happened, your MeitouClient version, and your `log.txt`.

## What it does

In Kenshi, storage containers list every allowed food item individually instead of accepting a general food category. Because of that, food mods often add separate food stores that reject meals from stock Kenshi or from other food mods.

Unified Food Storage runs once during late startup data loading (after every data mod and code mod finishes loading) and dynamically adds every qualifying regular food item across your load order to:

- The stock Kenshi Food Store.
- Any modded general food store (storage containers holding at least 5 regular food items, with no animal-only food and at least half of their allowlist being regular food).
- Animal Feeders (stock Kenshi and modded feeders), while keeping raw meat, foul meat, and animal feed out of human Food Stores.

## What it leaves untouched

- Single-item ingredient barrels (such as Bread Basket, Storage: Cactus, Storage: Greenfruit, Dried Cactus Storage, Storage: Devilfruit, and alcohol or oil barrels) stay untouched.
- Edible items that belong only to a dedicated single-item ingredient barrel (like Bread or raw crops made edible by a food mod) stay out of general Food Stores unless a general food store already lists them.
- Small 2-to-4-item specialty containers (such as Juice Barrels, Fish Baskets, and specialty fridges) stay specialized, while their meals are also accepted by general Food Stores.
- Items with 1 or less nutrition, raw or restricted animal food, drinks, and non-edible cooking ingredients are never added to human Food Stores.

## Compatibility and multiplayer

- Works with MeitouClient 0.27.0 and later.
- Zero runtime overhead, zero engine patching, and zero custom save data (safe to add or remove from any save at any time).
- Fully language-independent and deterministic across machines, so multiplayer servers and clients match automatically in Shared Co-op and Free Clans when enabled.
- Includes a read-only `unifiedfood` console command to inspect which containers were unified.

## Install

1. Download the zip from the [Releases](https://github.com/teppuM/Kenshi-Mods-by-Jame/releases) page and unzip it into Kenshi's `mods` folder, so that you have `Kenshi\mods\UnifiedFoodStorage\UnifiedFoodStorage.dll`, `UnifiedFoodStorage.mod`, and `meitou.json`.
2. Enable it in the MeitouClient launcher's mod list.

Or subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3868145307) and enable it the same way.

## Building

`src/UnifiedFoodStorage.csproj` builds with the .NET 11 SDK against an official MeitouClient release folder: `dotnet build -c Release -p:MeitouBin=<release folder>/`.

## License

Public domain under [The Unlicense](LICENSE).
