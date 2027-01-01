# Changelog

## 0.1.0

- Initial release.
- Runs once during late startup data phase to dynamically unify stock Kenshi Food Stores, modded general food stores (5 or more regular food items, no animal-only food, at least half regular food), and Animal Feeders (stock and modded) across every loaded food mod.
- Protects single-item ingredient barrels, ingredient-only foods, small 2-to-4-item specialty containers, drinks, and raw/animal food items from leaking into general human Food Stores.
- Deterministic and language-independent across single-player and multiplayer (Shared Co-op and Free Clans) with zero custom save data and zero runtime overhead.
- Includes read-only `unifiedfood` console command to inspect which containers were unified.
