# WoW Forever — Post-Raid Consume & Hygiene Auditor

A lightweight, zero-dependency Windows GUI app (`WowForeverRaidAudit.exe`) for **World of Warcraft: Forever** that parses Advanced Combat Logs (`WoWCombatLog-*.txt`) and live `Auctionator.lua` prices to audit post-raid consumable spend, enchants, gear/trinket hygiene, and flex/offspec swaps.

## Features
- **Live Background Watcher & In-Game WoW AddOn (`ForeverRaidAudit`):** Toggle **`Live Watch: ON`** (and minimize to the system tray) during raid. The app watches your active `WoWCombatLog-*.txt` with live-safe file sharing, parses every pull automatically, and writes `Interface\AddOns\ForeverRaidAudit\LiveData.lua` so typing **`/reload`** in WoW immediately updates your in-game `/fra` dashboard (Spend + Hygiene tabs, hover tooltips with full consumes & flags, Shift-Click chat summary, Raid/Officer chat post, and optional auto `/combatlog` in raids).
- **Tab 1 — Consume Spend Audit:** Tracks Flasks (including WoW Forever Natural Flasks), Elixirs, Jujus (priced 1:1 via Winterspring E'kos), Combat & Mana Potions (including all 4 Frenzy Potion tiers), Thistle Tea, Dark/Demonic Runes, Winterfall Firewater, Wizard/Mana Oils, Sharpening Stones & Weightstones (cast + weapon temp-enchant detection), Sappers/Dynamite, and Hunter Ammo.
- **Tab 2 — Raid Hygiene & Behavior Audit:** Flags missing core enchants (role-aware: Cloak required for Tanks/Melee/Hunters, optional for P1 Casters/Healers), missing Head/Leg Arcanums, accidental/non-raid gear & trinkets, unflasked pulls, potion counts, and early preventable deaths.
- **Main Spec vs. Flex / Offspec Separation:** Automatically detects flex-spec swaps (≥ 4 core armor/weapon slots swapped) and evaluates offspec gear separately so stepping up to flex-heal or off-tank never penalizes Main Spec grades.
- **Click-to-Inspect Player Breakdown:** Click any raider to see their complete untruncated Consumes table and all 17 combat Gear & Enchant slots (with a Main Spec / Flex Spec dropdown switcher).
- **1-Click Discord Review Card (PNG Image):** Generates a clean, dark-mode review card image ready to `Ctrl+V` straight into Discord channels or DMs (mobile & desktop friendly), plus `Save PNG...` and `Copy Text`.
- **Complete WoW Forever Item & Enchant Database:** Loads 25,300+ items and 2,200+ exact WoW Forever enchants from bundled DB2 TSVs (`wowf_items.tsv` / `wowf_enchants.tsv`), your local `DBCache.bin`, and local addons — plus a 1-click **`Sync Forever DB`** button to pull the latest `wago.tools` build after patches.
- **Automatic GitHub Update Prompt:** Checks `version.json` and GitHub Releases on launch (and via **`Check Updates`**), prompting to automatically download, hot-swap, and relaunch when a newer version is published.

## Quick Start
1. Double-click **`WowForeverRaidAudit.exe`** (Windows 10/11 — uses built-in `.NET Framework 4.x`, no install needed).
2. Your `_forever_\Logs` folder and `Auctionator.lua` are auto-detected across drives.
3. Click **`Run Full Raid Audit`**.
4. Click any raider row and hit **`Copy Review Card (Image)`** → paste (`Ctrl+V`) into Discord.

## Building from Source
Run **`Build_Exe.bat`** (uses Windows' built-in `.NET Framework 4.0` C# compiler `csc.exe` — no Visual Studio or SDK required).

## Publishing an Update (Maintainer)
1. Bump `AppVersion` in `WowForeverRaidAudit.cs` and `"version"` + `"notes"` in `version.json`.
2. Run `Build_Exe.bat`.
3. `git add . && git commit -m "Release v1.0.x" && git push` — all users will automatically be prompted to update on next launch.
