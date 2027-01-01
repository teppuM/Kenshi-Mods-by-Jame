# Changelog

## 0.1.0

- Added off-screen world-state town takeover handling that preserves residents, player-owned houses and contents, neutral third-party factions, and town animals instead of erasing populations when a town changes hands.
- Added deterministic version selection across both the original town override list and the active version override list to end mod cut-offs, reverse-order ties, and town version loops.
- Added startup data scanning for faction racial attitudes, robotic-limb hostility, accepted races, slavery stance, and alliances with zero hardcoded factions or races.
- Added resident fate planning with garrison casualties, first-visit fallen bodies within a configurable day window and body cap, named-first caging, slave-camp transfers, and regular-settlement-first refuge routing ahead of slave camps and prisons.
- Added second-takeover reconciliation before first visit so recaptured towns free pending captives of the liberating side and anti-slavery takeovers free pending slaves.
- Added compatibility guards leaving player towns, towns held or claimed by other code mods, towns with unknown removed-mod replacements, pre-existing caged prisoners, and servers running with no-takeovers untouched.
- Added safe mid-game existing-save adoption with saved settled states and world-state answer hashes across reloads, plus quiet handling for day-one unvisited startup overrides.
- Added server-wide Settings toggles and sliders, the `vaevictis` console inspection command, and modder customization via `vae-victis.json` and `VaeVictisApi`.
