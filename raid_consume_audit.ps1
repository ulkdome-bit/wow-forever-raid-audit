<#
.SYNOPSIS
    WoW Forever Post-Raid Consumable Spend Auditor
.DESCRIPTION
    Parses World of Warcraft: Forever Advanced Combat Logs and prices all raid consumables
    (Flasks, Elixirs, Potions, Runes, Oils, Stones, Explosives, Hunter Ammo) directly from
    your local Auctionator.lua SavedVariables CBOR database.

.EXAMPLE
    .\raid_consume_audit.ps1
    Parses the latest combat log across all raid zones using your latest Auctionator scan prices.

.EXAMPLE
    .\raid_consume_audit.ps1 -Zone Hyjal -Anonymize -OutMarkdown
    Parses Hyjal Summit + The Rootspire only, hides player names (keeps Class & Role), and saves a Markdown table.

.EXAMPLE
    .\raid_consume_audit.ps1 -Zone All -AmmoType Swiftfeather -OutCsv
    Uses Swiftfeather Arrow pricing for Hunter ammo and exports a CSV report.
#>
[CmdletBinding()]
param(
    [string]$LogPath = "",
    [string]$LogsDir = "",
    [string]$AuctionatorPath = "",
    [string]$RealmKey = "PvP Horde",
    [ValidateSet("All", "Hyjal", "Barrow", "Onyxia")]
    [string]$Zone = "All",
    [switch]$Anonymize,
    [ValidateSet("Thorium", "Swiftfeather")]
    [string]$AmmoType = "Thorium",
    [switch]$HideAmmoName,
    [bool]$DemonicRuneAsDarkRune = $true,
    [int]$PriceDay = 0,
    [switch]$OutMarkdown,
    [switch]$OutCsv
)

$ErrorActionPreference = "Stop"

# Auto-discover WoW Forever folder if LogsDir / AuctionatorPath not explicitly supplied
if ([string]::IsNullOrWhiteSpace($LogsDir) -or [string]::IsNullOrWhiteSpace($AuctionatorPath)) {
    $wowRoot = ""
    foreach ($drv in [System.IO.DriveInfo]::GetDrives()) {
        if (-not $drv.IsReady -or $drv.DriveType -ne 'Fixed') { continue }
        foreach ($rel in @('World of Warcraft\_forever_', 'Program Files (x86)\World of Warcraft\_forever_', 'Program Files\World of Warcraft\_forever_', 'Games\World of Warcraft\_forever_')) {
            $cand = Join-Path $drv.Name $rel
            if (Test-Path $cand) { $wowRoot = $cand; break }
        }
        if ($wowRoot) { break }
    }
    if ($wowRoot) {
        if ([string]::IsNullOrWhiteSpace($LogsDir)) { $LogsDir = Join-Path $wowRoot "Logs" }
        if ([string]::IsNullOrWhiteSpace($AuctionatorPath)) {
            $auc = Get-ChildItem -Path (Join-Path $wowRoot "WTF\Account") -Filter "Auctionator.lua" -Recurse -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($auc) { $AuctionatorPath = $auc.FullName }
        }
    }
}

# --- 1. Resolve Combat Log File ---
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    if (-not (Test-Path $LogsDir)) { throw "Logs directory not found: $LogsDir" }
    $latest = Get-ChildItem -Path $LogsDir -Filter "WoWCombatLog-*.txt" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $latest) { throw "No WoWCombatLog-*.txt files found in $LogsDir" }
    $LogPath = $latest.FullName
}
if (-not (Test-Path $LogPath)) { throw "Combat log not found: $LogPath" }
if (-not (Test-Path $AuctionatorPath)) { throw "Auctionator.lua not found: $AuctionatorPath" }

# --- 2. Compile Embedded C# CBOR + Combat Log Engine ---
$engineCode = @"
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;

namespace WowForeverAudit {

public class AuctionatorEntry {
    public string Key;
    public long LatestMin;
    public int LatestDay;
    public long LatestAvail;
    public Dictionary<int, long> Avail = new Dictionary<int, long>();
    public Dictionary<int, long> High = new Dictionary<int, long>();
    public Dictionary<int, long> Low = new Dictionary<int, long>();
}

public class CborDecoder {
    private byte[] data;
    private int pos;
    public CborDecoder(byte[] d) { data = d; pos = 0; }

    private ulong ReadArg(int ai) {
        if (ai < 24) return (ulong)ai;
        if (ai == 24) return data[pos++];
        if (ai == 25) { ulong v = ((ulong)data[pos] << 8) | data[pos + 1]; pos += 2; return v; }
        if (ai == 26) { ulong v = ((ulong)data[pos] << 24) | ((ulong)data[pos + 1] << 16) | ((ulong)data[pos + 2] << 8) | data[pos + 3]; pos += 4; return v; }
        if (ai == 27) { ulong v = 0; for (int i = 0; i < 8; i++) v = (v << 8) | data[pos++]; return v; }
        throw new Exception("Unsupported CBOR ai=" + ai);
    }

    public object ReadValue() {
        byte b = data[pos++];
        int major = b >> 5;
        int ai = b & 0x1F;
        if (major == 0) return (long)ReadArg(ai);
        if (major == 1) return -1L - (long)ReadArg(ai);
        if (major == 2 || major == 3) {
            int len = (int)ReadArg(ai);
            string s = Encoding.UTF8.GetString(data, pos, len);
            pos += len;
            return s;
        }
        if (major == 4) {
            int len = (int)ReadArg(ai);
            var list = new List<object>(len);
            for (int i = 0; i < len; i++) list.Add(ReadValue());
            return list;
        }
        if (major == 5) {
            int len = (int)ReadArg(ai);
            var dict = new Dictionary<string, object>(len);
            for (int i = 0; i < len; i++) {
                object k = ReadValue();
                object v = ReadValue();
                dict[k != null ? k.ToString() : ""] = v;
            }
            return dict;
        }
        if (major == 6) { ReadArg(ai); return ReadValue(); }
        if (major == 7) {
            if (ai == 20) return false;
            if (ai == 21) return true;
            if (ai == 22 || ai == 23) return null;
            if (ai == 25) { pos += 2; return 0.0; }
            if (ai == 26) { pos += 4; return 0.0; }
            if (ai == 27) { byte[] fb = new byte[8]; for (int i = 0; i < 8; i++) fb[7 - i] = data[pos++]; return BitConverter.ToDouble(fb, 0); }
            return null;
        }
        throw new Exception("Unknown CBOR major=" + major);
    }

    public static Dictionary<string, AuctionatorEntry> ParseRealm(string path, string realmKey) {
        byte[] raw = File.ReadAllBytes(path);
        byte[] needle = Encoding.ASCII.GetBytes("[\"" + realmKey + "\"] = {");
        int start = -1;
        for (int i = 0; i <= raw.Length - needle.Length; i++) {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) { if (raw[i + j] != needle[j]) { ok = false; break; } }
            if (ok) { start = i + needle.Length; break; }
        }
        if (start < 0) throw new Exception("Realm section '" + realmKey + "' not found in Auctionator.lua");

        var results = new Dictionary<string, AuctionatorEntry>();
        int p = start;
        while (p < raw.Length) {
            while (p < raw.Length && (raw[p] == ' ' || raw[p] == '\t' || raw[p] == '\r' || raw[p] == '\n' || raw[p] == ',')) p++;
            if (p >= raw.Length || raw[p] == '}') break;
            if (raw[p] != '"') { while (p < raw.Length && raw[p] != '\n') p++; continue; }
            p++;
            var ms = new MemoryStream(1024 * 256);
            while (p < raw.Length && raw[p] != '"') {
                if (raw[p] == '\\') {
                    p++;
                    byte esc = raw[p++];
                    if (esc == 'n') ms.WriteByte((byte)'\n');
                    else if (esc == 'r') ms.WriteByte((byte)'\r');
                    else if (esc == 't') ms.WriteByte((byte)'\t');
                    else if (esc == '\\') ms.WriteByte((byte)'\\');
                    else if (esc == '"') ms.WriteByte((byte)'"');
                    else if (esc == '\'') ms.WriteByte((byte)'\'');
                    else if (esc >= '0' && esc <= '9') {
                        int val = esc - '0';
                        if (p < raw.Length && raw[p] >= '0' && raw[p] <= '9') {
                            val = val * 10 + (raw[p++] - '0');
                            if (p < raw.Length && raw[p] >= '0' && raw[p] <= '9') val = val * 10 + (raw[p++] - '0');
                        }
                        ms.WriteByte((byte)val);
                    } else ms.WriteByte(esc);
                } else ms.WriteByte(raw[p++]);
            }
            p++;
            var dec = new CborDecoder(ms.ToArray());
            var map = dec.ReadValue() as Dictionary<string, object>;
            if (map != null) {
                foreach (var kv in map) {
                    var im = kv.Value as Dictionary<string, object>;
                    if (im == null) continue;
                    var entry = new AuctionatorEntry { Key = kv.Key };
                    if (im.ContainsKey("m") && im["m"] is long) entry.LatestMin = (long)im["m"];
                    Fill(im, "a", entry.Avail); Fill(im, "h", entry.High); Fill(im, "l", entry.Low);
                    int maxD = 0;
                    foreach (var d in entry.High.Keys) if (d > maxD) maxD = d;
                    foreach (var d in entry.Avail.Keys) if (d > maxD) maxD = d;
                    entry.LatestDay = maxD;
                    if (entry.Avail.ContainsKey(maxD)) entry.LatestAvail = entry.Avail[maxD];
                    results[kv.Key] = entry;
                }
            }
        }
        return results;
    }

    private static void Fill(Dictionary<string, object> parent, string field, Dictionary<int, long> dest) {
        if (!parent.ContainsKey(field)) return;
        var sub = parent[field] as Dictionary<string, object>;
        if (sub == null) return;
        foreach (var kv in sub) { int d; if (int.TryParse(kv.Key, out d) && kv.Value is long) dest[d] = (long)kv.Value; }
    }
}

public class RaiderRecord {
    public string Guid;
    public string Name;
    public string ClassName;
    public string Role;
    public int Pulls;
    public int HunterShots;
    public Dictionary<string, int> SpellCounts = new Dictionary<string, int>();
    public Dictionary<string, int> AllSpells = new Dictionary<string, int>();
}

public class CombatLogAuditor {
    public Dictionary<string, RaiderRecord> Raiders = new Dictionary<string, RaiderRecord>();
    public Dictionary<string, int> EncounterPulls = new Dictionary<string, int>();
    public List<string> ZonesFound = new List<string>();

    public void Analyze(string logPath, HashSet<string> allowedZones, HashSet<string> trackedSpells, HashSet<string> flaskSpells) {
        var raidGuids = new HashSet<string>();
        var guidToName = new Dictionary<string, string>();
        var zonesSeen = new HashSet<string>();

        // Pass 1: Identify raid roster (COMBATANT_INFO inside allowed zones) & encounters
        bool inZone = false;
        using (var sr = new StreamReader(logPath)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                int sp = line.IndexOf("  "); if (sp < 0) continue;
                string rest = line.Substring(sp + 2);
                if (rest.StartsWith("ZONE_CHANGE,")) {
                    var f = SplitCsv(rest, 4);
                    if (f.Count >= 3) {
                        inZone = allowedZones.Contains(f[2]);
                        if (inZone && zonesSeen.Add(f[2])) ZonesFound.Add(f[2]);
                    }
                    continue;
                }
                if (!inZone) continue;

                if (rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    string enc = f.Count > 2 ? f[2] : "Unknown";
                    if (!EncounterPulls.ContainsKey(enc)) EncounterPulls[enc] = 0;
                    EncounterPulls[enc]++;
                } else if (rest.StartsWith("COMBATANT_INFO,")) {
                    var f = SplitCsv(rest, 3);
                    if (f.Count > 1 && f[1].StartsWith("Player-")) {
                        string g = f[1];
                        raidGuids.Add(g);
                        if (!Raiders.ContainsKey(g)) Raiders[g] = new RaiderRecord { Guid = g, Name = g };
                        Raiders[g].Pulls++;
                    }
                } else if (rest.StartsWith("SPELL_") || rest.StartsWith("SWING_") || rest.StartsWith("RANGE_")) {
                    var f = SplitCsv(rest, 4);
                    if (f.Count >= 3 && f[1].StartsWith("Player-") && !guidToName.ContainsKey(f[1]))
                        guidToName[f[1]] = f[2];
                }
            }
        }
        foreach (var g in raidGuids) {
            if (guidToName.ContainsKey(g)) Raiders[g].Name = StripRealm(guidToName[g]);
        }

        // Pass 2: Collect consumable casts, pre-popped flasks, class-identifying spells, and ranged shots
        inZone = false;
        var castFlask = new HashSet<string>();
        var preFlaskAdded = new HashSet<string>();
        var rangeHits = new Dictionary<string, int>();

        using (var sr = new StreamReader(logPath)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                int sp = line.IndexOf("  "); if (sp < 0) continue;
                string rest = line.Substring(sp + 2);
                if (rest.StartsWith("ZONE_CHANGE,")) {
                    var f = SplitCsv(rest, 4);
                    inZone = (f.Count >= 3 && allowedZones.Contains(f[2]));
                    continue;
                }
                if (!inZone) continue;

                if (rest.StartsWith("RANGE_DAMAGE,") || rest.StartsWith("RANGE_MISSED,")) {
                    var f = SplitCsv(rest, 4);
                    if (f.Count > 1 && raidGuids.Contains(f[1])) {
                        if (!rangeHits.ContainsKey(f[1])) rangeHits[f[1]] = 0;
                        rangeHits[f[1]]++;
                    }
                } else if (rest.StartsWith("SPELL_CAST_SUCCESS,")) {
                    var f = SplitCsv(rest, 12);
                    if (f.Count < 11 || !raidGuids.Contains(f[1])) continue;
                    string g = f[1], sid = f[9], sn = f[10];
                    var r = Raiders[g];
                    if (!r.AllSpells.ContainsKey(sn)) r.AllSpells[sn] = 0;
                    r.AllSpells[sn]++;

                    if (trackedSpells.Contains(sid)) {
                        if (flaskSpells.Contains(sid)) castFlask.Add(g + "|" + sid);
                        if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                        r.SpellCounts[sid]++;
                    }
                } else if (rest.StartsWith("COMBATANT_INFO,")) {
                    var f = SplitCsv(rest, 3);
                    if (f.Count < 2 || !raidGuids.Contains(f[1])) continue;
                    string g = f[1];
                    int lb = rest.LastIndexOf('[');
                    int rb = rest.LastIndexOf(']');
                    if (lb > 0 && rb > lb) {
                        var parts = rest.Substring(lb + 1, rb - lb - 1).Split(',');
                        for (int i = 0; i + 1 < parts.Length; i += 2) {
                            string sid = parts[i + 1].Trim();
                            if (flaskSpells.Contains(sid)) {
                                string fk = g + "|" + sid;
                                if (!castFlask.Contains(fk) && !preFlaskAdded.Contains(fk)) {
                                    preFlaskAdded.Add(fk);
                                    var r = Raiders[g];
                                    if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                    r.SpellCounts[sid]++;
                                }
                            }
                        }
                    }
                }
            }
        }

        // Classify each raider & tally Hunter ammo only for true Hunters
        foreach (var r in Raiders.Values) {
            DetectClassAndRole(r);
            if (r.ClassName == "Hunter") {
                int autoShots = rangeHits.ContainsKey(r.Guid) ? rangeHits[r.Guid] : 0;
                int abilityShots = 0;
                foreach (var kv in r.AllSpells) {
                    if ((kv.Key.Contains("Shot") || kv.Key.Contains("Sting")) && kv.Key != "Auto Shot")
                        abilityShots += kv.Value;
                }
                r.HunterShots = autoShots + abilityShots;
            }
        }
    }

    private static int Count(RaiderRecord r, params string[] names) {
        int s = 0;
        foreach (var n in names) if (r.AllSpells.ContainsKey(n)) s += r.AllSpells[n];
        return s;
    }

    private static void DetectClassAndRole(RaiderRecord r) {
        if (Count(r, "Auto Shot", "Arcane Shot", "Aimed Shot", "Serpent Sting", "Multi-Shot") >= 15) {
            r.ClassName = "Hunter"; r.Role = "Ranged DPS"; return;
        }
        if (Count(r, "Hemorrhage", "Sinister Strike", "Backstab", "Eviscerate", "Rupture", "Garrote", "Shank") >= 15) {
            r.ClassName = "Rogue"; r.Role = "Melee DPS"; return;
        }
        if (Count(r, "Heroic Strike", "Bloodthirst", "Whirlwind", "Mortal Strike", "Shield Slam", "Sunder Armor", "Revenge") >= 15) {
            r.ClassName = "Warrior";
            int tankScore = Count(r, "Shield Block", "Shield Slam", "Revenge", "Taunt", "Defensive Stance");
            r.Role = (tankScore >= 15) ? "Tank" : "Melee DPS";
            return;
        }
        if (Count(r, "Corruption", "Shadow Bolt", "Life Tap", "Wrack", "Bane of Agony", "Immolate", "Drain Life") >= 15) {
            r.ClassName = "Warlock";
            int ot = Count(r, "Searing Pain") + (r.SpellCounts.ContainsKey("17626") ? 50 : 0);
            r.Role = (ot >= 40) ? "Ranged DPS (Off-Tank)" : "Ranged DPS";
            return;
        }
        if (Count(r, "Arcane Missiles", "Fireball", "Frostbolt", "Arcane Blast", "Scorch", "Fire Blast") >= 15) {
            r.ClassName = "Mage"; r.Role = "Ranged DPS"; return;
        }
        if (Count(r, "Judgement", "Holy Strike", "Consecration", "Flash of Light", "Holy Light", "Seal of Command", "Seal of Fury") >= 15) {
            r.ClassName = "Paladin";
            int healScore = Count(r, "Flash of Light", "Holy Light", "Holy Shock");
            int tankScore = Count(r, "Holy Shield", "Seal of Fury", "Righteous Fury");
            if (healScore >= 40) r.Role = "Healer";
            else if (tankScore >= 15) r.Role = "Tank";
            else r.Role = "Melee DPS";
            return;
        }
        if (Count(r, "Lightning Bolt", "Chain Heal", "Stormstrike", "Lesser Healing Wave", "Riptide", "Flame Shock") >= 15) {
            r.ClassName = "Shaman";
            int healScore = Count(r, "Chain Heal", "Lesser Healing Wave", "Healing Wave", "Riptide");
            int enhScore = Count(r, "Stormstrike", "Maelstrom Ready!");
            if (healScore >= 40) r.Role = "Healer";
            else if (enhScore >= 20) r.Role = "Melee DPS (Enh)";
            else r.Role = "Ranged DPS (Ele)";
            return;
        }
        if (Count(r, "Mind Flay", "Shadow Word: Pain", "Renew", "Flash Heal", "Greater Heal", "Prayer of Mending", "Mind Blast") >= 15) {
            r.ClassName = "Priest";
            int dmgScore = Count(r, "Mind Flay", "Mind Blast", "Shadow Word: Pain", "Shadow Word: Death", "Shadowform");
            int healScore = Count(r, "Renew", "Flash Heal", "Greater Heal", "Prayer of Mending", "Prayer of Healing");
            r.Role = (dmgScore > healScore) ? "Ranged DPS (Shadow)" : "Healer";
            return;
        }
        if (Count(r, "Rejuvenation", "Regrowth", "Starfire", "Wrath", "Maul", "Swipe", "Lacerate", "Shred", "Moonfire") >= 15) {
            r.ClassName = "Druid";
            int bearScore = Count(r, "Maul", "Swipe", "Lacerate", "Growl");
            int catScore = Count(r, "Shred", "Ferocious Bite", "Rip", "Rake");
            int boomScore = Count(r, "Starfire", "Wrath", "Moonfire", "Insect Swarm");
            int healScore = Count(r, "Rejuvenation", "Regrowth", "Healing Touch", "Swiftmend", "Wild Growth");
            if (bearScore >= 40) r.Role = "Tank";
            else if (catScore >= 40) r.Role = "Melee DPS (Feral)";
            else if (healScore > boomScore * 3) r.Role = "Healer";
            else if (boomScore >= 40 && healScore >= 40) r.Role = "Ranged DPS (Flex Heal)";
            else if (boomScore > healScore) r.Role = "Ranged DPS (Balance)";
            else r.Role = "Healer";
            return;
        }
        r.ClassName = "Unknown"; r.Role = "Unknown";
    }

    private static string StripRealm(string n) {
        int i = n.IndexOf("-PvP");
        if (i > 0) return n.Substring(0, i);
        i = n.IndexOf("-PvE");
        if (i > 0) return n.Substring(0, i);
        return n;
    }

    private static List<string> SplitCsv(string s, int maxFields) {
        var res = new List<string>(maxFields);
        int i = 0;
        while (i < s.Length && res.Count < maxFields) {
            if (s[i] == '"') { i++; int st = i; while (i < s.Length && s[i] != '"') i++; res.Add(s.Substring(st, i - st)); if (i < s.Length) i++; if (i < s.Length && s[i] == ',') i++; }
            else { int st = i; while (i < s.Length && s[i] != ',') i++; res.Add(s.Substring(st, i - st)); if (i < s.Length && s[i] == ',') i++; }
        }
        return res;
    }
}
}
"@

if (-not ("WowForeverAudit.CombatLogAuditor" -as [type])) {
    Add-Type -TypeDefinition $engineCode
}

# --- 3. Load Live Prices from Auctionator.lua ---
Write-Host "Loading Auctionator prices from $AuctionatorPath..." -ForegroundColor Cyan
$priceDb = [WowForeverAudit.CborDecoder]::ParseRealm($AuctionatorPath, $RealmKey)

# SpellID -> @(DisplayName, ItemID, Category, ChargesPerItem, FallbackCopper)
$spellMap = @{
    # Flasks
    '17628'   = @('Flask of Supreme Power','13512','Flask',1, 194000)
    '17627'   = @('Flask of Distilled Wisdom','13511','Flask',1, 207400)
    '17626'   = @('Flask of the Titans','13510','Flask',1, 189800)
    '17629'   = @('Flask of Chromatic Resistance','13513','Flask',1, 148800)
    '1293741' = @('Flask of Natural Aggression','274274','Flask',1, 422200)
    '1293742' = @('Flask of Natural Precision','274275','Flask',1, 338700)
    '1293740' = @('Flask of Natural Accuracy','274273','Flask',1, 499900)
    '1293743' = @('Flask of Natural Swiftness','274276','Flask',1, 400000)
    # Potions
    '17531'   = @('Major Mana Potion','13444','Potion',1, 12200)
    '17530'   = @('Superior Mana Potion','13443','Potion',1, 3500)
    '11903'   = @('Greater Mana Potion','6149','Potion',1, 1500)
    '1251932' = @('Major Spellblasting Potion','250937','Potion',1, 11800)
    '1251931' = @('Superior Spellblasting Potion','250936','Potion',1, 5993)
    '1251936' = @('Frenzy Potion','250940','Potion',1, 5000)
    '1251939' = @('Major Frenzy Potion','250943','Potion',1, 9500)
    '17528'   = @('Mighty Rage Potion','13442','Potion',1, 9000)
    '6613'    = @('Great Rage Potion','5633','Potion',1, 2500)
    '17534'   = @('Major Healing Potion','13446','Potion',1, 2999)
    '17540'   = @('Greater Stoneshield Potion','13455','Potion',1, 3100)
    '17549'   = @('Greater Arcane Prot Pot','13461','Potion',1, 7090)
    '17546'   = @('Greater Nature Prot Pot','13458','Potion',1, 12466)
    '17543'   = @('Greater Fire Prot Pot','13457','Potion',1, 6995)
    '17544'   = @('Greater Frost Prot Pot','13456','Potion',1, 5096)
    '17548'   = @('Greater Shadow Prot Pot','13459','Potion',1, 12500)
    '7254'    = @('Nature Protection Potion','6052','Potion',1, 1500)
    '3169'    = @('Limited Invuln Potion','3387','Potion',1, 7992)
    '6615'    = @('Free Action Potion','5634','Potion',1, 5000)
    # Elixirs
    '17538'   = @('Elixir of the Mongoose','13452','Elixir',1, 5668)
    '17539'   = @('Greater Arcane Elixir','13454','Elixir',1, 11500)
    '11390'   = @('Arcane Elixir','9155','Elixir',1, 2000)
    '11405'   = @('Elixir of Giants / Gr. Str','9206','Elixir',1, 5800)
    '11474'   = @('Elixir of Shadow Power','9264','Elixir',1, 7500)
    '7844'    = @('Elixir of Fire Power','6373','Elixir',1, 2899)
    '1250948' = @('Greater Mageblood Elixir','250341','Elixir',1, 8344)
    '1250944' = @('Lesser Mageblood Elixir','20007','Elixir',1, 3000)
    '1250931' = @('Elixir of Greater Fortitude','250335','Elixir',1, 4754)
    '1250928' = @('Elixir of Fortitude','250334','Elixir',1, 2000)
    '1250920' = @('Elixir of the Phalanx','250330','Elixir',1, 5685)
    '1250926' = @('Greater Cleric''s Elixir','250333','Elixir',1, 4500)
    '1250972' = @('Elixir of Nature Power','250343','Elixir',1, 7511)
    '1250941' = @('Elixir of Sages','250338','Elixir',1, 14000)
    '1250932' = @('Elixir of Wicked Regen','250336','Elixir',1, 4500)
    '1245249' = @('Elixir of Minor Force','247755','Elixir',1, 100)
    '3223'    = @('Troll''s Blood Elixir','3388','Elixir',1, 1000)
    '11348'   = @('Elixir of Superior Defense','13445','Elixir',1, 2000)
    # Runes / Firewater / Oils / Stones / Explosives
    '27869'   = @('Dark Rune','20520','Misc',1, 41000)
    '17038'   = @('Winterfall Firewater','12820','Misc',1, 12500)
    '25804'   = @('Rumsey Rum Black Label','21151','Misc',1, 3700)
    '22790'   = @('Kreeg''s Stout Beatdown','18284','Misc',1, 1500)
    '25121'   = @('Wizard Oil','20750','Misc',5, 10900)
    '25120'   = @('Lesser Mana Oil','20747','Misc',5, 3100)
    '3594'    = @('Shadow Oil','3824','Misc',1, 5200)
    '16641'   = @('Dense Sharpening Stone','12404','Misc',1, 1010)
    '22756'   = @('Elemental Sharpening Stone','18262','Misc',1, 34400)
    '13241'   = @('Goblin Sapper Charge','10646','Misc',1, 5687)
    '23063'   = @('Dense Dynamite','18641','Misc',1, 3000)
    '9512'    = @('Thistle Tea','7676','Misc',1, 766)
}
if ($DemonicRuneAsDarkRune) {
    $spellMap['16666'] = @('Demonic Rune','20520','Misc',1, 41000)
}

function Get-UnitPrice([string]$itemId, [double]$charges, [long]$fallback) {
    $raw = [double]$fallback
    if ($priceDb.ContainsKey($itemId)) {
        $e = $priceDb[$itemId]
        if ($PriceDay -gt 0) {
            if ($e.Low.ContainsKey($PriceDay)) { $raw = [double]$e.Low[$PriceDay] }
            elseif ($e.High.ContainsKey($PriceDay)) { $raw = [double]$e.High[$PriceDay] }
            elseif ($e.LatestMin -gt 0) { $raw = [double]$e.LatestMin }
        } else {
            if ($e.LatestMin -gt 0) { $raw = [double]$e.LatestMin }
        }
    }
    return [long][math]::Round($raw / $charges)
}

$unitPrices = @{}
foreach ($sid in $spellMap.Keys) {
    $info = $spellMap[$sid]
    $unitPrices[$sid] = Get-UnitPrice $info[1] ([double]$info[3]) ([long]$info[4])
}
$ammoItemId = if ($AmmoType -eq "Swiftfeather") { "274387" } else { "18042" }
$ammoFallback = if ($AmmoType -eq "Swiftfeather") { 268 } else { 35 }
$ammoUnitPrice = Get-UnitPrice $ammoItemId 1 $ammoFallback
$ammoLabel = if ($HideAmmoName) { "Ammo" } elseif ($AmmoType -eq "Swiftfeather") { "Swiftfeather Arrow" } else { "Thorium Headed Arrow" }

# --- 4. Configure Zone Filter & Run Log Audit ---
$allowedZones = New-Object 'System.Collections.Generic.HashSet[string]'
switch ($Zone) {
    "Hyjal"  { [void]$allowedZones.Add("Hyjal Summit"); [void]$allowedZones.Add("The Rootspire") }
    "Barrow" { [void]$allowedZones.Add("The Barrow Deeps") }
    "Onyxia" { [void]$allowedZones.Add("Onyxia's Lair") }
    "All"    {
        [void]$allowedZones.Add("Hyjal Summit"); [void]$allowedZones.Add("The Rootspire")
        [void]$allowedZones.Add("The Barrow Deeps"); [void]$allowedZones.Add("Onyxia's Lair")
    }
}

$tracked = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($k in $spellMap.Keys) { [void]$tracked.Add($k) }
$flasks = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($k in @('17628','17627','17626','17629','1293741','1293742','1293740','1293743')) { [void]$flasks.Add($k) }

Write-Host "Parsing $(Split-Path $LogPath -Leaf) (Zone filter: $Zone)..." -ForegroundColor Cyan
$auditor = New-Object WowForeverAudit.CombatLogAuditor
$auditor.Analyze($LogPath, $allowedZones, $tracked, $flasks)

if ($auditor.Raiders.Count -eq 0) {
    Write-Warning "No raid pulls found matching zone filter '$Zone' in $LogPath."
    exit 0
}

# --- 5. Aggregate Costs & Build Report ---
$rows = @()
foreach ($r in $auditor.Raiders.Values) {
    $tot = 0L
    $cat = @{ Flask=0L; Elixir=0L; Potion=0L; Misc=0L }
    $items = @()

    foreach ($kv in $r.SpellCounts.GetEnumerator()) {
        $info = $spellMap[$kv.Key]
        $cost = $kv.Value * $unitPrices[$kv.Key]
        $tot += $cost
        $cat[$info[2]] += $cost
        $items += [PSCustomObject]@{ Name=$info[0]; Cnt=$kv.Value; Cost=$cost }
    }
    if ($r.HunterShots -gt 0) {
        $ac = $r.HunterShots * $ammoUnitPrice
        $tot += $ac
        $cat['Misc'] += $ac
        $items += [PSCustomObject]@{ Name=$ammoLabel; Cnt=$r.HunterShots; Cost=$ac }
    }

    $topStr = ($items | Sort-Object { -$_.Cost } | Select-Object -First 3 | ForEach-Object {
        "$($_.Cnt)x $($_.Name)"
    }) -join ', '

    $baseRole = if ($r.Role -like "Healer*") { "Healers" }
                elseif ($r.Role -like "Tank*") { "Tanks" }
                elseif ($r.Role -like "Melee*") { "Melee DPS" }
                else { "Ranged DPS" }

    $rows += [PSCustomObject]@{
        Raider    = if ($Anonymize) { "$($r.ClassName) - $($r.Role)" } else { $r.Name }
        Class     = $r.ClassName
        Role      = $r.Role
        BaseRole  = $baseRole
        Pulls     = $r.Pulls
        TotalG    = [math]::Round($tot / 10000.0, 1)
        PerPullG  = if ($r.Pulls -gt 0) { [math]::Round(($tot / 10000.0) / $r.Pulls, 1) } else { 0 }
        FlaskG    = [math]::Round($cat['Flask'] / 10000.0, 1)
        ElixirG   = [math]::Round($cat['Elixir'] / 10000.0, 1)
        PotionG   = [math]::Round($cat['Potion'] / 10000.0, 1)
        MiscG     = [math]::Round($cat['Misc'] / 10000.0, 1)
        TopItems  = $topStr
    }
}

$sorted = $rows | Sort-Object { -$_.TotalG }
$guildTotal = [math]::Round(($sorted | Measure-Object TotalG -Sum).Sum, 1)
$totalPulls = ($auditor.EncounterPulls.Values | Measure-Object -Sum).Sum
$zoneLabel = ($auditor.ZonesFound -join " + ")
$priceLabel = if ($PriceDay -gt 0) { "Auctionator Day $PriceDay" } else { "Latest Live Auctionator Scan" }

# --- 6. Console Output ---
Write-Host ""
Write-Host "=== RAID CONSUME AUDIT: $zoneLabel ($totalPulls pulls | $priceLabel) ===" -ForegroundColor Green
Write-Host "Log: $(Split-Path $LogPath -Leaf) | Guild Total: ${guildTotal}g ($($sorted.Count) raiders)" -ForegroundColor Yellow
Write-Host ""

$rank = 1
foreach ($row in $sorted) {
    $label = if ($Anonymize) { "{0,-10} | {1,-22}" -f $row.Class, $row.Role } else { "{0,-20} | {1,-8} {2,-15}" -f $row.Raider, $row.Class, $row.Role }
    Write-Output ("#{0,2} {1} | P:{2,2} | {3,6}g ({4,4}g/p) | Flk:{5,5}g Elx:{6,5}g Pot:{7,5}g Msc:{8,4}g | {9}" -f $rank++, $label, $row.Pulls, $row.TotalG, $row.PerPullG, $row.FlaskG, $row.ElixirG, $row.PotionG, $row.MiscG, $row.TopItems)
}

Write-Host "`n=== ROLE AVERAGES ===" -ForegroundColor Green
$roleGroups = $sorted | Group-Object BaseRole | Sort-Object { -(($_.Group | Measure-Object TotalG -Average).Average) }
foreach ($g in $roleGroups) {
    $avg = [math]::Round(($g.Group | Measure-Object TotalG -Average).Average, 1)
    Write-Output ("{0,-12} ({1,2} raiders) : Avg {2,6}g" -f $g.Name, $g.Count, $avg)
}

# --- 7. Optional File Exports ---
$outDir = Join-Path $PSScriptRoot "output"
if ($OutMarkdown -or $OutCsv) {
    if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    $baseName = "audit_${Zone}_${stamp}"

    if ($OutCsv) {
        $csvPath = Join-Path $outDir "$baseName.csv"
        $sorted | Export-Csv -NoTypeInformation -Path $csvPath
        Write-Host "`nSaved CSV: $csvPath" -ForegroundColor Cyan
    }

    if ($OutMarkdown) {
        $mdPath = Join-Path $outDir "$baseName.md"
        $sb = New-Object System.Text.StringBuilder
        [void]$sb.AppendLine("### Raid Consume Audit — $zoneLabel ($totalPulls pulls)")
        [void]$sb.AppendLine("**Guild Total:** ``${guildTotal}g`` ($($sorted.Count) raiders | Pricing: $priceLabel)")
        [void]$sb.AppendLine("")
        if ($Anonymize) {
            [void]$sb.AppendLine("| Rank | Class | Role | Pulls | Total Spend | g/Pull | Breakdown *(Flask / Elixir / Pot / Misc)* | Top Items |")
            [void]$sb.AppendLine("|---:|---|---|---:|---:|---:|---|---|")
        } else {
            [void]$sb.AppendLine("| Rank | Raider | Class / Role | Pulls | Total Spend | g/Pull | Breakdown *(Flask / Elixir / Pot / Misc)* | Top Items |")
            [void]$sb.AppendLine("|---:|---|---|---:|---:|---:|---|---|")
        }
        $rk = 1
        foreach ($row in $sorted) {
            $brk = "``$($row.FlaskG)g / $($row.ElixirG)g / $($row.PotionG)g / $($row.MiscG)g``"
            if ($Anonymize) {
                [void]$sb.AppendLine("| **$rk** | **$($row.Class)** | $($row.Role) | $($row.Pulls) | **``$($row.TotalG)g``** | ``$($row.PerPullG)g`` | $brk | $($row.TopItems) |")
            } else {
                [void]$sb.AppendLine("| **$rk** | **$($row.Raider)** | $($row.Class) ($($row.Role)) | $($row.Pulls) | **``$($row.TotalG)g``** | ``$($row.PerPullG)g`` | $brk | $($row.TopItems) |")
            }
            $rk++
        }
        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("#### Role Averages")
        [void]$sb.AppendLine("| Role | Raiders | Avg Spend |")
        [void]$sb.AppendLine("|---|---:|---:|")
        foreach ($g in $roleGroups) {
            $avg = [math]::Round(($g.Group | Measure-Object TotalG -Average).Average, 1)
            [void]$sb.AppendLine("| **$($g.Name)** | $($g.Count) | **``${avg}g``** |")
        }
        [System.IO.File]::WriteAllText($mdPath, $sb.ToString(), [System.Text.Encoding]::UTF8)
        Write-Host "Saved Markdown: $mdPath" -ForegroundColor Cyan
    }
}
