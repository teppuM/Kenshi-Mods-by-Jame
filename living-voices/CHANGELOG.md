# Changelog

All notable changes to Living Voices are documented in this file.

## [Unreleased]

### Added
- Italian, Brazilian Portuguese, Japanese, Korean, and Ukrainian translations across all 649 interface strings and all 20,178 spoken lines, matched to stock Kenshi's names in each language (Meitou's Ukrainian names; English names for Italian, which Kenshi does not translate).
- Italian (`della`, `agli`, `dall'`...) and Portuguese (`da`, `nos`, `à`, `pelos`...) article contractions after prepositions for faction names, a Japanese vocative comma (`、`), and Korean particles written in both forms (`을(를)`, `이(가)`, `(으)로`...) fitted to the last syllable of the filled name (`KoreanParticles`).

## [0.10.9] - 2026-12-31

### Added
- Mod API support (`LivingVoicesApi.AllowBonds` and `LivingVoicesApi.DisallowBonds`, `ApiVersion = 4`) letting companion mods explicitly open or close chosen unnamed non-player characters for Living Voices social bonds and memories (up to 256 per world, persisted in save format 12 and replicated in multiplayer snapshot format 7 while staying hidden from relationship pickers until a bond forms).
- Claim Ruins town name resolution in `ChronicleBridge` so reclaimed towns show their proper town name in memories and chronicles.

## [0.10.8] - 2026-12-30

### Added
- Structured exchange frames across multi-turn conversations so Turn 0, Turn 1 replies, and Turn 2 bystander interjections track who spoke, who they addressed, whether the target is wounded, tired, or hungry, what the conversation is about, and how a third bystander feels about both speakers (skipping Turn 2 cleanly when nothing fits, when Turn 1 is silent, or when Turn 1 asks a question).
- New Pack 21 (`21-exchange-frames-and-interjections.json`, 515 lines across 122 pools) plus 20 expanded reply lines in Pack 13 (`20,178` spoken lines across `2,166` pools in `80` packs), adding dedicated direct replies for wounded, weary, and hungry teammates, romance after-battle and bandaging exchanges, spouse replies, and opinion-aware third-party interjections, translated across Russian, French, Spanish, Simplified Chinese, and German.
- Pack-driven listener checks for human species (`listenerHuman`), robotic prosthetics (`listenerProsthetic`), and sex (`listenerFemale`) across casual talk, bandaging, crime, downed-ally calls, and combat taunts, used by Holy Lord Phoenix, High Inquisitor Seta, High Inquisitor Valtena, and Holy Nation culture lines so Skeletons, people wearing prosthetic limbs, Shek, Hivers, modded non-humans, and women are excluded from warm Okranite blessings and "brother" lines while keeping cold or revulsed fallbacks in every pool.

### Changed
- Completed a full line-by-line dialogue critic sweep across all 78 English dialogue packs (all 21 core packs plus all 57 unique recruits, faction leaders, and bosses), improving conversational continuity, fixing Kenshi lore, biology, and weapon slips (including Grey as a Hive Prince, Esata's Fragment Axe, King Shager's duel, Savant's human biology, Elder's two-faced tone, and headquarters neighbors no longer talking about each other in the third person to their faces), tightening indoor, weather, town, and crime gates, and cutting worst-case reply repetition nearly in half.

### Fixed
- Fixed inverted `kin.parent`/`kin.child` and `kin.mentor`/`kin.apprentice` conversation pools in Packs 17 and 19 so parents, children, mentors, and apprentices speak from the right side of the relationship.
- Rewrote `leader.from_sub.clipped` replies in Packs 17 and 18 from out-of-place patrol reports into clipped deferential responses.
- Stopped active romantic partners and spouses of a Leader from being pushed into subordinate troop lines when squadmates are nearby, and stopped generic friend lines from crowding out romantic exchanges.

## [0.10.7] - 2026-12-29

### Added
- Pack-driven silent faction exclusions (`silentFactions`) so feral and malfunctioning factions (Cannibals, Shrieking Bandits including modded Shrieking factions, Fogmen, Fishmen, Broken Ones, Skin Bandits, Old Machines, and ancient Skeleton variants) stay quiet in Living Voices and keep strictly to their stock or modded dialogue, while automatically silencing previously profiled feral characters on save load.

### Fixed
- Stopped squadmates from starting friendly bandaging conversations with downed or self-bandaging enemies during and right after fights, requiring exact medic-to-patient matching, out-of-combat status, non-playing-dead speakers, bidirectional hostility checks, and allied-only bandaging bystanders.
- Stopped civilized crime lectures from firing during active fights, against bandits, enemies, or silenced factions, or on violent crimes outside settled towns while preserving normal town crime reactions.

## [0.10.6] - 2026-12-29

### Added
- Complete German (Deutsch) translation across all 649 interface strings and all 19,643 spoken lines, matched to stock Kenshi's German names with automatic German dative preposition contractions (`vom`, `beim`, `zum`, `zur`, `im`, `am`).
- Personal grudge memories for being locked in a cage (`Locked me in a cage`) and being turned in for a bounty (`Turned me in for a bounty`), with 24 new spoken lines across all supported languages and deduplication across direct faction-cage turn-ins and police-desk hand-overs.
- Direct extended-to-immediate family promotion (`Change tie...`) on the `Family & Kin` tab so living step-parents, step-children, step-siblings, and in-laws can be promoted to immediate family without breaking existing marriages.

### Fixed
- Stopped enemies, captors, slavers, recent attackers, and characters holding a captivity grudge from earning healing gratitude when patching up a defeated bounty or prisoner, while allowing genuine healing of named neutral and allied characters to earn gratitude that is revoked if later caged or turned in.

## [0.10.5] - 2026-12-28

### Changed
- Narrowed double high-pride ego friction from 45 Pride to genuinely arrogant, non-warm pairs (65 Pride or higher on both, with at least one below 20 Warmth and neither holding Well-liked, Peacemaker, Forgiving, or Deferential).
- Separated mild personality rubs from deep incompatibilities so mild rubs stop draining Warmth on neutral, cautious, rescuing, traveling, or proven-bond interactions.

### Fixed
- Fixed two characters sharing the exact same trait (such as two Loyal or two Stalwart squadmates) being flagged as clashing with each other.
- Stopped passive clash friction from draining Warmth on reassuring lines or while grieving a fallen companion, prevented empty zero bonds on reassuring lines, aligned grumbling self-friction to the speaker's clash direction, and made organic romance clash checks symmetric.

## [0.10.4] - 2026-12-27

### Changed
- Rewrote all 79 English dialogue packs (19,619 lines across all 12 speaking voices, 38 traits, 25 concept lexicons, and 57 unique characters) to match stock Kenshi's dry, grounded working-drifter voice.
- Retired earned nicknames and buddy/family pet-name suffixes (`pal`, `old friend`, `chief`, `bro`, `sis`, `kid`, `mentor`, `dear`, `love`), automatically clearing old nicknames on save load and removing the `calls "..."` badge from the Bonds tab.
- Stopped characters from overusing each other's names on responses and trimmed opener name usage so names appear sparingly.

### Fixed
- Tightened multi-turn conversation routing, separating squadmate familiarity from town faction standing, ending one-line stranger brush-offs cleanly, protecting stranger privacy on introductions, keeping medics, culprits, and bystanders in their proper roles, preserving one mourned person across grief replies, and fixing robotic biology leaks and canonical unique preset rank pins.

## [0.10.3] - 2026-12-26

### Added
- Save-import preservation for surviving characters' personalities, traits, ranks, family trees, bonds, shared memories, and romance settings in single-player and multiplayer (including offline clans on dedicated servers).
- Generation bridging across missing non-player parents on import, parting memories for up to three lost close companions, dimmed retention of fallen kin and fallen bonds, and faction-name remapping for personal blood vendettas.

### Fixed
- Reset stale speech cooldowns and temporary moods on save import or fresh world clock starts so characters resume speaking right away.

## [0.10.2] - 2026-12-25

### Added
- `Squadmates only` and `Hide the fallen` filters on the `Bonds` tab.
- `lv perf` console command for measuring the mod's simulation step timing.

### Fixed
- Eliminated periodic long-game stutters by indexing family and romance lookups (reducing window data rebuild time at 600 characters from 609 milliseconds to under 5 milliseconds on a low-end laptop).
- Automatically moved revived characters (via F10 Resuscitate, console `resuscitate`, or other mods) out of `Fallen & Remembered Kin`.

## [0.10.1] - 2026-12-24

### Fixed
- Fixed a 64-bit character identifier collision that blocked family links with `"Pick two distinct characters"` in roughly half of saves by tracking unseen virtual ancestors explicitly in save format 11.
- Fixed dedicated and hosted multiplayer servers where the host joins on seat 1 or higher, restored Co-op shared-faction relationship editing, strictly isolated rival human clans in Clans mode, enabled instant paused relationship edits, drew the Living Voices window in front of Fiefdom's town window, and wrapped the host `Romance` header button on narrow screens.

## [0.10.0] - 2026-12-24

### Added
- Bidirectional family trees and found family (`Family & Kin` tab), pack-driven species kinship rules, procedural non-unique squad and Fiefdom settler families, personal Blood Vendettas, and memories of fallen kin and departed comrades.
- Natural and manually configurable personal standings (Friends, Close Friends, Trusted Comrades, Friendly Rivals, Bitter Rivals, Disliked, and Bitter Enemies) that coexist with family and marriage ties.
- Opt-in Romance (`Off` by default, plus `Player-nudged only` and `Organic & player-nudged`), Sovereign `Leader` rank above `Commander`, a draggable non-modal two-column inspector window with Fiefdom household integration, and 1,894 new spoken lines across packs `17` through `20` translated into five languages.
