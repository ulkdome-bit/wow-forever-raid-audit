# WoW Forever — Raid Consume, Hygiene & Split Audit (`v2.0.0`)

A lightweight, zero-dependency Windows GUI app (`WowForeverRaidAudit.exe`) for **World of Warcraft: Forever** that turns Advanced Combat Logs (`WoWCombatLog-*.txt`) and WarcraftLogs reports into an instant, plain-English raid breakdown using live `Auctionator.lua` prices.

## What's New in `v2.0.0`
- **Executive Overview Dashboard:** Opens directly into your newest raid with 4 KPI cards (Session Date/Duration, Guild Gold Spend, Raid Prep `% Clean`, Potions & Deaths), clickable **Top Consume Spenders** bars, plain-English severity-tagged **Key Errors & Action Items** (`GEAR`, `FLASK`, `ENCH`, `0 POTS`, `DEATHS`), **Guild Category Mix + Role Averages**, and clickable **Costliest Bosses**.
- **20-Man + 10-Man Split Combiner (`Import / Merge WCL`):** Merge the other 10-man group's WarcraftLogs link straight into your open raid—or combine up to 3 WCL links into one unified raid night. Automatically skips duplicate shared 20-man pulls, keeps parallel 10-man groups separate (`2 Kills (Splits)` with per-pull group tags), and unifies players across local + WCL logs.
- **Obsidian-Slate Sidebar UI:** Clean left navigation with live count badges, single-row top bar, collapsible bottom Inspector, instant search + role/status filter pills, inline gold bars, rounded Grade/Kill pill badges, and a dedicated **Settings & AH Prices** modal keeping config clutter off the main screen.

## Core Features
- **533-Item DB2 Consumable Engine (`wowf_consumes.tsv`):** Auto-generated from WoW Forever DB2 tables—covers all Flasks (including Natural Flasks), Elixirs, Potions (including all Frenzy & Spellblasting tiers), Jujus, Wizard/Mana Oils, Sharpening Stones/Weightstones, Sappers/Dynamite, Runes, Food/Alcohol, and Hunter Ammo.
- **By Boss & Pulls Breakdown:** Shows exact gold spent per boss and per pull (90s pre-pull + in-fight casts & hunter shots), plus a reconciling pre-raid/trash row and plain-English error summaries per pull.
- **Raid Hygiene & Flex Spec Audit:** Role-aware enchant checks, bad gear/trinket flags (with Undead-boss Seal/Rune of the Dawn whitelisting), unflasked pull tracking, early no-defensive deaths, and automatic Main Spec vs. Flex Spec separation.
- **1-Click Discord Review Cards (PNG):** Copies a clean dark-mode PNG review card straight to your clipboard (`Ctrl+V` into Discord) with full consumes, gear/enchants, and flagged issues.
- **Live Background Watcher & In-Game AddOn (`ForeverRaidAudit`):** Watches active combat logs in the background and syncs `/reload` → `/fra` in-game after every pull.
- **Automatic GitHub Updates:** Checks `version.json` and GitHub Releases on launch and prompts to hot-swap and relaunch automatically.

## Quick Start
1. Double-click **`WowForeverRaidAudit.exe`** (Windows 10/11 — built-in `.NET Framework 4.x`, no install needed).
2. Your `_forever_\Logs` and `Auctionator.lua` are auto-detected and your latest raid loads automatically.
3. Click **`Import / Merge WCL`** to import from WarcraftLogs or combine a 20-man + two 10-man splits.
4. Click any raider or boss to inspect details and copy PNG Review Cards or Discord tables.

## Building from Source
Run **`Build_Exe.bat`** (uses Windows' built-in `.NET Framework 4.0` C# compiler `csc.exe` — no Visual Studio or SDK required).
