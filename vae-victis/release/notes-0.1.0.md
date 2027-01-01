**Overhauls world-state town takeovers so cities change hands with real survivors, refugees, captives, fallen defenders, and preserved player houses instead of wiping populations.**

### What is included
- Evaluates qualifying town overrides across both the original town list and the current version list, breaks ties deterministically, and prevents version loops until watched world states change.
- Reads faction racial attitudes, robotic-limb hostility, accepted races, slavery stance, and alliances once at startup from your loaded data so overhaul and faction mods work without manual compatibility patches.
- Assigns every former resident of a visited town a real outcome: staying under the new owner, remaining as neutral third-party guests, retreating to the nearest friendly regular settlement ahead of slave mines or prisons, being caged with named characters prioritized first, being enslaved at a friendly slave camp, falling in defense of the town with bodies waiting on your first visit, or slipping away as wanderers so no named person ever vanishes.
- Preserves player-owned houses and stored contents across all clans, leaves player outposts and towns claimed or held by other code mods alone, and fills only empty standing non-player homes with the new owner's residents on first visit.
- Keeps squad animals with their squadmates, leaves pre-existing caged prisoners untouched, reconciles pending captives if a town changes hands again before your first visit, and keeps day-one unvisited startup overrides quiet in world news.
- Safely adopts existing saves by settling already-changed towns on first load so only future world-state changes are handled.
- Exposes server-wide toggles and tuning sliders under Settings -> Mods -> Vae Victis, a console inspection command, and full modder customization through vae-victis.json rule files and C# hooks.

Needs [MeitouClient](https://meitou.kenshi.wiki) 0.62.0 or newer (verified on 0.62.0 in single-player, Cooperative multiplayer, Free Clans multiplayer, and alongside Reactive World and Universal Wasteland Expansion together).

Install: subscribe on the Steam Workshop, or unzip the `VaeVictis` folder into the Kenshi `mods` folder and enable it in the mod list.

Report problems on the [GitHub issues page](https://github.com/teppuM/Kenshi-Mods-by-Jame/issues) or in the Meitou Discord.
