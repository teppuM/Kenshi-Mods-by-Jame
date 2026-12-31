# Changelog

## 0.6.0

- Added optional integration with The Wasteland Remembers (zero hard dependency; adds no extra controls when it is not installed).
- Added a per-character **Auto: best earned title** checkbox (off by default) that displays a character's highest-ranked earned title from The Wasteland Remembers as their suffix and updates live as new titles are earned.
- Added a **Default on for all** setting (mirrored in the editor and Settings -> Mods, host-controlled in multiplayer) so untitled characters can default to their best earned title while still allowing per-character opt-out.
- Added a clickable **Earned titles** bar in the editor listing each character's unlocked titles from The Wasteland Remembers sorted best-first; clicking any title fills the Suffix box directly so it can be paired with a custom prefix or kept independently.
- Replicated earned titles, automatic flags, and the host default setting across Co-op and Free Clans multiplayer (paused and running) while keeping Save Format 1 backward-compatible.
- Updated Russian, French, Spanish, and Simplified Chinese translations.

## 0.5.1

- Retained character titles across Save Import for surviving characters and cleared rules for characters no longer in the imported world.
- Handled importing saves without a saved title file cleanly with no errors.
