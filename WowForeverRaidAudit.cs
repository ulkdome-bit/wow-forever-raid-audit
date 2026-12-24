using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.IO;
using System.Net;
using System.Text;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Drawing.Imaging;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Linq;
using System.Web.Script.Serialization;

namespace WowForeverRaidAudit {

public class AuctionatorEntry {
    public string Key;
    public long LatestMin;
    public int LatestDay;
    public long LatestAvail;
    public Dictionary<int, long> Avail = new Dictionary<int, long>();
    public Dictionary<int, long> High = new Dictionary<int, long>();
    public Dictionary<int, long> Low = new Dictionary<int, long>();
}

public static class CborDecoder {
    private class Reader {
        private byte[] data;
        private int pos;
        public Reader(byte[] d) { data = d; pos = 0; }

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
    }

    public static Dictionary<string, AuctionatorEntry> ParseRealm(string path, string realmKey) {
        byte[] raw;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            raw = new byte[fs.Length];
            int off = 0;
            while (off < raw.Length) {
                int r = fs.Read(raw, off, raw.Length - off);
                if (r <= 0) break;
                off += r;
            }
        }
        byte[] needle = Encoding.ASCII.GetBytes("[\"" + realmKey + "\"] = {");
        int start = -1;
        for (int i = 0; i <= raw.Length - needle.Length; i++) {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) { if (raw[i + j] != needle[j]) { ok = false; break; } }
            if (ok) { start = i + needle.Length; break; }
        }
        if (start < 0) throw new Exception("Realm '" + realmKey + "' not found in Auctionator.lua");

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
            var dec = new Reader(ms.ToArray());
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

public class SpellDef {
    public string Name;
    public string ItemId;
    public string Category;
    public int Charges;
    public long FallbackCopper;
    public SpellDef(string n, string iid, string cat, int ch, long fb) {
        Name = n; ItemId = iid; Category = cat; Charges = ch; FallbackCopper = fb;
    }
}

public class ConsumeDetail {
    public string Name;
    public string Category;
    public int Count;
    public long UnitCopper;
    public long TotalCopper;
    public double TotalG;
    public double Pct;
}

public class GearSlotDetail {
    public int SlotIndex;
    public string SlotName;
    public int ItemId;
    public string ItemName;
    public int ItemLevel;
    public int PermEnchantId;
    public string PermEnchantName;
    public int TempEnchantId;
    public string TempEnchantName;
    public string Status;
    public string Notes;
    public int PullsSeen;
    public bool IsMissingCore;
    public bool IsMissingHeadLeg;
    public bool IsBad;
}

public static class LocalGameData {
    private static Dictionary<int, string> itemNames;
    private static Dictionary<int, string> dbCacheEnchants;
    private static Dictionary<int, string> tsvEnchants;
    private static readonly object loadLock = new object();
    public static HashSet<int> UnresolvedItemIds = new HashSet<int>();
    public static int TotalItemsLoaded { get { return itemNames != null ? itemNames.Count : 0; } }
    public static int TotalEnchantsLoaded { get { return (tsvEnchants != null ? tsvEnchants.Count : 0) + (dbCacheEnchants != null ? dbCacheEnchants.Count : 0); } }

    public static string AppDir {
        get {
            string loc = typeof(LocalGameData).Assembly.Location;
            return !string.IsNullOrEmpty(loc) ? Path.GetDirectoryName(loc) : AppDomain.CurrentDomain.BaseDirectory;
        }
    }

    public static void Reset() {
        lock (loadLock) {
            itemNames = null;
            dbCacheEnchants = null;
            tsvEnchants = null;
            UnresolvedItemIds.Clear();
        }
    }

    public static void EnsureLoaded(string referencePath) {
        lock (loadLock) {
            if (itemNames != null) return;
            itemNames = new Dictionary<int, string>();
            dbCacheEnchants = new Dictionary<int, string>();
            tsvEnchants = new Dictionary<int, string>();

            // Built-in core raid names (guaranteed even with zero external files)
            itemNames[8345] = "Wolfshead Helm";
            itemNames[14551] = "Edgemaster's Handguards";
            itemNames[11815] = "Hand of Justice";
            itemNames[13965] = "Blackhand's Breadth";
            itemNames[12930] = "Briarwood Reed";
            itemNames[19120] = "Rune of the Guard Captain";
            itemNames[20130] = "Diamond Flask";
            itemNames[17774] = "Mark of the Chosen";
            itemNames[10725] = "Gnomish Battle Chicken";
            itemNames[10455] = "Chained Essence of Eranikus";
            itemNames[18639] = "Ultra-Flash Shadow Reflector";
            itemNames[18638] = "Hyper-Radiant Flame Reflector";
            itemNames[18634] = "Gyrofreeze Ice Reflector";
            itemNames[11122] = "Carrot on a Stick";
            itemNames[12846] = "Argent Dawn Commission";
            itemNames[13209] = "Seal of the Dawn";
            itemNames[19812] = "Rune of the Dawn";
            itemNames[2820]  = "Nifty Stopwatch";
            itemNames[19141] = "Luffa";
            itemNames[4984]  = "Skull of Impending Doom";
            itemNames[19309] = "Tome of Shadow Force";

            try {
                // Layer 1: Local TSV caches next to exe (wowf_items.tsv = 19,470 static Forever DB2 items; wowf_enchants.tsv = 2,219 enchants; custom_items.tsv = auto-fetched)
                LoadTsvDict(Path.Combine(AppDir, "wowf_items.tsv"), itemNames, true);
                LoadTsvDict(Path.Combine(AppDir, "custom_items.tsv"), itemNames, true);
                LoadTsvDict(Path.Combine(AppDir, "wowf_enchants.tsv"), tsvEnchants, true);

                // Find _forever_ root folder from reference path or auto-discover across drives
                string root = "";
                if (!string.IsNullOrEmpty(referencePath)) {
                    int idx = referencePath.IndexOf("_forever_", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0) root = referencePath.Substring(0, idx + "_forever_".Length);
                }
                if (string.IsNullOrEmpty(root)) root = FindWowForeverRoot();
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

                // Layer 2: WoW Client DBCache.bin (13,900+ live server-hotfixed ItemSparse/ItemSearchName + SpellItemEnchantment!)
                string dbCache = Path.Combine(root, @"Cache\ADB\enUS\DBCache.bin");
                if (File.Exists(dbCache)) ParseDbCache(dbCache);

                // Layer 3: ALL WTF\**\*.lua item links (Syndicator, GearMatic, RCLootCouncil, etc.)
                string wtfDir = Path.Combine(root, "WTF");
                if (Directory.Exists(wtfDir)) {
                    var rxLink = new Regex(@"item:(\d+):[^\|]*\|h\[([^\]]+)\]", RegexOptions.Compiled);
                    foreach (var luaFile in Directory.GetFiles(wtfDir, "*.lua", SearchOption.AllDirectories)) {
                        try {
                            long len = new FileInfo(luaFile).Length;
                            if (len > 25 * 1024 * 1024) continue;
                            string txt = File.ReadAllText(luaFile);
                            if (txt.IndexOf("|h[", StringComparison.Ordinal) < 0) continue;
                            foreach (Match m in rxLink.Matches(txt)) {
                                int id;
                                if (int.TryParse(m.Groups[1].Value, out id) && !itemNames.ContainsKey(id))
                                    itemNames[id] = m.Groups[2].Value;
                            }
                        } catch { }
                    }
                }

                // Layer 4: CraftersJournal ItemNames tables
                string cjData = Path.Combine(root, @"Interface\AddOns\CraftersJournal\Data");
                if (Directory.Exists(cjData)) {
                    var rxCj = new Regex(@"ItemNames\[(\d+)\]\s*=\s*""([^""]+)""", RegexOptions.Compiled);
                    foreach (var lua in Directory.GetFiles(cjData, "*.lua")) {
                        if (Path.GetFileName(lua).StartsWith("Names_")) continue;
                        string txt = File.ReadAllText(lua);
                        foreach (Match m in rxCj.Matches(txt)) {
                            int id;
                            if (int.TryParse(m.Groups[1].Value, out id) && !itemNames.ContainsKey(id))
                                itemNames[id] = m.Groups[2].Value;
                        }
                    }
                }

                // Layer 5: ForeverDungeonJournal loot, PvP, Reals & Quest tables
                string fdjDir = Path.Combine(root, @"Interface\AddOns\ForeverDungeonJournal");
                if (Directory.Exists(fdjDir)) {
                    var rxFdj = new Regex(@"\{\s*(\d{3,6})\s*,\s*""([^""\\]{3,65})""", RegexOptions.Compiled);
                    var rxBracket = new Regex(@"\[(\d{3,6})\]\s*=\s*""([^""\\]{3,65})""", RegexOptions.Compiled);
                    string[] targets = { "Raids.lua", "Dungeons.lua", "TierSets.lua", "Tier05Chain.lua", "SharedLoot.lua", "QuestRewards.lua", "QuestUpdates.lua", "PvPRewards.lua", "UndermineReals.lua" };
                    foreach (var fname in targets) {
                        foreach (var f in Directory.GetFiles(fdjDir, fname, SearchOption.AllDirectories)) {
                            string txt = File.ReadAllText(f);
                            foreach (Match m in rxFdj.Matches(txt)) {
                                int id;
                                string nm = m.Groups[2].Value;
                                if (int.TryParse(m.Groups[1].Value, out id) && !itemNames.ContainsKey(id)) {
                                    if (!nm.StartsWith("Interface") && char.IsUpper(nm[0])) itemNames[id] = nm;
                                }
                            }
                            foreach (Match m in rxBracket.Matches(txt)) {
                                int id;
                                string nm = m.Groups[2].Value;
                                if (int.TryParse(m.Groups[1].Value, out id) && !itemNames.ContainsKey(id)) {
                                    if (!nm.StartsWith("Interface") && char.IsUpper(nm[0])) itemNames[id] = nm;
                                }
                            }
                        }
                    }
                }
            } catch { }
        }
    }

    public static string FindWowForeverRoot() {
        string[] rels = {
            @"World of Warcraft\_forever_",
            @"Program Files (x86)\World of Warcraft\_forever_",
            @"Program Files\World of Warcraft\_forever_",
            @"Games\World of Warcraft\_forever_"
        };
        foreach (var drv in DriveInfo.GetDrives()) {
            if (!drv.IsReady || drv.DriveType != DriveType.Fixed) continue;
            foreach (var rel in rels) {
                string cand = Path.Combine(drv.Name, rel);
                if (Directory.Exists(cand)) return cand;
            }
        }
        return "";
    }

    private static void LoadTsvDict(string path, Dictionary<int, string> dest, bool overwrite) {
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadLines(path, Encoding.UTF8)) {
            int tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            int id;
            if (int.TryParse(line.Substring(0, tab), out id)) {
                string rest = line.Substring(tab + 1);
                int tab2 = rest.IndexOf('\t');
                string nm = (tab2 > 0 ? rest.Substring(0, tab2) : rest).Trim();
                if (nm.Length > 0 && (overwrite || !dest.ContainsKey(id))) dest[id] = nm;
            }
        }
    }

    public static int ResolveUnresolvedOnline() {
        if (UnresolvedItemIds.Count == 0) return 0;
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        int resolved = 0;
        var toCheck = UnresolvedItemIds.ToList();
        var newlyResolved = new List<string>();
        var stillMissing = new List<int>();
        var rxName = new Regex(@"""name""\s*:\s*""([^""]+)""", RegexOptions.Compiled);

        using (var wc = new WebClient()) {
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "WowForeverRaidAudit/1.0");
            foreach (int id in toCheck) {
                bool ok = false;
                try {
                    string json = wc.DownloadString("https://nether.wowhead.com/classic/tooltip/item/" + id);
                    var m = rxName.Match(json);
                    if (m.Success) {
                        string nm = Regex.Unescape(m.Groups[1].Value).Trim();
                        if (nm.Length > 0) {
                            lock (loadLock) { itemNames[id] = nm; UnresolvedItemIds.Remove(id); }
                            newlyResolved.Add(id + "\t" + nm);
                            resolved++;
                            ok = true;
                        }
                    }
                } catch { }
                if (!ok) stillMissing.Add(id);
            }
        }
        if (newlyResolved.Count > 0) {
            try { File.AppendAllLines(Path.Combine(AppDir, "custom_items.tsv"), newlyResolved, Encoding.UTF8); } catch { }
        }
        WriteUnresolvedLog(stillMissing);
        return resolved;
    }

    public static void WriteUnresolvedLog(IEnumerable<int> ids) {
        try {
            string p = Path.Combine(AppDir, "unresolved_items.txt");
            var list = ids.Distinct().OrderBy(x => x).ToList();
            if (list.Count == 0) {
                if (File.Exists(p)) File.Delete(p);
                return;
            }
            var lines = new List<string> {
                "# Unresolved WoW Forever Item IDs (" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ")",
                "# Click 'Sync Forever DB' in the app to pull latest wago.tools wowf build, or add '<ID><TAB><Name>' to custom_items.tsv"
            };
            foreach (int id in list) lines.Add(id.ToString());
            File.WriteAllLines(p, lines, Encoding.UTF8);
        } catch { }
    }

    public static string SyncFromWagoTools(string referencePath) {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        using (var wc = new WebClient()) {
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "WowForeverRaidAudit/1.0");
            string buildsJson = wc.DownloadString("https://wago.tools/api/builds");
            var m = Regex.Match(buildsJson, @"""wowf""\s*:\s*\[\s*\{[^}]*""version""\s*:\s*""([^""]+)""");
            string build = m.Success ? m.Groups[1].Value : "1.60.1.71542";

            string enchCsv = wc.DownloadString("https://wago.tools/db2/SpellItemEnchantment/csv?build=" + build);
            int enchCnt = WriteEnchantsTsvFromCsv(enchCsv, Path.Combine(AppDir, "wowf_enchants.tsv"));

            string itemCsv = wc.DownloadString("https://wago.tools/db2/ItemSparse/csv?build=" + build);
            int itemCnt = WriteItemsTsvFromCsv(itemCsv, Path.Combine(AppDir, "wowf_items.tsv"));

            Reset();
            EnsureLoaded(referencePath);
            return string.Format("Synced WoW Forever {0}: {1:N0} DB2 items + {2:N0} enchants ({3:N0} total items with DBCache/AddOns).", build, itemCnt, enchCnt, TotalItemsLoaded);
        }
    }

    private static List<string> ParseCsvRow(string line) {
        var res = new List<string>(); int i = 0;
        while (i <= line.Length) {
            if (i < line.Length && line[i] == '"') {
                i++; var sb = new StringBuilder();
                while (i < line.Length) {
                    if (line[i] == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i += 2; } else { i++; break; } }
                    else sb.Append(line[i++]);
                }
                res.Add(sb.ToString());
                if (i < line.Length && line[i] == ',') i++; else break;
            } else {
                int st = i; while (i < line.Length && line[i] != ',') i++;
                res.Add(line.Substring(st, i - st));
                if (i < line.Length && line[i] == ',') i++; else break;
            }
        }
        return res;
    }

    private static int WriteEnchantsTsvFromCsv(string csv, string outPath) {
        int cnt = 0;
        using (var sr = new StringReader(csv))
        using (var sw = new StreamWriter(outPath, false, Encoding.UTF8)) {
            string hdr = sr.ReadLine(); if (hdr == null) return 0;
            var cols = ParseCsvRow(hdr);
            int iId = cols.IndexOf("ID"), iNm = cols.IndexOf("Name_lang");
            int iP0 = cols.IndexOf("EffectPointsMin_0"), iP1 = cols.IndexOf("EffectPointsMin_1"), iP2 = cols.IndexOf("EffectPointsMin_2");
            string line;
            while ((line = sr.ReadLine()) != null) {
                while ((line.Length - line.Replace("\"", "").Length) % 2 != 0) { string n = sr.ReadLine(); if (n == null) break; line += " " + n; }
                var f = ParseCsvRow(line);
                if (f.Count <= Math.Max(iNm, iP2)) continue;
                string id = f[iId].Trim();
                string nm = f[iNm].Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nm)) continue;
                nm = nm.Replace("$k1", f[iP0]).Replace("$k2", f[iP1]).Replace("$k3", f[iP2]).Replace("$i", f[iP0]);
                sw.WriteLine(id + "\t" + nm);
                cnt++;
            }
        }
        return cnt;
    }

    private static int WriteItemsTsvFromCsv(string csv, string outPath) {
        int cnt = 0;
        using (var sr = new StringReader(csv))
        using (var sw = new StreamWriter(outPath, false, Encoding.UTF8)) {
            string hdr = sr.ReadLine(); if (hdr == null) return 0;
            var cols = ParseCsvRow(hdr);
            int iId = cols.IndexOf("ID"), iNm = cols.IndexOf("Display_lang");
            string line;
            while ((line = sr.ReadLine()) != null) {
                while ((line.Length - line.Replace("\"", "").Length) % 2 != 0) { string n = sr.ReadLine(); if (n == null) break; line += " " + n; }
                var f = ParseCsvRow(line);
                if (f.Count <= iNm) continue;
                string id = f[iId].Trim();
                string nm = f[iNm].Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nm)) continue;
                sw.WriteLine(id + "\t" + nm);
                cnt++;
            }
        }
        return cnt;
    }

    private static void ParseDbCache(string path) {
        try {
            byte[] b = File.ReadAllBytes(path);
            for (int i = 44; i <= b.Length - 28; i++) {
                if (b[i] == 0x58 && b[i + 1] == 0x46 && b[i + 2] == 0x54 && b[i + 3] == 0x48) { // "XFTH"
                    uint th = BitConverter.ToUInt32(b, i + 16);
                    int id = BitConverter.ToInt32(b, i + 20);
                    int sz = BitConverter.ToInt32(b, i + 24);
                    if (sz > 8 && sz < 5000 && i + 28 + sz <= b.Length) {
                        if (th == 0x919BE54E) { // ItemSparse: 4B prefix + 4 null-terminated strings (Desc, Disp3, Disp2, Disp1) + Display_lang
                            int pos = i + 32;
                            int limit = i + 28 + sz;
                            for (int skip = 0; skip < 4 && pos < limit; skip++) {
                                while (pos < limit && b[pos] != 0) pos++;
                                pos++;
                            }
                            if (pos < limit) {
                                int end = pos;
                                while (end < limit && b[end] != 0) end++;
                                if (end > pos) {
                                    string nm = Encoding.UTF8.GetString(b, pos, end - pos);
                                    if (nm.Length >= 2 && nm.Length <= 80 && !itemNames.ContainsKey(id))
                                        itemNames[id] = nm;
                                }
                            }
                        } else if (th == 0x198E28B5) { // ItemSearchName: 4B prefix + Display_lang
                            int ns = i + 32;
                            if (ns < i + 28 + sz) {
                                int end = ns;
                                while (end < i + 28 + sz && b[end] != 0) end++;
                                if (end > ns) {
                                    string nm = Encoding.UTF8.GetString(b, ns, end - ns);
                                    if (nm.Length >= 2 && nm.Length <= 80 && !itemNames.ContainsKey(id))
                                        itemNames[id] = nm;
                                }
                            }
                        } else if (th == 0xE05AC589) { // SpellItemEnchantment
                            int ns = i + 32;
                            if (ns < i + 28 + sz) {
                                int end = ns;
                                while (end < i + 28 + sz && b[end] != 0) end++;
                                if (end > ns) {
                                    string nm = Encoding.UTF8.GetString(b, ns, end - ns);
                                    if (nm.Length >= 2 && nm.Length <= 80) dbCacheEnchants[id] = nm;
                                }
                            }
                        }
                    }
                    if (sz >= 0 && sz < 100000) i += 27 + sz;
                }
            }
        } catch { }
    }

    public static string GetItemName(int itemId) {
        if (itemId <= 0) return "(Empty)";
        string nm;
        if (itemNames != null && itemNames.TryGetValue(itemId, out nm)) return nm;
        UnresolvedItemIds.Add(itemId);
        return "Item #" + itemId;
    }

    private static readonly Dictionary<int, string> PermEnchants = new Dictionary<int, string> {
        // Head / Legs Arcanums & Librams
        {2543, "Arcanum of Rapidity (+1% Haste)"},
        {2544, "Arcanum of Focus (+8 Spell Power)"},
        {2545, "Arcanum of Protection (+1% Dodge)"},
        {1506, "Lesser Arcanum of Voracity (+8 Str)"},
        {1508, "Lesser Arcanum of Voracity (+8 Agi)"},
        {1509, "Lesser Arcanum of Voracity (+8 Int)"},
        {1510, "Lesser Arcanum of Voracity (+8 Spi)"},
        {1503, "Lesser Arcanum of Constitution (+100 HP)"},
        {1504, "Lesser Arcanum of Resilience (+125 Armor)"},
        {1505, "Lesser Arcanum of Rumination (+150 Mana)"},
        // Shoulders (AD / ZG)
        {2486, "Chromatic Mantle of the Dawn (+5 All Res)"},
        {2487, "Mantle of the Dawn (+5 Shadow Res)"},
        {2488, "Mantle of the Dawn (+5 Fire/Nature/Frost Res)"},
        // Chest
        {1891, "Greater Stats (+4 All Stats)"},
        {928,  "Stats (+3 All Stats)"},
        {1892, "Major Health (+100 HP)"},
        {1893, "Major Mana (+100 Mana)"},
        // Back
        {7667, "Enchant Cloak - Agility (Forever)"},
        {1888, "Greater Resistance (+5 All Res)"},
        {1889, "Superior Defense (+70 Armor)"},
        {849,  "Lesser Agility (+3 Agi)"},
        {2463, "Fire Resistance (+7 Fire Res)"},
        // Wrist
        {1886, "Superior Stamina (+9 Stam)"},
        {1885, "Superior Strength (+9 Str)"},
        {1884, "Superior Spirit (+9 Spi)"},
        {1883, "Greater Intellect (+7 Int)"},
        {2566, "Healing Power (+24 Healing)"},
        {2565, "Mana Regeneration (+4 MP5)"},
        {929,  "Greater Stamina (+7 Stam)"},
        {856,  "Strength (+5 Str)"},
        {904,  "Agility (+5 Agi)"},
        {925,  "Intellect (+5 Int)"},
        {254,  "Minor Health (+5 HP)"},
        // Hands
        {931,  "Minor Haste (+1% Attack Speed)"},
        {1887, "Greater Agility (+7 Agi)"},
        {927,  "Greater Strength (+7 Str)"},
        {865,  "Skinning (+5)"},
        {906,  "Mining (+5)"},
        {909,  "Herbalism (+5)"},
        {930,  "Riding Skill (+2% Mount)"},
        // Feet
        {911,  "Minor Speed"},
        {18870,"Greater Agility (+7 Agi)"},
        // Weapons & Shields & Ranged
        {1900, "Crusader"},
        {1894, "Icy Chill"},
        {1897, "Impact (+5 Dmg)"},
        {1898, "Lifestealing"},
        {1899, "Unholy Weapon"},
        {1903, "Major Spirit (+9 Spi)"},
        {1904, "Major Intellect (+9 Int)"},
        {2504, "Spell Power (+30 SP)"},
        {2505, "Healing Power (+55 Heal)"},
        {2563, "Strength (+15 Str)"},
        {2564, "Agility (+15 Agi)"},
        {2567, "Mighty Spirit (+20 Spi)"},
        {2568, "Mighty Intellect (+22 Int)"},
        {2646, "Agility (+25 Agi 2H)"},
        {1704, "Thorium Shield Spike"},
        {1890, "Superior Spirit (+9 Spi Shield)"},
        {9290, "Greater Stamina (+7 Stam Shield)"},
        {664,  "Sniper Scope (+7 Ranged Dmg)"},
        {2523, "Biznicks 247x128 Accurascope (+3% Hit)"}
    };

    private static readonly Dictionary<int, string> TempEnchants = new Dictionary<int, string> {
        {2627, "Wizard Oil"},
        {2625, "Lesser Mana Oil"},
        {2629, "Brilliant Mana Oil"},
        {2628, "Brilliant Wizard Oil"},
        {25,   "Shadow Oil"},
        {26,   "Frost Oil"},
        {2506, "Elemental Sharpening Stone"},
        {1643, "Dense Sharpening Stone"},
        {483,  "Solid Sharpening Stone"},
        {1703, "Dense Weightstone"},
        {484,  "Solid Weightstone"},
        {2684, "Consecrated Sharpening Stone"},
        {625,  "Instant Poison VI"},
        {627,  "Deadly Poison IV"},
        {706,  "Wound Poison IV"},
        {1003, "Flametongue Weapon"},
        {1669, "Windfury Weapon"},
        {503,  "Rockbiter Weapon"}
    };

    public static string GetPermEnchantName(int enchId, int slotIndex) {
        if (enchId <= 0) return "";
        string nm;
        // Prefer exact WoW Forever DB2 SpellItemEnchantment text (with resolved stat numbers!), then DBCache, then Classic fallback
        if (tsvEnchants != null && tsvEnchants.TryGetValue(enchId, out nm)) return nm;
        if (dbCacheEnchants != null && dbCacheEnchants.TryGetValue(enchId, out nm)) return nm;
        if (PermEnchants.TryGetValue(enchId, out nm)) return nm;
        if (enchId >= 8488 && enchId <= 8493) return "Forever Armor Kit/Ench (#" + enchId + ")";
        if (enchId >= 7000) return "Forever Enchant (#" + enchId + ")";
        return "Enchant #" + enchId;
    }

    public static string GetTempEnchantName(int tempId) {
        if (tempId <= 0) return "";
        string nm;
        if (TempEnchants.TryGetValue(tempId, out nm)) return nm;
        if (tsvEnchants != null && tsvEnchants.TryGetValue(tempId, out nm)) return nm;
        return "Temp #" + tempId;
    }
}

public class RaiderResult {
    public int Rank;
    public string Name;
    public string ClassName;
    public string Role;
    public string BaseRole;
    public int Pulls;
    // Consume Spend
    public double TotalG;
    public double PerPullG;
    public double FlaskG;
    public double ElixirG;
    public double PotionG;
    public double MiscG;
    public string TopItems;
    // Raid Hygiene / Behavior Audit (Main Spec)
    public int IssueScore;
    public string Grade;
    public int MainPulls;
    public int MissingEnchCount;
    public string MissingEnchants;
    public int BadGearPulls;
    public string BadGearNotes;
    public int UnflaskedPulls;
    public int NoElixirPulls;
    public int TotalPotionsUsed;
    public int BossDeaths;
    public int FirstDeaths;
    public int NoDefDeaths;
    // Flex / Offspec Audit (judged separately!)
    public int FlexPulls;
    public string FlexEncounters;
    public string FlexGrade;
    public string FlexSummary;
    // Detailed per-raider breakdown
    public List<ConsumeDetail> Consumes = new List<ConsumeDetail>();
    public List<GearSlotDetail> GearSlots = new List<GearSlotDetail>();
    public List<GearSlotDetail> FlexGearSlots = new List<GearSlotDetail>();
    public List<string> UnflaskedEncounters = new List<string>();
    public List<string> NoDefDeathEncounters = new List<string>();
}

public class BossPullDetail {
    public int PullNum;
    public string GroupTag;
    public string StartTimeLabel;
    public string Outcome;
    public int DurationSec;
    public string DurationLabel;
    public double TotalG;
    public int PotsUsed;
    public int Deaths;
    public int NoDefDeaths;
    public List<string> Errors = new List<string>();
    public string ErrorSummary;
}

public class BossRaiderSpend {
    public string Name;
    public string ClassName;
    public string Role;
    public int Pulls;
    public double TotalG;
    public double PerPullG;
    public int PotsUsed;
    public int Deaths;
    public string TopConsumes;
}

public class BossAuditResult {
    public int Order;
    public string BossName;
    public bool IsBetweenBossRow;
    public int Pulls;
    public bool Killed;
    public int Wipes;
    public int TotalDurationSec;
    public string DurationLabel;
    public string ResultLabel;
    public double TotalG;
    public double PerPullG;
    public int PotsUsed;
    public int Deaths;
    public int NoDefDeaths;
    public int UnflaskedPulls;
    public int BadGearPulls;
    public string ErrorSummary;
    public List<BossPullDetail> PullDetails = new List<BossPullDetail>();
    public List<BossRaiderSpend> RaiderSpends = new List<BossRaiderSpend>();
}

public class AuditSummary {
    public List<RaiderResult> Rows = new List<RaiderResult>();
    public List<BossAuditResult> Bosses = new List<BossAuditResult>();
    public List<string> ZonesFound = new List<string>();
    public Dictionary<string, int> Encounters = new Dictionary<string, int>();
    public double GuildTotalG;
    public int TotalPulls;
    public int TotalBadGearPulls;
    public int TotalUnflaskedPulls;
    public int TotalMissingEnchRaiders;
    public int TotalNoDefDeaths;
    public DateTime FirstEventTime = DateTime.MinValue;
    public DateTime LastEventTime = DateTime.MinValue;
    public string RaidDateLabel = "";
    public string DurationLabel = "";
    public string TimeRangeLabel = "";
}

public static class AuditEngine {
    // Known non-raid / accidental / farming / PvP trinkets & items (with clear reason!)
    private static readonly Dictionary<int, string> KnownBadItems = new Dictionary<int, string> {
        {11122, "Carrot on a Stick [Mount speed trinket]"},
        {12846, "Argent Dawn Commission [Scourgestone farming trinket]"},
        {13209, "Seal of the Dawn [Undead-only trinket]"},
        {19812, "Rune of the Dawn [Undead-only trinket]"},
        {2820,  "Nifty Stopwatch [Leveling run-speed trinket]"},
        {19141, "Luffa [Bleed-removal utility trinket]"},
        {4984,  "Skull of Impending Doom [Self-damage sprint offhand]"},
        {1713,  "Ankh of Life [Level 40 trinket]"},
        {10726, "Gnomish Mind Control Cap [PvP/gimmick helm]"},
        {14022, "Barov Peasant Caller [Utility/meme trinket]"},
        {6256,  "Fishing Pole [Profession tool]"}, {6365, "Strong Fishing Pole [Profession tool]"}, {6367, "Big Iron Fishing Pole [Profession tool]"},
        {19022, "Nat Pagle's Fishing Pole [Profession tool]"}, {19970, "Arcanite Fishing Pole [Profession tool]"},
        {7005,  "Skinning Knife [Profession tool]"}, {2901, "Mining Pick [Profession tool]"},
        // PvP Insignias
        {18834, "Insignia of the Horde [PvP trinket]"}, {18845, "Insignia of the Horde [PvP trinket]"}, {18846, "Insignia of the Horde [PvP trinket]"},
        {18849, "Insignia of the Horde [PvP trinket]"}, {18850, "Insignia of the Horde [PvP trinket]"}, {18851, "Insignia of the Horde [PvP trinket]"},
        {18852, "Insignia of the Horde [PvP trinket]"}, {18853, "Insignia of the Horde [PvP trinket]"}, {18854, "Insignia of the Alliance [PvP trinket]"},
        {18856, "Insignia of the Alliance [PvP trinket]"}, {18857, "Insignia of the Alliance [PvP trinket]"}, {18858, "Insignia of the Alliance [PvP trinket]"},
        {18859, "Insignia of the Alliance [PvP trinket]"}, {18862, "Insignia of the Alliance [PvP trinket]"}, {18863, "Insignia of the Alliance [PvP trinket]"},
        {18864, "Insignia of the Alliance [PvP trinket]"}
    };

    // Legitimate low-ilvl BiS exceptions (don't flag as low-ilvl)
    private static readonly HashSet<int> LowIlvlWhitelist = new HashSet<int> {
        8345,  // Wolfshead Helm
        14551, // Edgemaster's Handguards
        11815, // Hand of Justice
        13965, // Blackhand's Breadth
        12930, // Briarwood Reed
        19120, // Rune of the Guard Captain
        20130, // Diamond Flask
        17774, // Mark of the Chosen
        10725, // Gnomish Battle Chicken
        10455, // Chained Essence of Eranikus (legit AoE add-kiting threat/damage trinket)
        18639, // Ultra-Flash Shadow Reflector
        18638, // Hyper-Radiant Flame Reflector
        18634, // Gyrofreeze Ice Reflector
        249398 // Forever low-ilvl Relic/Totem
    };

    public static Dictionary<string, SpellDef> BuildSpellMap(bool includeDemonicRune) {
        var m = new Dictionary<string, SpellDef> {
            // Flasks
            {"17628",   new SpellDef("Flask of Supreme Power","13512","Flask",1,194000)},
            {"17627",   new SpellDef("Flask of Distilled Wisdom","13511","Flask",1,207400)},
            {"17626",   new SpellDef("Flask of the Titans","13510","Flask",1,189800)},
            {"17629",   new SpellDef("Flask of Chromatic Resistance","13513","Flask",1,148800)},
            {"1293741", new SpellDef("Flask of Natural Aggression","274274","Flask",1,422200)},
            {"1293742", new SpellDef("Flask of Natural Precision","274275","Flask",1,338700)},
            {"1293740", new SpellDef("Flask of Natural Accuracy","274273","Flask",1,499900)},
            {"1293743", new SpellDef("Flask of Natural Swiftness","274276","Flask",1,400000)},
            // Potions
            {"17531",   new SpellDef("Major Mana Potion","13444","Potion",1,12200)},
            {"17530",   new SpellDef("Superior Mana Potion","13443","Potion",1,3500)},
            {"11903",   new SpellDef("Greater Mana Potion","6149","Potion",1,1500)},
            {"1251932", new SpellDef("Major Spellblasting Potion","250937","Potion",1,11800)},
            {"1251931", new SpellDef("Superior Spellblasting Potion","250936","Potion",1,5993)},
            {"1251935", new SpellDef("Minor Frenzy Potion","250938","Potion",1,500)},
            {"1251936", new SpellDef("Lesser Frenzy Potion","250939","Potion",1,1000)},
            {"1251937", new SpellDef("Frenzy Potion","250940","Potion",1,1439)},
            {"1251938", new SpellDef("Greater Frenzy Potion","250941","Potion",1,5268)},
            {"1251939", new SpellDef("Superior Frenzy Potion","250942","Potion",1,8799)},
            {"1251940", new SpellDef("Major Frenzy Potion","250943","Potion",1,9999)},
            {"1252558", new SpellDef("Potion of Elemental Purging","250954","Potion",1,5000)},
            {"1252559", new SpellDef("Potion of Beast Slaying","250955","Potion",1,5000)},
            {"1231578", new SpellDef("Major Discolored Healing Potion","241650","Potion",1,2500)},
            {"11406",   new SpellDef("Potion of Demon Slaying","9224","Potion",1,8600)},
            {"11364",   new SpellDef("Magic Resistance Potion","9036","Potion",1,1900)},
            {"17528",   new SpellDef("Mighty Rage Potion","13442","Potion",1,9000)},
            {"6613",    new SpellDef("Great Rage Potion","5633","Potion",1,2500)},
            {"17534",   new SpellDef("Major Healing Potion","13446","Potion",1,2999)},
            {"17540",   new SpellDef("Greater Stoneshield Potion","13455","Potion",1,3100)},
            {"17549",   new SpellDef("Greater Arcane Prot Pot","13461","Potion",1,7090)},
            {"17546",   new SpellDef("Greater Nature Prot Pot","13458","Potion",1,12466)},
            {"17543",   new SpellDef("Greater Fire Prot Pot","13457","Potion",1,6995)},
            {"17544",   new SpellDef("Greater Frost Prot Pot","13456","Potion",1,5096)},
            {"17548",   new SpellDef("Greater Shadow Prot Pot","13459","Potion",1,12500)},
            {"7254",    new SpellDef("Nature Protection Potion","6052","Potion",1,1500)},
            {"3169",    new SpellDef("Limited Invuln Potion","3387","Potion",1,7992)},
            {"6615",    new SpellDef("Free Action Potion","5634","Potion",1,5000)},
            // Elixirs
            {"17538",   new SpellDef("Elixir of the Mongoose","13452","Elixir",1,5668)},
            {"17539",   new SpellDef("Greater Arcane Elixir","13454","Elixir",1,11500)},
            {"11390",   new SpellDef("Arcane Elixir","9155","Elixir",1,2000)},
            {"11405",   new SpellDef("Elixir of Giants / Gr. Str","9206","Elixir",1,5800)},
            {"11474",   new SpellDef("Elixir of Shadow Power","9264","Elixir",1,7500)},
            {"7844",    new SpellDef("Elixir of Fire Power","6373","Elixir",1,2899)},
            {"1250948", new SpellDef("Greater Mageblood Elixir","250341","Elixir",1,8344)},
            {"1250944", new SpellDef("Lesser Mageblood Elixir","250340","Elixir",1,1100)},
            {"1250931", new SpellDef("Elixir of Greater Fortitude","250335","Elixir",1,4754)},
            {"1250928", new SpellDef("Elixir of Fortitude","250334","Elixir",1,2000)},
            {"1250920", new SpellDef("Elixir of the Phalanx","250329","Elixir",1,7300)},
            {"1250926", new SpellDef("Greater Cleric's Elixir","250333","Elixir",1,4500)},
            {"1250972", new SpellDef("Elixir of Nature Power","250343","Elixir",1,7511)},
            {"1310077", new SpellDef("Elixir of Holy Power","21546","Elixir",1,7000)},
            {"11371",   new SpellDef("Gift of Arthas","9088","Elixir",1,6300)},
            {"1250941", new SpellDef("Elixir of Sages","250338","Elixir",1,14000)},
            {"1250932", new SpellDef("Elixir of Wicked Regen","250336","Elixir",1,4500)},
            {"1245249", new SpellDef("Elixir of Minor Force","247755","Elixir",1,100)},
            {"3223",    new SpellDef("Troll's Blood Elixir","3388","Elixir",1,1000)},
            {"11348",   new SpellDef("Elixir of Superior Defense","13445","Elixir",1,2000)},
            // Jujus (priced via 1:1 tradeable Winterspring E'ko item IDs!)
            {"16323",   new SpellDef("Juju Power","12431","Elixir",1,9100)},
            {"16329",   new SpellDef("Juju Might","12436","Elixir",1,39600)},
            {"16326",   new SpellDef("Juju Ember","12432","Elixir",1,9800)},
            {"16325",   new SpellDef("Juju Chill","12434","Elixir",1,18400)},
            {"16322",   new SpellDef("Juju Flurry","12430","Elixir",1,3000)},
            {"16327",   new SpellDef("Juju Guile","12433","Elixir",1,1500)},
            {"16321",   new SpellDef("Juju Escape","12435","Elixir",1,1500)},
            // Misc / Runes / Oils / Sharpening & Weightstones
            {"27869",   new SpellDef("Dark Rune","20520","Misc",1,41000)},
            {"17038",   new SpellDef("Winterfall Firewater","12820","Misc",1,12500)},
            {"25804",   new SpellDef("Rumsey Rum Black Label","21151","Misc",1,3700)},
            {"22789",   new SpellDef("Gordok Green Grog","18269","Misc",1,1500)},
            {"22790",   new SpellDef("Kreeg's Stout Beatdown","18284","Misc",1,1500)},
            {"25121",   new SpellDef("Wizard Oil","20750","Misc",5,10900)},
            {"25120",   new SpellDef("Lesser Mana Oil","20747","Misc",5,3100)},
            {"3594",    new SpellDef("Shadow Oil","3824","Misc",1,5200)},
            {"22756",   new SpellDef("Elemental Sharpening Stone","18262","Misc",1,34400)},
            {"16138",   new SpellDef("Dense Sharpening Stone","12404","Misc",1,1055)},
            {"9900",    new SpellDef("Solid Sharpening Stone","7964","Misc",1,525)},
            {"16622",   new SpellDef("Dense Weightstone","12643","Misc",1,992)},
            {"9904",    new SpellDef("Solid Weightstone","7965","Misc",1,335)},
            {"28891",   new SpellDef("Consecrated Sharpening Stone","23122","Misc",1,5000)},
            {"13241",   new SpellDef("Goblin Sapper Charge","10646","Misc",1,5687)},
            {"23063",   new SpellDef("Dense Dynamite","18641","Misc",1,3000)},
            {"12562",   new SpellDef("The Big One","10586","Misc",1,6100)},
            {"9512",    new SpellDef("Thistle Tea","7676","Misc",1,699)}
        };

        // Auto-load full WoW Forever DB2 consumable catalog (533+ Alchemy potions, elixirs, flasks, scrolls, poisons, explosives, oils, stones)
        // generated directly from official ItemEffect + ItemXItemEffect + Item DB2 tables!
        try {
            string consPath = Path.Combine(LocalGameData.AppDir, "wowf_consumes.tsv");
            if (File.Exists(consPath)) {
                foreach (var raw in File.ReadAllLines(consPath, Encoding.UTF8)) {
                    if (string.IsNullOrEmpty(raw)) continue;
                    var p = raw.Split('\t');
                    if (p.Length < 6) continue;
                    string sid = p[0].Trim();
                    if (string.IsNullOrEmpty(sid) || m.ContainsKey(sid)) continue;
                    int chg = 1;
                    long fb = 1000;
                    int.TryParse(p[4], out chg); if (chg < 1) chg = 1;
                    long.TryParse(p[5], out fb); if (fb < 100) fb = 1000;
                    m[sid] = new SpellDef(p[2].Trim(), p[1].Trim(), p[3].Trim(), chg, fb);
                }
            }
        } catch { }

        if (includeDemonicRune) m["16666"] = new SpellDef("Demonic Rune","20520","Misc",1,41000);
        else m.Remove("16666");
        return m;
    }

    private class InternalPullCast {
        public DateTime Time;
        public string Guid;
        public string SpellId;
    }

    private class InternalPull {
        public string BossName;
        public string GroupTag;
        public int PullNumForBoss;
        public DateTime StartTime;
        public bool Killed;
        public bool Ended;
        public int DurationSec;
        public Dictionary<string, Dictionary<string, int>> RaiderCasts = new Dictionary<string, Dictionary<string, int>>();
        public Dictionary<string, int> RaiderShots = new Dictionary<string, int>();
        public HashSet<string> Participants = new HashSet<string>();
        public List<string> UnflaskedGuids = new List<string>();
        public List<string> BadGearErrors = new List<string>();
        public List<string> NoDefErrors = new List<string>();
        public Dictionary<string, int> RaiderDeaths = new Dictionary<string, int>();
        public int Deaths;
        public int NoDefDeaths;

        public void AddCast(string guid, string sid) {
            Dictionary<string, int> d;
            if (!RaiderCasts.TryGetValue(guid, out d)) { d = new Dictionary<string, int>(); RaiderCasts[guid] = d; }
            if (!d.ContainsKey(sid)) d[sid] = 0;
            d[sid]++;
        }
    }

    private static string FormatDurationSec(int sec) {
        if (sec <= 0) return "—";
        if (sec >= 3600) return string.Format("{0}h {1:00}m", sec / 3600, (sec % 3600) / 60);
        if (sec >= 60) return string.Format("{0}m {1:00}s", sec / 60, sec % 60);
        return sec + "s";
    }

    private class PullGearSnapshot {
        public string Encounter;
        public int[] ItemIds = new int[19];
        public int[] ItemLevels = new int[19];
        public int[] PermEnchs = new int[19];
        public int[] TempEnchs = new int[19];
        public bool IsFlex;
    }

    private class InternalRaider {
        public string Guid, Name, ClassName, Role, ExplicitClass;
        public int Pulls, HunterShots;
        public Dictionary<string, int> SpellCounts = new Dictionary<string, int>();
        public Dictionary<string, int> AllSpells = new Dictionary<string, int>();
        // Hygiene fields
        public List<PullGearSnapshot> PullSnapshots = new List<PullGearSnapshot>();
        public int UnflaskedPulls = 0;
        public int NoElixirPulls = 0;
        public int BossDeaths = 0;
        public int FirstDeaths = 0;
        public int NoDefDeaths = 0;
        public DateTime LastDefensiveTime = DateTime.MinValue;
        public DateTime LastDeathTime = DateTime.MinValue;
        public DateTime LastFlaskSeenTime = DateTime.MinValue;
        public string LastFlaskSeenSpellId = "";
        public Dictionary<string, DateTime> LastFlaskCredited = new Dictionary<string, DateTime>();
        public Dictionary<string, DateTime> LastBuffCredited = new Dictionary<string, DateTime>();
        public Dictionary<string, DateTime> LastTempCredited = new Dictionary<string, DateTime>(); // key -> last credited time (30m dedupe)
        public Dictionary<string, DateTime> LastJujuCredited = new Dictionary<string, DateTime>(); // spellId -> last credited time
        public List<string> UnflaskedEncounters = new List<string>();
        public List<string> NoDefDeathEncounters = new List<string>();
    }

    private static string StripSpellRank(string sn) {
        if (string.IsNullOrEmpty(sn)) return "";
        int idx = sn.IndexOf(" (Rank ", StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? sn.Substring(0, idx) : sn;
    }

    private static string NormalizePlayerKey(string name) {
        if (string.IsNullOrEmpty(name)) return "";
        return StripRealm(name).Replace("-", "").Replace(" ", "").ToLowerInvariant();
    }

    private static int GetBuffDurationMin(string sid) {
        if (sid == "17038") return 20; // Winterfall Firewater
        if (sid == "25804" || sid == "22789" || sid == "22790") return 15; // Rumsey / Grog / Kreeg
        if (sid == "11371") return 30; // Gift of Arthas
        return 60; // Standard 1h elixirs
    }

    private static int GetJujuDurationMin(string sid) {
        if (sid == "16329" || sid == "16322" || sid == "16325" || sid == "16326") return 10; // Might, Flurry, Chill, Ember
        return 30; // Power, Guile, Escape
    }

    public static long GetPrice(Dictionary<string, AuctionatorEntry> db, string itemId, int charges, long fallback, int priceDay) {
        double raw = fallback;
        AuctionatorEntry e;
        if (db.TryGetValue(itemId, out e)) {
            if (priceDay > 0) {
                if (e.Low.ContainsKey(priceDay)) raw = e.Low[priceDay];
                else if (e.High.ContainsKey(priceDay)) raw = e.High[priceDay];
                else if (e.LatestMin > 0) raw = e.LatestMin;
            } else if (e.LatestMin > 0) {
                raw = e.LatestMin;
            }
        }
        return (long)Math.Round(raw / charges);
    }

    private static DateTime ParseLogTime(string ts) {
        // Format: "12/10/2026 19:15:49.939-6"
        int dash = ts.LastIndexOf('-');
        int plus = ts.LastIndexOf('+');
        int cut = Math.Max(dash, plus);
        string core = cut > 10 ? ts.Substring(0, cut) : ts;
        DateTime dt;
        if (DateTime.TryParse(core, out dt)) return dt;
        return DateTime.MinValue;
    }

    private static string InferZoneFromEncounter(string encName) {
        if (string.IsNullOrEmpty(encName)) return "";
        string e = encName.ToLowerInvariant();
        if (e.Contains("onyxia")) return "Onyxia's Lair";
        if (e.Contains("bandalar") || e.Contains("gloomlurker") || e.Contains("gharalis") || e.Contains("kathris") || e.Contains("ancient of decay") || e.Contains("eclipse") || e.Contains("stillwind") || e.Contains("council of thorns") || e.Contains("ala'ro") || e.Contains("time-lost") || e.Contains("sylvestris") || e.Contains("stormwraith") || e.Contains("nythus") || e.Contains("wild king"))
            return "Hyjal Summit";
        if (e.Contains("khalith") || e.Contains("amethrax") || e.Contains("tangleclaw") || e.Contains("umbrinoth"))
            return "The Barrow Deeps";
        return "";
    }

    public static AuditSummary Run(string logPath, Dictionary<string, AuctionatorEntry> priceDb, string zoneMode, string ammoMode, bool hideAmmoName, bool demonicAsDark, int priceDay) {
        LocalGameData.UnresolvedItemIds.Clear();
        LocalGameData.EnsureLoaded(logPath);

        bool isWclImport = logPath.IndexOf("_WCL_", StringComparison.OrdinalIgnoreCase) >= 0 || logPath.IndexOf("_COMBINED_", StringComparison.OrdinalIgnoreCase) >= 0;
        var allowedZones = new HashSet<string>();
        var allowedMapIds = new HashSet<string>();
        if (zoneMode == "Hyjal") {
            allowedZones.Add("Hyjal Summit"); allowedZones.Add("The Rootspire"); allowedZones.Add("The Undergrove"); allowedZones.Add("Pinnacle of the Dream");
            allowedMapIds.Add("2981");
        } else if (zoneMode == "Barrow") {
            allowedZones.Add("The Barrow Deeps");
        } else if (zoneMode == "Onyxia") {
            allowedZones.Add("Onyxia's Lair");
            allowedMapIds.Add("249");
        } else {
            allowedZones.Add("Hyjal Summit"); allowedZones.Add("The Rootspire"); allowedZones.Add("The Undergrove"); allowedZones.Add("Pinnacle of the Dream");
            allowedZones.Add("The Barrow Deeps"); allowedZones.Add("Onyxia's Lair");
            allowedMapIds.Add("2981"); allowedMapIds.Add("249");
        }

        var spellMap = BuildSpellMap(demonicAsDark);
        var flaskCastIds = new HashSet<string> { "17628","17627","17626","17629","1293741","1293742","1293740","1293743","1293559","1293560","1293561","1293562" };
        // Exact DB2 Flask buff IDs (Classic + WoW Forever Natural / Old Gods flasks; excludes 1248406/1248420/1248422 which are Well Fed food buffs!)
        var flaskBuffIds = new HashSet<string> {
            "17628","17627","17626","17629",
            "1293741","1293742","1293740","1293743",
            "1293559","1293560","1293561","1293562",
            "1213544","1213546","1213548","1213552","1213886","1213892","1213897","1213901"
        };
        var elixirBuffIds = new HashSet<string>();
        foreach (var kv in spellMap) if (kv.Value.Category == "Elixir") elixirBuffIds.Add(kv.Key);
        elixirBuffIds.Add("17038"); // Winterfall Firewater
        var jujuIds = new HashSet<string> { "16321","16322","16323","16325","16326","16327","16329" };
        // Map COMBATANT_INFO weapon tempEnchantId -> apply SpellID in spellMap (stones, weightstones, and 5-charge oils!)
        var tempEnchToSpell = new Dictionary<int, string> {
            {2506, "22756"}, // Elemental Sharpening Stone
            {1643, "16138"}, // Dense Sharpening Stone (Sharpen Blade V)
            {483,  "9900"},  // Solid Sharpening Stone (Sharpen Blade IV)
            {1703, "16622"}, // Dense Weightstone (Enhance Blunt Weapon V)
            {484,  "9904"},  // Solid Weightstone (Enhance Blunt Weapon IV)
            {2684, "28891"}, // Consecrated Sharpening Stone
            {2623, "25117"}, // Minor Wizard Oil (5 charges)
            {2624, "25118"}, // Minor Mana Oil (5 charges)
            {2626, "25119"}, // Lesser Wizard Oil (5 charges)
            {2625, "25120"}, // Lesser Mana Oil (5 charges)
            {2627, "25121"}, // Wizard Oil (5 charges)
            {2628, "25122"}, // Brilliant Wizard Oil (5 charges)
            {2629, "25123"}, // Brilliant Mana Oil (5 charges)
            {2685, "28898"}, // Blessed Wizard Oil
            {25,   "3594"},  // Shadow Oil
            {26,   "3595"}   // Frost Oil
        };
        var tempEnchSpellIds = new HashSet<string>(tempEnchToSpell.Values);

        // Defensive / life-saving spells (Healthstones, Healing Pots, LIP, Whipper Root, Ice Block, Divine Shield, Barkskin, Last Stand, Shield Wall, Evasion, Feign)
        var defensiveNames = new HashSet<string> {
            "Major Healing Potion", "Healing Potion", "Greater Healing Potion", "Major Discolored Healing Potion",
            "Healthstone", "Major Healthstone", "Greater Healthstone", "Master Healthstone",
            "Limited Invulnerability Potion", "Invulnerability", "Whipper Root Tuber",
            "Divine Shield", "Divine Protection", "Ice Block", "Shield Wall", "Last Stand", "Evasion", "Barkskin", "Frenzied Regeneration", "Nature's Swiftness"
        };

        var unitPrices = new Dictionary<string, long>();
        foreach (var kv in spellMap) unitPrices[kv.Key] = GetPrice(priceDb, kv.Value.ItemId, kv.Value.Charges, kv.Value.FallbackCopper, priceDay);

        long ammoPrice = 0;
        string ammoLabel = hideAmmoName ? "Ammo" : "Thorium Headed Arrow";
        if (ammoMode == "Swiftfeather") {
            ammoPrice = GetPrice(priceDb, "274387", 1, 268, priceDay);
            if (!hideAmmoName) ammoLabel = "Swiftfeather Arrow";
        } else if (ammoMode == "Thorium") {
            ammoPrice = GetPrice(priceDb, "18042", 1, 35, priceDay);
        }

        string[] slotNames = { "Head","Neck","Shoulder","Shirt","Chest","Waist","Legs","Feet","Wrist","Hands","Finger1","Finger2","Trinket1","Trinket2","Back","MainHand","OffHand","Ranged","Tabard" };
        int[] coreEnchSlots = { 4, 7, 8, 9, 14, 15 }; // Chest, Feet, Wrist, Hands, Back, MainHand
        int[] headLegSlots = { 0, 6 };                // Head, Legs
        int[] requiredSlots = { 0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

        var summary = new AuditSummary();
        var raiders = new Dictionary<string, InternalRaider>();
        var guidToName = new Dictionary<string, string>();
        var zonesSeen = new HashSet<string>();

        // Pre-check: if /combatlog was started AFTER zoning into a raid (e.g. Auto-Log inside Onyxia/Hyjal),
        // there is no ZONE_CHANGE header before the first ENCOUNTER_START. Detect that so Pull 1 is never skipped!
        bool startInZone = false;
        string inferredInitialZone = "";
        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                int sp = line.IndexOf("  "); if (sp < 0) continue;
                string rest = line.Substring(sp + 2);
                if (rest.StartsWith("ZONE_CHANGE,")) break;
                if (rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    string encName = f.Count > 2 ? f[2] : "";
                    inferredInitialZone = InferZoneFromEncounter(encName);
                    if (zoneMode == "All" || (!string.IsNullOrEmpty(inferredInitialZone) && allowedZones.Contains(inferredInitialZone))) {
                        startInZone = true;
                        string zLabel = !string.IsNullOrEmpty(inferredInitialZone) ? inferredInitialZone : "Active Raid";
                        if (zonesSeen.Add(zLabel)) summary.ZonesFound.Add(zLabel);
                    }
                    break;
                }
            }
        }

        // Pass 1: Roster & Encounters (segment-aware + cross-log player GUID unification + WCL class metadata!)
        bool inZone = startInZone;
        bool segSawZone = false;
        var explicitClassByGuid = new Dictionary<string, string>();
        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                if (line.StartsWith("# SEGMENT_BREAK,")) { inZone = false; segSawZone = false; continue; }
                if (line.StartsWith("# ACTOR_CLASS,")) {
                    var ac = line.Split(',');
                    if (ac.Length >= 3 && !string.IsNullOrEmpty(ac[1]) && !string.IsNullOrEmpty(ac[2])) {
                        explicitClassByGuid[ac[1].Trim()] = ac[2].Trim();
                        if (ac.Length >= 4 && !string.IsNullOrEmpty(ac[3]) && !guidToName.ContainsKey(ac[1].Trim()))
                            guidToName[ac[1].Trim()] = ac[3].Trim();
                    }
                    continue;
                }
                int sp = line.IndexOf("  "); if (sp < 0) continue;
                string rest = line.Substring(sp + 2);
                if (rest.StartsWith("ZONE_CHANGE,")) {
                    var f = SplitCsv(rest, 4);
                    if (f.Count >= 3) {
                        segSawZone = true;
                        inZone = (isWclImport && zoneMode == "All") || allowedZones.Contains(f[2]) || allowedMapIds.Contains(f[1]);
                        if (inZone && zonesSeen.Add(f[2])) summary.ZonesFound.Add(f[2]);
                    }
                    continue;
                }
                if (!inZone && !segSawZone && rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    string infZ = InferZoneFromEncounter(f.Count > 2 ? f[2] : "");
                    if (zoneMode == "All" || (!string.IsNullOrEmpty(infZ) && allowedZones.Contains(infZ))) {
                        inZone = true;
                        string zLbl = !string.IsNullOrEmpty(infZ) ? infZ : "Active Raid";
                        if (zonesSeen.Add(zLbl)) summary.ZonesFound.Add(zLbl);
                    }
                }
                if (!inZone) continue;
                if (rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    string enc = f.Count > 2 ? f[2] : "Unknown";
                    if (!summary.Encounters.ContainsKey(enc)) summary.Encounters[enc] = 0;
                    summary.Encounters[enc]++;
                    summary.TotalPulls++;
                } else if (rest.StartsWith("COMBATANT_INFO,")) {
                    var f = SplitCsv(rest, 3);
                    if (f.Count > 1 && f[1].StartsWith("Player-")) {
                        string g = f[1];
                        if (!raiders.ContainsKey(g)) raiders[g] = new InternalRaider { Guid = g, Name = g };
                        raiders[g].Pulls++;
                    }
                } else if (rest.StartsWith("SPELL_") || rest.StartsWith("SWING_") || rest.StartsWith("RANGE_")) {
                    var f = SplitCsv(rest, 4);
                    if (f.Count >= 3 && f[1].StartsWith("Player-") && !guidToName.ContainsKey(f[1]))
                        guidToName[f[1]] = f[2];
                }
            }
        }
        foreach (var r in raiders.Values) {
            if (guidToName.ContainsKey(r.Guid)) r.Name = StripRealm(guidToName[r.Guid]);
            if (explicitClassByGuid.ContainsKey(r.Guid)) r.ExplicitClass = explicitClassByGuid[r.Guid];
        }
        // Unify players across combined Local + WCL split logs (different GUIDs, space vs hyphen name differences)
        var guidAlias = new Dictionary<string, string>();
        var nameToCanonGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mergedRaiders = new Dictionary<string, InternalRaider>();
        foreach (var kv in raiders) {
            var r = kv.Value;
            string normNm = !string.IsNullOrEmpty(r.Name) && !r.Name.StartsWith("Player-") ? NormalizePlayerKey(r.Name) : r.Guid;
            string canonG;
            if (!nameToCanonGuid.TryGetValue(normNm, out canonG)) {
                canonG = r.Guid;
                nameToCanonGuid[normNm] = canonG;
                mergedRaiders[canonG] = r;
            } else {
                mergedRaiders[canonG].Pulls += r.Pulls;
                if (string.IsNullOrEmpty(mergedRaiders[canonG].ExplicitClass) && !string.IsNullOrEmpty(r.ExplicitClass))
                    mergedRaiders[canonG].ExplicitClass = r.ExplicitClass;
            }
            guidAlias[r.Guid] = canonG;
        }
        raiders = mergedRaiders;
        foreach (var kv in guidToName) {
            if (!guidAlias.ContainsKey(kv.Key)) {
                string normNm = NormalizePlayerKey(kv.Value);
                string canonG;
                if (nameToCanonGuid.TryGetValue(normNm, out canonG)) guidAlias[kv.Key] = canonG;
            }
        }
        Func<string, string> canonGuid = g => {
            string cg;
            return (g != null && guidAlias.TryGetValue(g, out cg)) ? cg : g;
        };

        // Pass 2: Casts, Auras, Gear/Enchants/Trinkets, Unflasked pulls, Boss Deaths, Per-Boss Pull Tracking
        inZone = startInZone;
        segSawZone = false;
        string currentSegTag = "";
        bool inEncounter = false;
        string currentEnc = "";
        int encounterDeaths = 0;
        var allPulls = new List<InternalPull>();
        var bossPullCounters = new Dictionary<string, int>();
        InternalPull currentPull = null;
        var pendingPreCasts = new List<InternalPullCast>();
        var castFlask = new HashSet<string>();
        var preFlaskAdded = new HashSet<string>();
        var castBuffConsume = new HashSet<string>();
        var preBuffAdded = new HashSet<string>();
        var rangeHits = new Dictionary<string, int>();
        var gearItemRegex = new Regex(@"\((\d+),(\d+),\(([^)]*)\),\([^)]*\),\([^)]*\)\)", RegexOptions.Compiled);
        var bracketRegex = new Regex(@"\[[^\]]*\]", RegexOptions.Compiled);

        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                if (line.StartsWith("# SEGMENT_BREAK,")) {
                    currentSegTag = line.Substring(16).Trim();
                    inZone = false;
                    segSawZone = false;
                    inEncounter = false;
                    currentPull = null;
                    pendingPreCasts.Clear();
                    encounterDeaths = 0;
                    continue;
                }
                int sp = line.IndexOf("  "); if (sp < 0) continue;
                string tsStr = line.Substring(0, sp);
                string rest = line.Substring(sp + 2);

                if (rest.StartsWith("ZONE_CHANGE,")) {
                    var f = SplitCsv(rest, 4);
                    segSawZone = true;
                    inZone = (f.Count >= 3 && ((isWclImport && zoneMode == "All") || allowedZones.Contains(f[2]) || allowedMapIds.Contains(f[1])));
                    if (!inZone) inEncounter = false;
                    continue;
                }
                if (!inZone && !segSawZone && rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    string infZ = InferZoneFromEncounter(f.Count > 2 ? f[2] : "");
                    if (zoneMode == "All" || (!string.IsNullOrEmpty(infZ) && allowedZones.Contains(infZ))) inZone = true;
                }
                // Track Flask SPELL_AURA_APPLIED / REFRESH even right before ZONE_CHANGE (WoW Forever re-applies Natural Flasks ~0.2s before ZONE_CHANGE on portal entry!)
                if (!inZone) {
                    if (rest.StartsWith("SPELL_AURA_APPLIED,") || rest.StartsWith("SPELL_AURA_REFRESH,")) {
                        var f = SplitCsv(rest, 12);
                        string tg = f.Count >= 6 ? canonGuid(f[5]) : "";
                        if (f.Count >= 11 && raiders.ContainsKey(tg) && (flaskCastIds.Contains(f[9]) || flaskBuffIds.Contains(f[9]))) {
                            DateTime dt = ParseLogTime(tsStr);
                            if (dt != DateTime.MinValue) {
                                raiders[tg].LastFlaskSeenTime = dt;
                                raiders[tg].LastFlaskSeenSpellId = f[9];
                            }
                        }
                    }
                    continue;
                }

                if (rest.StartsWith("ENCOUNTER_START,")) {
                    var f = SplitCsv(rest, 4);
                    inEncounter = true;
                    currentEnc = f.Count > 2 ? f[2] : "Boss";
                    encounterDeaths = 0;
                    DateTime dt = ParseLogTime(tsStr);
                    if (dt != DateTime.MinValue) {
                        if (summary.FirstEventTime == DateTime.MinValue || dt < summary.FirstEventTime) summary.FirstEventTime = dt;
                        if (dt > summary.LastEventTime) summary.LastEventTime = dt;
                    }
                    if (!bossPullCounters.ContainsKey(currentEnc)) bossPullCounters[currentEnc] = 0;
                    bossPullCounters[currentEnc]++;
                    currentPull = new InternalPull { BossName = currentEnc, GroupTag = currentSegTag, PullNumForBoss = bossPullCounters[currentEnc], StartTime = dt };
                    allPulls.Add(currentPull);
                    // Credit pre-pull consumes cast within 90s before pull start directly to this pull!
                    if (dt != DateTime.MinValue && pendingPreCasts.Count > 0) {
                        foreach (var pc in pendingPreCasts) {
                            if (pc.Time != DateTime.MinValue && (dt - pc.Time).TotalSeconds <= 90 && (dt - pc.Time).TotalSeconds >= 0) {
                                currentPull.AddCast(pc.Guid, pc.SpellId);
                            }
                        }
                    }
                    pendingPreCasts.Clear();
                    continue;
                }
                if (rest.StartsWith("ENCOUNTER_END,")) {
                    var f = SplitCsv(rest, 8);
                    inEncounter = false;
                    DateTime dt = ParseLogTime(tsStr);
                    if (dt != DateTime.MinValue && dt > summary.LastEventTime) summary.LastEventTime = dt;
                    if (currentPull != null) {
                        currentPull.Ended = true;
                        currentPull.Killed = (f.Count >= 6 && f[5] == "1");
                        long durMs = 0;
                        if (f.Count >= 7 && long.TryParse(f[6], out durMs) && durMs > 0) {
                            currentPull.DurationSec = (int)Math.Round(durMs / 1000.0);
                        } else if (dt != DateTime.MinValue && currentPull.StartTime != DateTime.MinValue) {
                            currentPull.DurationSec = Math.Max(1, (int)Math.Round((dt - currentPull.StartTime).TotalSeconds));
                        }
                    }
                    currentPull = null;
                    continue;
                }

                if (rest.StartsWith("UNIT_DIED,")) {
                    if (inEncounter) {
                        var f = SplitCsv(rest, 8);
                        string dg = f.Count >= 6 ? canonGuid(f[5]) : "";
                        if (f.Count >= 6 && raiders.ContainsKey(dg)) {
                            var r = raiders[dg];
                            r.BossDeaths++;
                            encounterDeaths++;
                            DateTime dDt = ParseLogTime(tsStr);
                            if (dDt != DateTime.MinValue) r.LastDeathTime = dDt;
                            if (encounterDeaths == 1) r.FirstDeaths++;
                            if (currentPull != null) {
                                currentPull.Deaths++;
                                if (!currentPull.RaiderDeaths.ContainsKey(r.Guid)) currentPull.RaiderDeaths[r.Guid] = 0;
                                currentPull.RaiderDeaths[r.Guid]++;
                            }
                            // Only flag No-Def deaths on the first 3 deaths of a pull (ignore post-wipe-call deaths!)
                            if (encounterDeaths <= 3) {
                                if (dDt != DateTime.MinValue) {
                                    if (r.LastDefensiveTime == DateTime.MinValue || (dDt - r.LastDefensiveTime).TotalSeconds > 120) {
                                        r.NoDefDeaths++;
                                        r.NoDefDeathEncounters.Add(string.IsNullOrEmpty(currentEnc) ? "Boss" : currentEnc);
                                        if (currentPull != null) {
                                            currentPull.NoDefDeaths++;
                                            currentPull.NoDefErrors.Add(r.Name + " (death #" + encounterDeaths + ", no defensive)");
                                        }
                                    }
                                }
                            }
                        }
                    }
                    continue;
                }

                if (rest.StartsWith("RANGE_DAMAGE,") || rest.StartsWith("RANGE_MISSED,")) {
                    var f = SplitCsv(rest, 4);
                    string rg = f.Count > 1 ? canonGuid(f[1]) : "";
                    if (f.Count > 1 && raiders.ContainsKey(rg)) {
                        if (!rangeHits.ContainsKey(rg)) rangeHits[rg] = 0;
                        rangeHits[rg]++;
                        if (inEncounter && currentPull != null) {
                            if (!currentPull.RaiderShots.ContainsKey(rg)) currentPull.RaiderShots[rg] = 0;
                            currentPull.RaiderShots[rg]++;
                        }
                    }
                    continue;
                }

                if (rest.StartsWith("SPELL_AURA_APPLIED,") || rest.StartsWith("SPELL_AURA_REFRESH,")) {
                    var f = SplitCsv(rest, 12);
                    string sg = f.Count >= 2 ? canonGuid(f[1]) : "";
                    string tg = f.Count >= 6 ? canonGuid(f[5]) : "";
                    if (f.Count >= 11 && raiders.ContainsKey(tg)) {
                        DateTime dt = ParseLogTime(tsStr);
                        if (flaskCastIds.Contains(f[9]) || flaskBuffIds.Contains(f[9])) {
                            if (dt != DateTime.MinValue) {
                                raiders[tg].LastFlaskSeenTime = dt;
                                raiders[tg].LastFlaskSeenSpellId = f[9];
                            }
                        }
                        if (jujuIds.Contains(f[9])) {
                            string creditGuid = raiders.ContainsKey(sg) ? sg : tg;
                            var cr = raiders[creditGuid];
                            if (!cr.SpellCounts.ContainsKey(f[9])) cr.SpellCounts[f[9]] = 0;
                            cr.SpellCounts[f[9]]++;
                            if (dt != DateTime.MinValue) raiders[tg].LastJujuCredited[f[9]] = dt;
                            if (inEncounter && currentPull != null) currentPull.AddCast(creditGuid, f[9]);
                            else if (dt != DateTime.MinValue) pendingPreCasts.Add(new InternalPullCast { Time = dt, Guid = creditGuid, SpellId = f[9] });
                        }
                    }
                    continue;
                }

                if (rest.StartsWith("SPELL_CAST_SUCCESS,")) {
                    var f = SplitCsv(rest, 12);
                    string g = f.Count >= 2 ? canonGuid(f[1]) : "";
                    if (f.Count < 11 || !raiders.ContainsKey(g)) continue;
                    string sid = f[9], sn = StripSpellRank(f[10]);
                    var r = raiders[g];
                    if (!r.AllSpells.ContainsKey(sn)) r.AllSpells[sn] = 0;
                    r.AllSpells[sn]++;

                    if (defensiveNames.Contains(sn) || sn.Contains("Healthstone")) {
                        DateTime dt = ParseLogTime(tsStr);
                        if (dt != DateTime.MinValue) r.LastDefensiveTime = dt;
                    }

                    if (inEncounter && currentPull != null && (sn.Contains("Shot") || sn.Contains("Sting")) && sn != "Auto Shot") {
                        if (!currentPull.RaiderShots.ContainsKey(g)) currentPull.RaiderShots[g] = 0;
                        currentPull.RaiderShots[g]++;
                    }

                    // Jujus are counted on SPELL_AURA_APPLIED/REFRESH (avoid double count)
                    if (spellMap.ContainsKey(sid) && !jujuIds.Contains(sid)) {
                        DateTime dt = ParseLogTime(tsStr);
                        castBuffConsume.Add(g + "|" + sid);
                        if (dt != DateTime.MinValue) r.LastBuffCredited[sid] = dt;
                        if (flaskCastIds.Contains(sid)) {
                            castFlask.Add(g + "|" + sid);
                            if (dt != DateTime.MinValue) { r.LastFlaskSeenTime = dt; r.LastFlaskCredited[sid] = dt; }
                        }
                        if (tempEnchSpellIds.Contains(sid)) {
                            if (dt != DateTime.MinValue) r.LastTempCredited["cast|" + sid] = dt;
                        }
                        if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                        r.SpellCounts[sid]++;
                        if (inEncounter && currentPull != null) currentPull.AddCast(g, sid);
                        else if (dt != DateTime.MinValue) pendingPreCasts.Add(new InternalPullCast { Time = dt, Guid = g, SpellId = sid });
                    }
                    continue;
                }

                if (rest.StartsWith("COMBATANT_INFO,")) {
                    var f = SplitCsv(rest, 3);
                    string g = f.Count >= 2 ? canonGuid(f[1]) : "";
                    if (f.Count < 2 || !raiders.ContainsKey(g)) continue;
                    var r = raiders[g];
                    DateTime pullTime = ParseLogTime(tsStr);

                    var mb = bracketRegex.Matches(rest);
                    if (mb.Count >= 3) {
                        string gearStr = mb[1].Value;
                        string buffStr = mb[2].Value;

                        // Check Flask & Elixir buffs
                        // COMBAT_LOG_VERSION 22 (WoW Forever 1.60.1) writes 3-tuples: (sourceGUID, spellId, stacks)
                        // Auto-detect stride 3 vs legacy stride 2 so every single aura is inspected!
                        bool hasFlask = false;
                        bool hasElixir = false;
                        var bParts = buffStr.Trim('[', ']').Split(',');
                        int auraStride = (bParts.Length >= 3 && bParts[0].IndexOf('-') >= 0 && bParts[2].IndexOf('-') < 0) ? 3 : 2;
                        for (int i = 0; i + 1 < bParts.Length; i += auraStride) {
                            string sid = bParts[i + 1].Trim();
                            if (flaskBuffIds.Contains(sid)) {
                                hasFlask = true;
                                if (pullTime != DateTime.MinValue) { r.LastFlaskSeenTime = pullTime; r.LastFlaskSeenSpellId = sid; }
                                if (flaskCastIds.Contains(sid) && spellMap.ContainsKey(sid)) {
                                    string fk = g + "|" + sid;
                                    DateTime lastF;
                                    bool hasF = r.LastFlaskCredited.TryGetValue(sid, out lastF);
                                    if (!hasF && !castFlask.Contains(fk) && !preFlaskAdded.Contains(fk)) {
                                        preFlaskAdded.Add(fk);
                                        if (pullTime != DateTime.MinValue) r.LastFlaskCredited[sid] = pullTime;
                                        if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                        r.SpellCounts[sid]++;
                                    } else if (isWclImport && hasF && pullTime != DateTime.MinValue && (pullTime - lastF).TotalMinutes >= 115) {
                                        // WCL omits out-of-combat casts: flask still active >= 115m after previous flask = refreshed between bosses!
                                        r.LastFlaskCredited[sid] = pullTime;
                                        if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                        r.SpellCounts[sid]++;
                                    }
                                }
                            }
                            if (elixirBuffIds.Contains(sid)) hasElixir = true;
                            // Credit pre-raid active Elixirs / Gift of Arthas / Firewater / Alcohol (plus death/expiry OOC refreshes on WCL!)
                            SpellDef buffDef;
                            if (!flaskBuffIds.Contains(sid) && !jujuIds.Contains(sid) && spellMap.TryGetValue(sid, out buffDef)) {
                                if (buffDef.Category == "Elixir" || sid == "17038" || sid == "25804" || sid == "22789" || sid == "22790") {
                                    string bk = g + "|" + sid;
                                    DateTime lastB;
                                    bool hasB = r.LastBuffCredited.TryGetValue(sid, out lastB);
                                    if (!hasB && !castBuffConsume.Contains(bk) && !preBuffAdded.Contains(bk)) {
                                        preBuffAdded.Add(bk);
                                        if (pullTime != DateTime.MinValue) r.LastBuffCredited[sid] = pullTime;
                                        if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                        r.SpellCounts[sid]++;
                                    } else if (isWclImport && hasB && pullTime != DateTime.MinValue) {
                                        int durMin = GetBuffDurationMin(sid);
                                        bool diedSince = (r.LastDeathTime > lastB && r.LastDeathTime < pullTime);
                                        bool expiredSince = (pullTime - lastB).TotalMinutes >= (durMin - 3);
                                        if (diedSince || expiredSince) {
                                            r.LastBuffCredited[sid] = pullTime;
                                            if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                            r.SpellCounts[sid]++;
                                        }
                                    }
                                }
                            }
                            // Credit pre-applied / out-of-range Jujus seen in COMBATANT_INFO (exact 10m/30m duration + death-aware!)
                            if (jujuIds.Contains(sid) && pullTime != DateTime.MinValue) {
                                DateTime lastJ;
                                int jDur = GetJujuDurationMin(sid);
                                bool hasJ = r.LastJujuCredited.TryGetValue(sid, out lastJ);
                                bool diedSinceJ = hasJ && (r.LastDeathTime > lastJ && r.LastDeathTime < pullTime);
                                if (!hasJ || diedSinceJ || (pullTime - lastJ).TotalMinutes >= (jDur - 1)) {
                                    r.LastJujuCredited[sid] = pullTime;
                                    if (!r.SpellCounts.ContainsKey(sid)) r.SpellCounts[sid] = 0;
                                    r.SpellCounts[sid]++;
                                }
                            }
                        }
                        // Also allow active Natural Flask aura within 2 hours (handles zone-in aura refresh where COMBATANT_INFO omits Flask of Natural Precision)
                        if (!hasFlask && pullTime != DateTime.MinValue && r.LastFlaskSeenTime != DateTime.MinValue && (pullTime - r.LastFlaskSeenTime).TotalMinutes <= 119) {
                            hasFlask = true;
                            string lsid = r.LastFlaskSeenSpellId;
                            if (!string.IsNullOrEmpty(lsid) && flaskCastIds.Contains(lsid) && spellMap.ContainsKey(lsid)) {
                                string fk = g + "|" + lsid;
                                if (!castFlask.Contains(fk) && !preFlaskAdded.Contains(fk)) {
                                    preFlaskAdded.Add(fk);
                                    if (!r.SpellCounts.ContainsKey(lsid)) r.SpellCounts[lsid] = 0;
                                    r.SpellCounts[lsid]++;
                                }
                            }
                        }
                        if (!hasFlask) {
                            r.UnflaskedPulls++;
                            r.UnflaskedEncounters.Add(string.IsNullOrEmpty(currentEnc) ? "Boss" : currentEnc);
                            if (currentPull != null) currentPull.UnflaskedGuids.Add(g);
                        }
                        if (!hasElixir) r.NoElixirPulls++;
                        if (currentPull != null) currentPull.Participants.Add(g);

                        // Capture full pull gear snapshot (evaluated after Pass 2 so Main Spec vs Flex Spec can be separated cleanly!)
                        var items = gearItemRegex.Matches(gearStr);
                        var snap = new PullGearSnapshot { Encounter = string.IsNullOrEmpty(currentEnc) ? "Boss" : currentEnc };
                        for (int s = 0; s < items.Count && s < slotNames.Length; s++) {
                            int iid = int.Parse(items[s].Groups[1].Value);
                            int ilvl = int.Parse(items[s].Groups[2].Value);
                            string enchRaw = items[s].Groups[3].Value;
                            int permEnch = 0, tempEnch = 0;
                            if (!string.IsNullOrEmpty(enchRaw)) {
                                var ep = enchRaw.Split(',');
                                int.TryParse(ep[0], out permEnch);
                                if (ep.Length >= 2) int.TryParse(ep[1], out tempEnch);
                            }
                            snap.ItemIds[s] = iid;
                            snap.ItemLevels[s] = ilvl;
                            snap.PermEnchs[s] = permEnch;
                            snap.TempEnchs[s] = tempEnch;

                            if (currentPull != null) {
                                if (iid == 0 && Array.IndexOf(requiredSlots, s) >= 0) {
                                    currentPull.BadGearErrors.Add(r.Name + ": EMPTY " + slotNames[s]);
                                } else if (iid > 0) {
                                    string badLbl;
                                    if (KnownBadItems.TryGetValue(iid, out badLbl)) {
                                        bool undeadOk = badLbl.Contains("Undead-only trinket") && (
                                            snap.Encounter.IndexOf("Gharalis", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            snap.Encounter.IndexOf("Kathris", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            snap.Encounter.IndexOf("Ancient of Decay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            snap.Encounter.IndexOf("Time-Lost", StringComparison.OrdinalIgnoreCase) >= 0);
                                        if (!undeadOk) currentPull.BadGearErrors.Add(r.Name + ": " + badLbl);
                                    } else if (ilvl > 0 && ilvl < 48 && s != 3 && s != 18 && s != 17 && !LowIlvlWhitelist.Contains(iid)) {
                                        currentPull.BadGearErrors.Add(r.Name + ": " + LocalGameData.GetItemName(iid) + " (iLvl " + ilvl + ")");
                                    }
                                }
                            }

                            // Detect active Sharpening Stones / Weightstones on MainHand (15) & OffHand (16) via tempEnchantId (1 per weapon per 30 min)
                            if ((s == 15 || s == 16) && tempEnch > 0 && iid > 0) {
                                string stoneSpell;
                                if (tempEnchToSpell.TryGetValue(tempEnch, out stoneSpell) && pullTime != DateTime.MinValue) {
                                    string tKey = s + "|" + stoneSpell;
                                    DateTime lastCastT, lastSlotT;
                                    bool recentCast = r.LastTempCredited.TryGetValue("cast|" + stoneSpell, out lastCastT) && (pullTime - lastCastT).TotalMinutes < 28;
                                    bool recentSlot = r.LastTempCredited.TryGetValue(tKey, out lastSlotT) && (pullTime - lastSlotT).TotalMinutes < 28;
                                    if (!recentCast && !recentSlot) {
                                        r.LastTempCredited[tKey] = pullTime;
                                        if (!r.SpellCounts.ContainsKey(stoneSpell)) r.SpellCounts[stoneSpell] = 0;
                                        r.SpellCounts[stoneSpell]++;
                                    }
                                }
                            }
                        }
                        r.PullSnapshots.Add(snap);
                    }
                }
            }
        }

        // Build final results
        foreach (var r in raiders.Values) {
            DetectClassRole(r);
            if (r.ClassName == "Hunter" && ammoMode != "None") {
                int autoShots = rangeHits.ContainsKey(r.Guid) ? rangeHits[r.Guid] : 0;
                int abilShots = 0;
                foreach (var kv in r.AllSpells) {
                    if ((kv.Key.Contains("Shot") || kv.Key.Contains("Sting")) && kv.Key != "Auto Shot") abilShots += kv.Value;
                }
                r.HunterShots = autoShots + abilShots;
            }

            long tot = 0, flk = 0, elx = 0, pot = 0, msc = 0;
            int totalPotCasts = 0;
            var consumeDetails = new List<ConsumeDetail>();
            foreach (var kv in r.SpellCounts) {
                var def = spellMap[kv.Key];
                long unit = unitPrices[kv.Key];
                long c = kv.Value * unit;
                tot += c;
                if (def.Category == "Flask") flk += c;
                else if (def.Category == "Elixir") elx += c;
                else if (def.Category == "Potion") { pot += c; totalPotCasts += kv.Value; }
                else msc += c;
                consumeDetails.Add(new ConsumeDetail {
                    Name = def.Name, Category = def.Category, Count = kv.Value,
                    UnitCopper = unit, TotalCopper = c, TotalG = Math.Round(c / 10000.0, 2)
                });
            }
            if (r.HunterShots > 0 && ammoPrice > 0) {
                long ac = r.HunterShots * ammoPrice;
                tot += ac; msc += ac;
                consumeDetails.Add(new ConsumeDetail {
                    Name = ammoLabel, Category = "Ammo", Count = r.HunterShots,
                    UnitCopper = ammoPrice, TotalCopper = ac, TotalG = Math.Round(ac / 10000.0, 2)
                });
            }
            consumeDetails.Sort((a, b) => b.TotalCopper.CompareTo(a.TotalCopper));
            foreach (var cd in consumeDetails) cd.Pct = tot > 0 ? Math.Round(cd.TotalCopper * 100.0 / tot, 1) : 0;
            var top3 = consumeDetails.Take(3).Select(x => x.Count + "x " + x.Name).ToArray();

            string baseRole = r.Role.StartsWith("Healer") ? "Healers"
                            : r.Role.StartsWith("Tank") ? "Tanks"
                            : r.Role.StartsWith("Melee") ? "Melee DPS" : "Ranged DPS";

            // Role-aware core enchant slots: Back (Cloak) only matters for Melee DPS, Hunters, and Tanks (P1 casters/healers have no SP/Heal cloak enchant)
            bool backIsCore = (baseRole == "Tanks" || baseRole == "Melee DPS" || r.ClassName == "Hunter");
            int[] roleCoreSlots = backIsCore ? new int[] { 4, 7, 8, 9, 14, 15 } : new int[] { 4, 7, 8, 9, 15 };

            // Separate Main Spec pulls from Flex / Offspec pulls (>= 4 core gear slots changed from most-common set)
            int[] setCheckSlots = { 0, 2, 4, 5, 6, 7, 8, 9, 14, 15 };
            var mainSetIds = new Dictionary<int, int>();
            foreach (int s in setCheckSlots) {
                var freq = new Dictionary<int, int>();
                foreach (var snap in r.PullSnapshots) {
                    int id = snap.ItemIds[s];
                    if (id <= 0) continue;
                    if (!freq.ContainsKey(id)) freq[id] = 0;
                    freq[id]++;
                }
                int bestId = 0, bestCnt = 0;
                foreach (var kv in freq) if (kv.Value > bestCnt) { bestCnt = kv.Value; bestId = kv.Key; }
                mainSetIds[s] = bestId;
            }
            var mainSnaps = new List<PullGearSnapshot>();
            var flexSnaps = new List<PullGearSnapshot>();
            foreach (var snap in r.PullSnapshots) {
                int diff = 0;
                foreach (int s in setCheckSlots) {
                    if (mainSetIds[s] > 0 && snap.ItemIds[s] != mainSetIds[s]) diff++;
                }
                snap.IsFlex = (diff >= 4);
                if (snap.IsFlex) flexSnaps.Add(snap); else mainSnaps.Add(snap);
            }

            // Evaluate Main Spec & Flex Spec independently!
            HashSet<string> mainMissCore, mainMissHL, flexMissCore, flexMissHL;
            Dictionary<string, HashSet<string>> mainBadEvents, flexBadEvents;
            int mainBadPulls, flexBadPulls;
            var gearDetails = EvaluateSpecGear(mainSnaps, slotNames, roleCoreSlots, headLegSlots, requiredSlots, backIsCore, out mainMissCore, out mainMissHL, out mainBadEvents, out mainBadPulls);
            var flexGearDetails = EvaluateSpecGear(flexSnaps, slotNames, new int[] { 4, 7, 8, 9, 15 }, headLegSlots, requiredSlots, false, out flexMissCore, out flexMissHL, out flexBadEvents, out flexBadPulls);

            // Build Main Spec Hygiene summary
            var enchList = new List<string>();
            foreach (var s in mainMissCore) enchList.Add(s);
            foreach (var s in mainMissHL) enchList.Add(s + "*");
            string missEnchStr = enchList.Count > 0 ? string.Join(", ", enchList) : "None";

            var badParts = new List<string>();
            foreach (var kv in mainBadEvents) badParts.Add(kv.Key + " (" + string.Join("/", kv.Value.Take(2)) + ")");
            string badGearStr = badParts.Count > 0 ? string.Join("; ", badParts) : "None";

            // Build Flex / Offspec summary (reported separately, never tanks Main Spec grade!)
            string flexEncStr = "";
            string flexGrade = "—";
            string flexSummary = "—";
            if (flexSnaps.Count > 0) {
                var encList = flexSnaps.Select(x => x.Encounter).Distinct().Take(2).ToList();
                flexEncStr = string.Join("/", encList);
                var fParts = new List<string>();
                fParts.Add(flexSnaps.Count + "p (" + flexEncStr + ")");
                var fEnch = new List<string>();
                foreach (var s in flexMissCore) fEnch.Add(s);
                foreach (var s in flexMissHL) fEnch.Add(s + "*");
                if (fEnch.Count > 0) fParts.Add("Unench: " + string.Join(", ", fEnch));
                var fBad = new List<string>();
                foreach (var kv in flexBadEvents) fBad.Add(kv.Key);
                if (fBad.Count > 0) fParts.Add("Flag: " + string.Join("; ", fBad));
                int fScore = (flexMissCore.Count * 2) + flexMissHL.Count + (flexBadPulls > 0 ? 4 : 0);
                flexGrade = fScore == 0 ? "A+ Clean" : fScore <= 4 ? "B Minor" : "C Offspec";
                if (fEnch.Count == 0 && fBad.Count == 0) fParts.Add("Clean!");
                flexSummary = string.Join(" | ", fParts);
            }

            // Weighted Main Spec Issue Score: core missing enchant = 2, head/leg = 1, bad gear pull = 2, unflasked pull = 2, no-def death = 1, 0 potions all night = 3
            int score = (mainMissCore.Count * 2)
                      + mainMissHL.Count
                      + (mainBadPulls > 0 ? 3 + Math.Min(mainBadPulls, 5) : 0)
                      + (r.UnflaskedPulls * 2)
                      + r.NoDefDeaths
                      + (totalPotCasts == 0 && r.Pulls >= 5 ? 3 : 0);

            string grade = score == 0 ? "A+ Clean" : score <= 3 ? "A Good" : score <= 7 ? "B Minor" : score <= 14 ? "C Review" : "D Needs Fix";

            double totG = Math.Round(tot / 10000.0, 1);
            summary.Rows.Add(new RaiderResult {
                Name = r.Name, ClassName = r.ClassName, Role = r.Role, BaseRole = baseRole,
                Pulls = r.Pulls, MainPulls = mainSnaps.Count, TotalG = totG,
                PerPullG = r.Pulls > 0 ? Math.Round(totG / r.Pulls, 1) : 0,
                FlaskG = Math.Round(flk / 10000.0, 1), ElixirG = Math.Round(elx / 10000.0, 1),
                PotionG = Math.Round(pot / 10000.0, 1), MiscG = Math.Round(msc / 10000.0, 1),
                TopItems = string.Join(", ", top3),
                IssueScore = score, Grade = grade,
                MissingEnchCount = mainMissCore.Count + mainMissHL.Count,
                MissingEnchants = missEnchStr,
                BadGearPulls = mainBadPulls, BadGearNotes = badGearStr,
                UnflaskedPulls = r.UnflaskedPulls, NoElixirPulls = r.NoElixirPulls,
                TotalPotionsUsed = totalPotCasts,
                BossDeaths = r.BossDeaths, FirstDeaths = r.FirstDeaths, NoDefDeaths = r.NoDefDeaths,
                FlexPulls = flexSnaps.Count, FlexEncounters = flexEncStr, FlexGrade = flexGrade, FlexSummary = flexSummary,
                Consumes = consumeDetails, GearSlots = gearDetails, FlexGearSlots = flexGearDetails,
                UnflaskedEncounters = r.UnflaskedEncounters, NoDefDeathEncounters = r.NoDefDeathEncounters
            });

            if (mainMissCore.Count > 0) summary.TotalMissingEnchRaiders++;
            summary.TotalBadGearPulls += mainBadPulls;
            summary.TotalUnflaskedPulls += r.UnflaskedPulls;
            summary.TotalNoDefDeaths += r.NoDefDeaths;
        }

        summary.Rows.Sort((a, b) => b.TotalG.CompareTo(a.TotalG));
        for (int i = 0; i < summary.Rows.Count; i++) summary.Rows[i].Rank = i + 1;
        summary.GuildTotalG = Math.Round(summary.Rows.Sum(x => x.TotalG), 1);

        // Build Per-Boss & Per-Pull Breakdown (pure gold + plain-English errors for non-sweats!)
        var bossOrder = new List<string>();
        var pullsByBoss = new Dictionary<string, List<InternalPull>>();
        foreach (var pl in allPulls) {
            if (!pullsByBoss.ContainsKey(pl.BossName)) {
                bossOrder.Add(pl.BossName);
                pullsByBoss[pl.BossName] = new List<InternalPull>();
            }
            pullsByBoss[pl.BossName].Add(pl);
        }

        double sumBossG = 0;
        int bOrd = 0;
        foreach (string bName in bossOrder) {
            bOrd++;
            var pList = pullsByBoss[bName];
            var br = new BossAuditResult {
                Order = bOrd, BossName = bName, Pulls = pList.Count,
                Killed = pList.Any(x => x.Killed),
                Wipes = pList.Count(x => x.Ended && !x.Killed),
                TotalDurationSec = pList.Sum(x => x.DurationSec)
            };
            br.DurationLabel = FormatDurationSec(br.TotalDurationSec);
            int killCnt = pList.Count(x => x.Killed);
            if (killCnt > 1 && br.Wipes == 0) br.ResultLabel = killCnt + " Kills (Splits)";
            else if (killCnt > 1) br.ResultLabel = killCnt + " Kills (" + br.Wipes + "w)";
            else if (br.Killed && br.Wipes == 0) br.ResultLabel = "Kill (1-shot)";
            else if (br.Killed) br.ResultLabel = "Kill (" + br.Wipes + "w)";
            else if (br.Wipes > 0) br.ResultLabel = br.Wipes + (br.Wipes == 1 ? " Wipe" : " Wipes");
            else br.ResultLabel = "In Progress";

            var raiderBossCasts = new Dictionary<string, Dictionary<string, int>>();
            var raiderBossShots = new Dictionary<string, int>();
            var raiderBossPulls = new Dictionary<string, int>();
            var raiderBossDeaths = new Dictionary<string, int>();
            var bossUnflaskedNames = new HashSet<string>();
            var bossBadGearList = new List<string>();
            var bossNoDefList = new List<string>();
            long bossCopper = 0;

            foreach (var pl in pList) {
                long pullCopper = 0;
                int pullPots = 0;
                foreach (var g in pl.Participants) {
                    if (!raiderBossPulls.ContainsKey(g)) raiderBossPulls[g] = 0;
                    raiderBossPulls[g]++;
                }
                foreach (var rkv in pl.RaiderCasts) {
                    string g = rkv.Key;
                    if (!raiderBossCasts.ContainsKey(g)) raiderBossCasts[g] = new Dictionary<string, int>();
                    foreach (var skv in rkv.Value) {
                        if (!spellMap.ContainsKey(skv.Key)) continue;
                        long c = skv.Value * unitPrices[skv.Key];
                        pullCopper += c;
                        if (spellMap[skv.Key].Category == "Potion") pullPots += skv.Value;
                        if (!raiderBossCasts[g].ContainsKey(skv.Key)) raiderBossCasts[g][skv.Key] = 0;
                        raiderBossCasts[g][skv.Key] += skv.Value;
                    }
                }
                foreach (var skv in pl.RaiderShots) {
                    InternalRaider ir;
                    if (ammoPrice > 0 && raiders.TryGetValue(skv.Key, out ir) && ir.ClassName == "Hunter") {
                        pullCopper += skv.Value * ammoPrice;
                        if (!raiderBossShots.ContainsKey(skv.Key)) raiderBossShots[skv.Key] = 0;
                        raiderBossShots[skv.Key] += skv.Value;
                    }
                }
                foreach (var dkv in pl.RaiderDeaths) {
                    if (!raiderBossDeaths.ContainsKey(dkv.Key)) raiderBossDeaths[dkv.Key] = 0;
                    raiderBossDeaths[dkv.Key] += dkv.Value;
                }

                bossCopper += pullCopper;
                br.PotsUsed += pullPots;
                br.Deaths += pl.Deaths;
                br.NoDefDeaths += pl.NoDefDeaths;
                br.UnflaskedPulls += pl.UnflaskedGuids.Count;
                if (pl.BadGearErrors.Count > 0) br.BadGearPulls++;

                var pullErrs = new List<string>();
                if (pl.UnflaskedGuids.Count > 0) {
                    var uNames = pl.UnflaskedGuids.Select(g => raiders.ContainsKey(g) ? raiders[g].Name : g).Distinct().ToList();
                    foreach (var un in uNames) bossUnflaskedNames.Add(un);
                    pullErrs.Add("No Flask: " + string.Join(", ", uNames));
                }
                foreach (var bg in pl.BadGearErrors.Distinct()) { pullErrs.Add("Bad Gear — " + bg); if (!bossBadGearList.Contains(bg)) bossBadGearList.Add(bg); }
                foreach (var nd in pl.NoDefErrors) { pullErrs.Add("No-Def Death — " + nd); bossNoDefList.Add(nd); }

                br.PullDetails.Add(new BossPullDetail {
                    PullNum = pl.PullNumForBoss,
                    GroupTag = pl.GroupTag ?? "",
                    StartTimeLabel = pl.StartTime != DateTime.MinValue ? pl.StartTime.ToString("h:mm tt") : "",
                    Outcome = pl.Killed ? "Kill" : (pl.Ended ? "Wipe" : "Live"),
                    DurationSec = pl.DurationSec,
                    DurationLabel = FormatDurationSec(pl.DurationSec),
                    TotalG = Math.Round(pullCopper / 10000.0, 1),
                    PotsUsed = pullPots,
                    Deaths = pl.Deaths,
                    NoDefDeaths = pl.NoDefDeaths,
                    Errors = pullErrs,
                    ErrorSummary = pullErrs.Count > 0 ? string.Join("  |  ", pullErrs) : "Clean"
                });
            }

            br.TotalG = Math.Round(bossCopper / 10000.0, 1);
            br.PerPullG = br.Pulls > 0 ? Math.Round(br.TotalG / br.Pulls, 1) : 0;
            sumBossG += br.TotalG;

            var bErrParts = new List<string>();
            if (bossBadGearList.Count > 0) bErrParts.Add("Gear: " + string.Join("; ", bossBadGearList.Take(2)));
            if (bossUnflaskedNames.Count > 0) bErrParts.Add("No Flask: " + string.Join(", ", bossUnflaskedNames.Take(4)));
            if (bossNoDefList.Count > 0) bErrParts.Add("No-Def Death: " + string.Join(", ", bossNoDefList.Take(2)));
            br.ErrorSummary = bErrParts.Count > 0 ? string.Join("  |  ", bErrParts) : "Clean";

            // Per-raider spend on this boss
            var allBossGuids = new HashSet<string>(raiderBossPulls.Keys);
            foreach (var g in raiderBossCasts.Keys) allBossGuids.Add(g);
            foreach (var g in allBossGuids) {
                InternalRaider ir;
                if (!raiders.TryGetValue(g, out ir)) continue;
                long rc = 0;
                int rpots = 0;
                var itemsUsed = new List<KeyValuePair<string, long>>();
                Dictionary<string, int> casts;
                if (raiderBossCasts.TryGetValue(g, out casts)) {
                    foreach (var skv in casts) {
                        long c = skv.Value * unitPrices[skv.Key];
                        rc += c;
                        if (spellMap[skv.Key].Category == "Potion") rpots += skv.Value;
                        itemsUsed.Add(new KeyValuePair<string, long>(skv.Value + "x " + spellMap[skv.Key].Name, c));
                    }
                }
                int rshots;
                if (ammoPrice > 0 && ir.ClassName == "Hunter" && raiderBossShots.TryGetValue(g, out rshots) && rshots > 0) {
                    long ac = rshots * ammoPrice;
                    rc += ac;
                    itemsUsed.Add(new KeyValuePair<string, long>(rshots + "x " + ammoLabel, ac));
                }
                itemsUsed.Sort((a, b) => b.Value.CompareTo(a.Value));
                int rPulls = raiderBossPulls.ContainsKey(g) ? raiderBossPulls[g] : br.Pulls;
                double rTotG = Math.Round(rc / 10000.0, 1);
                br.RaiderSpends.Add(new BossRaiderSpend {
                    Name = ir.Name, ClassName = ir.ClassName, Role = ir.Role,
                    Pulls = rPulls, TotalG = rTotG,
                    PerPullG = rPulls > 0 ? Math.Round(rTotG / rPulls, 1) : 0,
                    PotsUsed = rpots,
                    Deaths = raiderBossDeaths.ContainsKey(g) ? raiderBossDeaths[g] : 0,
                    TopConsumes = itemsUsed.Count > 0 ? string.Join(", ", itemsUsed.Take(4).Select(x => x.Key)) : "—"
                });
            }
            br.RaiderSpends.Sort((a, b) => b.TotalG.CompareTo(a.TotalG));
            summary.Bosses.Add(br);
        }

        // Reconciling row for Pre-Raid Flasks, Elixirs, Oils & Between-Boss Trash Consumes (>90s before pulls)
        double nonBossG = Math.Round(Math.Max(0, summary.GuildTotalG - sumBossG), 1);
        if (summary.Bosses.Count > 0 && nonBossG > 0.1) {
            var prepRow = new BossAuditResult {
                Order = bOrd + 1,
                BossName = "[Pre-Raid Flasks, Elixirs & Between-Boss Trash]",
                IsBetweenBossRow = true,
                Pulls = summary.TotalPulls,
                ResultLabel = "Raid-Wide Buffs",
                DurationLabel = "—",
                TotalG = nonBossG,
                PerPullG = summary.TotalPulls > 0 ? Math.Round(nonBossG / summary.TotalPulls, 1) : 0,
                ErrorSummary = "Long-duration flasks, pre-raid elixirs, oils/stones & trash consumes (>90s before pull)"
            };
            prepRow.PullDetails.Add(new BossPullDetail {
                PullNum = 0, StartTimeLabel = "Raid-Wide", Outcome = "Buffs", DurationLabel = "—",
                TotalG = nonBossG, ErrorSummary = "Flasks, elixirs, weapon stones/oils, and trash consumes popped outside the 90s pre-pull / boss fight window."
            });
            summary.Bosses.Add(prepRow);
        }

        // Compute human-readable Raid Date & Duration labels
        if (summary.FirstEventTime != DateTime.MinValue) {
            summary.RaidDateLabel = summary.FirstEventTime.ToString("ddd, MMM d, yyyy");
            if (summary.LastEventTime > summary.FirstEventTime) {
                var span = summary.LastEventTime - summary.FirstEventTime;
                if (span.TotalHours >= 1.0)
                    summary.DurationLabel = string.Format("{0}h {1:00}m", (int)span.TotalHours, span.Minutes);
                else if (span.TotalMinutes >= 1.0)
                    summary.DurationLabel = string.Format("{0}m {1:00}s", (int)span.TotalMinutes, span.Seconds);
                else
                    summary.DurationLabel = string.Format("{0}s", Math.Max(1, (int)span.TotalSeconds));
                summary.TimeRangeLabel = string.Format("{0} – {1}", summary.FirstEventTime.ToString("h:mm tt"), summary.LastEventTime.ToString("h:mm tt"));
            } else {
                summary.DurationLabel = "1 pull";
                summary.TimeRangeLabel = summary.FirstEventTime.ToString("h:mm tt");
            }
        } else {
            try {
                DateTime ft = File.GetCreationTime(logPath);
                summary.RaidDateLabel = ft.ToString("ddd, MMM d, yyyy");
            } catch { }
        }
        return summary;
    }

    private static List<GearSlotDetail> EvaluateSpecGear(
        List<PullGearSnapshot> snaps, string[] slotNames, int[] coreSlots, int[] headLegSlots, int[] requiredSlots, bool backIsCore,
        out HashSet<string> missCore, out HashSet<string> missHL, out Dictionary<string, HashSet<string>> badEvents, out int badPullCount)
    {
        missCore = new HashSet<string>();
        missHL = new HashSet<string>();
        badEvents = new Dictionary<string, HashSet<string>>();
        badPullCount = 0;
        var result = new List<GearSlotDetail>();
        if (snaps.Count == 0) return result;

        var slotObs = new Dictionary<int, Dictionary<string, int>>();
        var slotBadNotes = new Dictionary<int, HashSet<string>>();

        foreach (var snap in snaps) {
            bool badThisPull = false;
            for (int s = 0; s < slotNames.Length; s++) {
                int iid = snap.ItemIds[s];
                int ilvl = snap.ItemLevels[s];
                int perm = snap.PermEnchs[s];
                int temp = snap.TempEnchs[s];

                if (!slotObs.ContainsKey(s)) slotObs[s] = new Dictionary<string, int>();
                string obsKey = iid + "|" + ilvl + "|" + perm + "|" + temp;
                if (!slotObs[s].ContainsKey(obsKey)) slotObs[s][obsKey] = 0;
                slotObs[s][obsKey]++;

                if (iid == 0 && Array.IndexOf(requiredSlots, s) >= 0) {
                    string tag = "EMPTY " + slotNames[s];
                    if (!badEvents.ContainsKey(tag)) badEvents[tag] = new HashSet<string>();
                    badEvents[tag].Add(snap.Encounter);
                    if (!slotBadNotes.ContainsKey(s)) slotBadNotes[s] = new HashSet<string>();
                    slotBadNotes[s].Add("EMPTY on " + snap.Encounter);
                    badThisPull = true;
                    continue;
                }
                if (iid == 0) continue;

                string badLabel;
                if (KnownBadItems.TryGetValue(iid, out badLabel)) {
                    // Seal/Rune of the Dawn are valid on Undead bosses (Gharalis the Abyssal, Kathris the Haunted, Ancient of Decay, Time-Lost Battalion)
                    bool undeadOk = badLabel.Contains("Undead-only trinket") && (
                        snap.Encounter.IndexOf("Gharalis", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        snap.Encounter.IndexOf("Kathris", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        snap.Encounter.IndexOf("Ancient of Decay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        snap.Encounter.IndexOf("Time-Lost", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!undeadOk) {
                        if (!badEvents.ContainsKey(badLabel)) badEvents[badLabel] = new HashSet<string>();
                        badEvents[badLabel].Add(snap.Encounter);
                        if (!slotBadNotes.ContainsKey(s)) slotBadNotes[s] = new HashSet<string>();
                        slotBadNotes[s].Add(badLabel + " on " + snap.Encounter);
                        badThisPull = true;
                    }
                } else if (ilvl > 0 && ilvl < 48 && s != 3 && s != 18 && s != 17 && !LowIlvlWhitelist.Contains(iid)) {
                    string itemNm = LocalGameData.GetItemName(iid);
                    string lbl = itemNm + " [Low iLvl " + ilvl + " < 48]";
                    if (!badEvents.ContainsKey(lbl)) badEvents[lbl] = new HashSet<string>();
                    badEvents[lbl].Add(snap.Encounter);
                    if (!slotBadNotes.ContainsKey(s)) slotBadNotes[s] = new HashSet<string>();
                    slotBadNotes[s].Add(itemNm + " (iLvl " + ilvl + " < 48 raid min) on " + snap.Encounter);
                    badThisPull = true;
                }

                if (perm == 0) {
                    // Tracked per-slot below after identifying primary vs situational (<50%) swap item
                }
            }
            if (badThisPull) badPullCount++;
        }

        int[] displaySlots = { 0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 };
        foreach (int s in displaySlots) {
            Dictionary<string, int> obs;
            if (!slotObs.TryGetValue(s, out obs) || obs.Count == 0) continue;
            var ordered = obs.OrderByDescending(x => x.Value).ToList();
            var primary = ordered[0].Key.Split('|');
            int iid = int.Parse(primary[0]);
            int ilvl = int.Parse(primary[1]);
            int perm = int.Parse(primary[2]);
            int temp = int.Parse(primary[3]);
            if (temp == 0 && (s == 15 || s == 16)) {
                foreach (var kv in ordered) {
                    var pp = kv.Key.Split('|');
                    int t2 = int.Parse(pp[3]);
                    if (t2 > 0) { temp = t2; break; }
                }
            }

            bool isCore = Array.IndexOf(coreSlots, s) >= 0;
            bool isHL = Array.IndexOf(headLegSlots, s) >= 0;
            // Only flag Main Spec missing enchant if the PRIMARY item in this slot is unenchanted (situational <50% swaps like resist cloaks are noted separately!)
            bool primaryMissingCore = isCore && iid > 0 && perm == 0;
            bool primaryMissingHL = isHL && iid > 0 && perm == 0;
            if (primaryMissingCore) missCore.Add(slotNames[s]);
            else if (primaryMissingHL) missHL.Add(slotNames[s]);
            bool hasBad = slotBadNotes.ContainsKey(s) && slotBadNotes[s].Count > 0;

            var altItems = new List<string>();
            var unenchSwaps = new List<string>();
            var seenAltIds = new HashSet<int>();
            for (int k = 1; k < ordered.Count; k++) {
                var ap = ordered[k].Key.Split('|');
                int aid = int.Parse(ap[0]);
                int ailvl = int.Parse(ap[1]);
                if (aid > 0 && aid != iid && seenAltIds.Add(aid)) {
                    string anm = LocalGameData.GetItemName(aid);
                    int altPulls = 0;
                    bool altEverUnench = false;
                    foreach (var o2 in ordered) {
                        var p2 = o2.Key.Split('|');
                        if (int.Parse(p2[0]) == aid) {
                            altPulls += o2.Value;
                            if (int.Parse(p2[2]) == 0) altEverUnench = true;
                        }
                    }
                    if ((isCore || isHL) && altEverUnench) unenchSwaps.Add(anm + " (" + altPulls + "p)");
                    else altItems.Add(anm + " [i" + ailvl + "] (" + altPulls + "p)");
                }
            }

            bool swapMissingOnly = !primaryMissingCore && !primaryMissingHL && unenchSwaps.Count > 0;

            string status = "OK";
            if (hasBad) status = "FLAGGED";
            else if (iid == 0) status = (s == 16 || s == 17) ? "None" : "EMPTY!";
            else if (primaryMissingCore) status = "MISSING CORE ENCHANT";
            else if (primaryMissingHL) status = "MISSING ARCANUM";
            else if (swapMissingOnly) status = "Swap unenchanted";
            else if (s == 14 && perm == 0 && !backIsCore) status = "Optional (+5 Res only)";
            else if (s == 1 && perm == 0) status = "No Neck Ench";
            else if (perm == 0 && !isCore && !isHL) status = "—";

            var notesList = new List<string>();
            if (hasBad) notesList.Add(string.Join("; ", slotBadNotes[s].Take(3)));
            if (unenchSwaps.Count > 0) notesList.Add("Unenchanted swap: " + string.Join(", ", unenchSwaps.Take(2)));
            if (altItems.Count > 0) notesList.Add("Swapped: " + string.Join(", ", altItems.Take(2)));

            string permTxt = perm > 0 ? LocalGameData.GetPermEnchantName(perm, s)
                           : (iid == 0 ? "—" : (isCore || isHL ? "MISSING!" : "None"));
            string tempTxt = temp > 0 ? LocalGameData.GetTempEnchantName(temp) : "";

            result.Add(new GearSlotDetail {
                SlotIndex = s, SlotName = slotNames[s], ItemId = iid,
                ItemName = LocalGameData.GetItemName(iid), ItemLevel = ilvl,
                PermEnchantId = perm, PermEnchantName = permTxt,
                TempEnchantId = temp, TempEnchantName = tempTxt,
                Status = status, Notes = string.Join(" | ", notesList),
                PullsSeen = ordered[0].Value,
                IsMissingCore = primaryMissingCore, IsMissingHeadLeg = primaryMissingHL || swapMissingOnly, IsBad = hasBad
            });
        }
        return result;
    }

    private static int Cnt(InternalRaider r, params string[] names) {
        int s = 0; foreach (var n in names) if (r.AllSpells.ContainsKey(n)) s += r.AllSpells[n]; return s;
    }

    private static void DetectClassRole(InternalRaider r) {
        if (!string.IsNullOrEmpty(r.ExplicitClass)) {
            string ec = r.ExplicitClass;
            r.ClassName = ec;
            if (ec == "Hunter" || ec == "Mage") { r.Role = "Ranged DPS"; return; }
            if (ec == "Rogue") { r.Role = "Melee DPS"; return; }
            if (ec == "Warrior") { r.Role = Cnt(r,"Shield Block","Shield Slam","Revenge","Taunt","Defensive Stance") >= 10 ? "Tank" : "Melee DPS"; return; }
            if (ec == "Warlock") {
                int ot = Cnt(r,"Searing Pain") + (r.SpellCounts.ContainsKey("17626") ? 50 : 0);
                r.Role = ot >= 40 ? "Ranged DPS (Off-Tank)" : "Ranged DPS";
                return;
            }
            if (ec == "Paladin") {
                if (Cnt(r,"Flash of Light","Holy Light","Holy Shock") >= 25) r.Role = "Healer";
                else if (Cnt(r,"Holy Shield","Seal of Fury","Righteous Fury") >= 10) r.Role = "Tank";
                else r.Role = "Melee DPS";
                return;
            }
            if (ec == "Shaman") {
                if (Cnt(r,"Chain Heal","Lesser Healing Wave","Healing Wave","Riptide") >= 25) r.Role = "Healer";
                else if (Cnt(r,"Stormstrike","Maelstrom Ready!","Lava Lash") >= 15) r.Role = "Melee DPS (Enh)";
                else r.Role = "Ranged DPS (Ele)";
                return;
            }
            if (ec == "Priest") {
                r.Role = Cnt(r,"Mind Flay","Mind Blast","Shadow Word: Pain","Shadow Word: Death","Shadowform") > Cnt(r,"Renew","Flash Heal","Greater Heal","Prayer of Mending","Prayer of Healing") ? "Ranged DPS (Shadow)" : "Healer";
                return;
            }
            if (ec == "Druid") {
                int bear = Cnt(r,"Maul","Swipe","Lacerate","Growl","Mangle (Bear)");
                int cat = Cnt(r,"Shred","Ferocious Bite","Rip","Rake","Mangle (Cat)");
                int boom = Cnt(r,"Starfire","Wrath","Moonfire","Insect Swarm");
                int heal = Cnt(r,"Rejuvenation","Regrowth","Healing Touch","Swiftmend","Wild Growth","Lifebloom");
                if (bear >= 20) r.Role = "Tank";
                else if (cat >= 20) r.Role = "Melee DPS (Feral)";
                else if (heal > boom * 3) r.Role = "Healer";
                else if (boom >= 20 && heal >= 20) r.Role = "Ranged DPS (Flex Heal)";
                else if (boom > heal) r.Role = "Ranged DPS (Balance)";
                else r.Role = "Healer";
                return;
            }
        }
        if (Cnt(r,"Auto Shot","Arcane Shot","Aimed Shot","Serpent Sting","Multi-Shot") >= 15) { r.ClassName="Hunter"; r.Role="Ranged DPS"; return; }
        if (Cnt(r,"Hemorrhage","Sinister Strike","Backstab","Eviscerate","Rupture","Garrote","Shank") >= 15) { r.ClassName="Rogue"; r.Role="Melee DPS"; return; }
        if (Cnt(r,"Heroic Strike","Bloodthirst","Whirlwind","Mortal Strike","Shield Slam","Sunder Armor","Revenge") >= 15) {
            r.ClassName="Warrior";
            r.Role = Cnt(r,"Shield Block","Shield Slam","Revenge","Taunt","Defensive Stance") >= 15 ? "Tank" : "Melee DPS";
            return;
        }
        if (Cnt(r,"Corruption","Shadow Bolt","Life Tap","Wrack","Bane of Agony","Immolate","Drain Life") >= 15) {
            r.ClassName="Warlock";
            int ot = Cnt(r,"Searing Pain") + (r.SpellCounts.ContainsKey("17626") ? 50 : 0);
            r.Role = ot >= 40 ? "Ranged DPS (Off-Tank)" : "Ranged DPS";
            return;
        }
        if (Cnt(r,"Arcane Missiles","Fireball","Frostbolt","Arcane Blast","Scorch","Fire Blast") >= 15) { r.ClassName="Mage"; r.Role="Ranged DPS"; return; }
        if (Cnt(r,"Judgement","Holy Strike","Consecration","Flash of Light","Holy Light","Seal of Command","Seal of Fury") >= 15) {
            r.ClassName="Paladin";
            if (Cnt(r,"Flash of Light","Holy Light","Holy Shock") >= 40) r.Role="Healer";
            else if (Cnt(r,"Holy Shield","Seal of Fury","Righteous Fury") >= 15) r.Role="Tank";
            else r.Role="Melee DPS";
            return;
        }
        if (Cnt(r,"Lightning Bolt","Chain Heal","Stormstrike","Lesser Healing Wave","Riptide","Flame Shock") >= 15) {
            r.ClassName="Shaman";
            if (Cnt(r,"Chain Heal","Lesser Healing Wave","Healing Wave","Riptide") >= 40) r.Role="Healer";
            else if (Cnt(r,"Stormstrike","Maelstrom Ready!") >= 20) r.Role="Melee DPS (Enh)";
            else r.Role="Ranged DPS (Ele)";
            return;
        }
        if (Cnt(r,"Mind Flay","Shadow Word: Pain","Renew","Flash Heal","Greater Heal","Prayer of Mending","Mind Blast") >= 15) {
            r.ClassName="Priest";
            r.Role = Cnt(r,"Mind Flay","Mind Blast","Shadow Word: Pain","Shadow Word: Death","Shadowform") > Cnt(r,"Renew","Flash Heal","Greater Heal","Prayer of Mending","Prayer of Healing") ? "Ranged DPS (Shadow)" : "Healer";
            return;
        }
        if (Cnt(r,"Rejuvenation","Regrowth","Starfire","Wrath","Maul","Swipe","Lacerate","Shred","Moonfire") >= 15) {
            r.ClassName="Druid";
            int bear = Cnt(r,"Maul","Swipe","Lacerate","Growl");
            int cat = Cnt(r,"Shred","Ferocious Bite","Rip","Rake");
            int boom = Cnt(r,"Starfire","Wrath","Moonfire","Insect Swarm");
            int heal = Cnt(r,"Rejuvenation","Regrowth","Healing Touch","Swiftmend","Wild Growth");
            if (bear >= 40) r.Role="Tank";
            else if (cat >= 40) r.Role="Melee DPS (Feral)";
            else if (heal > boom * 3) r.Role="Healer";
            else if (boom >= 40 && heal >= 40) r.Role="Ranged DPS (Flex Heal)";
            else if (boom > heal) r.Role="Ranged DPS (Balance)";
            else r.Role="Healer";
            return;
        }
        r.ClassName="Unknown"; r.Role="Unknown";
    }

    private static string StripRealm(string n) {
        int i = n.IndexOf("-PvP"); if (i > 0) return n.Substring(0, i);
        i = n.IndexOf("-PvE"); if (i > 0) return n.Substring(0, i);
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

public static class ReviewCardRenderer {
    private static readonly Color BgCanvas    = Color.FromArgb(18, 20, 27);
    private static readonly Color CardBg      = Color.FromArgb(28, 31, 41);
    private static readonly Color CardAltRow  = Color.FromArgb(34, 38, 50);
    private static readonly Color CardBorder  = Color.FromArgb(52, 58, 76);
    private static readonly Color TextPrimary = Color.FromArgb(240, 243, 250);
    private static readonly Color TextSub     = Color.FromArgb(156, 165, 184);
    private static readonly Color Gold        = Color.FromArgb(245, 200, 82);
    private static readonly Color GreenOk     = Color.FromArgb(105, 218, 145);
    private static readonly Color CyanAccent  = Color.FromArgb(105, 204, 240);
    private static readonly Color PurpleFlask = Color.FromArgb(186, 142, 255);
    private static readonly Color OrangeWarn  = Color.FromArgb(245, 175, 76);
    private static readonly Color RedBad      = Color.FromArgb(245, 102, 102);
    private static readonly Color FlexBlueBg  = Color.FromArgb(26, 36, 54);
    private static readonly Color FlexBorder  = Color.FromArgb(72, 118, 180);

    private static readonly Dictionary<string, Color> ClassColors = new Dictionary<string, Color> {
        {"Druid",   Color.FromArgb(255, 125, 10)},
        {"Hunter",  Color.FromArgb(171, 212, 115)},
        {"Mage",    Color.FromArgb(105, 204, 240)},
        {"Paladin", Color.FromArgb(245, 140, 186)},
        {"Priest",  Color.FromArgb(245, 245, 245)},
        {"Rogue",   Color.FromArgb(255, 245, 105)},
        {"Shaman",  Color.FromArgb(64, 156, 255)},
        {"Warlock", Color.FromArgb(164, 146, 232)},
        {"Warrior", Color.FromArgb(215, 175, 130)}
    };

    private static GraphicsPath RoundedRect(Rectangle r, int radius) {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static void FillRoundRect(Graphics g, Rectangle r, int radius, Color fill, Color border) {
        using (var path = RoundedRect(r, radius))
        using (var br = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f)) {
            g.FillPath(br, path);
            g.DrawPath(pen, path);
        }
    }

    private static string Trunc(Graphics g, string s, Font f, float maxW) {
        if (string.IsNullOrEmpty(s)) return "";
        if (g.MeasureString(s, f).Width <= maxW) return s;
        string ell = "...";
        int lo = 0, hi = s.Length;
        while (lo < hi) {
            int mid = (lo + hi + 1) / 2;
            if (g.MeasureString(s.Substring(0, mid) + ell, f).Width <= maxW) lo = mid;
            else hi = mid - 1;
        }
        return s.Substring(0, Math.Max(0, lo)) + ell;
    }

    private static List<string> BuildIssueLines(RaiderResult r, List<GearSlotDetail> activeGear) {
        var lines = new List<string>();
        foreach (var gs in activeGear) {
            if (gs.IsBad && !string.IsNullOrEmpty(gs.Notes)) {
                lines.Add("Gear / Trinket [" + gs.SlotName + "]: " + gs.Notes);
            }
        }
        if (r.UnflaskedPulls > 0) {
            string encs = (r.UnflaskedEncounters != null && r.UnflaskedEncounters.Count > 0)
                ? string.Join(", ", r.UnflaskedEncounters.Distinct())
                : (r.UnflaskedPulls + " pull(s)");
            lines.Add(string.Format("Missing Flask ({0}/{1} pulls): {2}", r.UnflaskedPulls, r.Pulls, encs));
        }
        if (!string.IsNullOrEmpty(r.MissingEnchants) && r.MissingEnchants != "None") {
            lines.Add("Missing Main Spec Enchants: " + r.MissingEnchants + (r.MissingEnchants.Contains("*") ? "  (* = Head/Legs Arcanum)" : ""));
        }
        if (r.NoDefDeaths > 0) {
            string encs = (r.NoDefDeathEncounters != null && r.NoDefDeathEncounters.Count > 0)
                ? string.Join(", ", r.NoDefDeathEncounters.Distinct())
                : (r.NoDefDeaths + " pull(s)");
            lines.Add(string.Format("Early No-Defensive Death ({0}): {1} — died in first 3 deaths without Healthstone / Heal Pot / defensive CD", r.NoDefDeaths, encs));
        }
        if (r.TotalPotionsUsed == 0 && r.Pulls >= 3) {
            lines.Add(string.Format("Zero Combat / Mana Potions used across {0} boss pulls", r.Pulls));
        }
        return lines;
    }

    public static Bitmap Render(RaiderResult r, string zoneLabel, string pricingLabel, bool anon, bool showFlexGear, string raidDateLabel = "", string durationLabel = "") {
        int W = 1120;
        int pad = 22;
        int headerH = 88;
        int kpiH = 74;
        int rowH = 26;
        int colHdrH = 34;

        var activeGear = (showFlexGear && r.FlexPulls > 0) ? r.FlexGearSlots : r.GearSlots;
        var visibleGear = activeGear.Where(x => !(x.ItemId == 0 && x.SlotIndex >= 16)).ToList();
        var issueLines = BuildIssueLines(r, activeGear);

        // Measure wrapped height for the dedicated Flagged Issues box so NOTHING ever truncates!
        int issueBoxH = 0;
        var issueHeights = new List<int>();
        if (issueLines.Count > 0) {
            using (var tmpBmp = new Bitmap(10, 10))
            using (var tmpG = Graphics.FromImage(tmpBmp))
            using (var fMeasure = new Font("Segoe UI", 9.5f, FontStyle.Regular)) {
                float textMaxW = W - pad * 2 - 44;
                int sumH = 34; // header padding inside box
                foreach (var ln in issueLines) {
                    SizeF sz = tmpG.MeasureString("•  " + ln, fMeasure, (int)textMaxW);
                    int lh = Math.Max(22, (int)Math.Ceiling(sz.Height) + 5);
                    issueHeights.Add(lh);
                    sumH += lh;
                }
                issueBoxH = sumH + 10;
            }
        }

        int consumeRows = Math.Max(1, r.Consumes.Count);
        int gearRows = Math.Max(1, visibleGear.Count);

        int leftBodyH = colHdrH + 34 + (consumeRows * rowH) + 14; // includes category split bar
        int rightBodyH = colHdrH + (gearRows * rowH) + 14;
        int bodyH = Math.Max(leftBodyH, rightBodyH);
        int flexBoxH = (r.FlexPulls > 0) ? 72 : 0;
        int footerH = 34;

        int H = 6 + pad + headerH + 14 + kpiH + (issueBoxH > 0 ? 14 + issueBoxH : 0) + 16 + bodyH + (flexBoxH > 0 ? 14 + flexBoxH : 0) + 12 + footerH;
        var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);

        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(BgCanvas);

            Color clsColor;
            if (!ClassColors.TryGetValue(r.ClassName, out clsColor)) clsColor = Gold;

            // Top class accent bar
            using (var brTop = new SolidBrush(clsColor)) g.FillRectangle(brTop, 0, 0, W, 6);

            using (var fTitle   = new Font("Segoe UI", 21f, FontStyle.Bold))
            using (var fSub     = new Font("Segoe UI", 10.5f, FontStyle.Regular))
            using (var fGrade   = new Font("Segoe UI", 14f, FontStyle.Bold))
            using (var fKpiLbl  = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var fKpiVal  = new Font("Segoe UI", 16f, FontStyle.Bold))
            using (var fKpiSub  = new Font("Segoe UI", 9f, FontStyle.Regular))
            using (var fSecHdr  = new Font("Segoe UI", 10f, FontStyle.Bold))
            using (var fRow     = new Font("Segoe UI", 9.5f, FontStyle.Regular))
            using (var fRowBold = new Font("Segoe UI", 9.5f, FontStyle.Bold))
            using (var fSmall   = new Font("Segoe UI", 8.5f, FontStyle.Regular))
            using (var fSmallB  = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var brText   = new SolidBrush(TextPrimary))
            using (var brSub    = new SolidBrush(TextSub))
            using (var brGold   = new SolidBrush(Gold))
            using (var brCls    = new SolidBrush(clsColor))
            using (var sfRight  = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            using (var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var sfLeft   = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center }) {

                int y = 6 + pad;

                // 1. Header Card
                var hdrRect = new Rectangle(pad, y, W - pad * 2, headerH);
                FillRoundRect(g, hdrRect, 10, CardBg, CardBorder);

                string displayTitle = anon ? (r.ClassName + " — " + r.Role) : r.Name;
                g.DrawString(displayTitle, fTitle, brCls, hdrRect.X + 18, hdrRect.Y + 11);

                string dateDur = "";
                if (!string.IsNullOrEmpty(raidDateLabel)) dateDur += "  •  " + raidDateLabel;
                if (!string.IsNullOrEmpty(durationLabel)) dateDur += " (" + durationLabel + ")";
                string subLine = anon
                    ? string.Format("{0}{1}  •  {2} Pulls ({3} Main{4})", zoneLabel, dateDur, r.Pulls, r.MainPulls, r.FlexPulls > 0 ? " + " + r.FlexPulls + " Flex" : "")
                    : string.Format("{0} ({1})  •  {2}{3}  •  {4} Pulls ({5} Main{6})", r.ClassName, r.Role, zoneLabel, dateDur, r.Pulls, r.MainPulls, r.FlexPulls > 0 ? " + " + r.FlexPulls + " Flex" : "");
                g.DrawString(subLine, fSub, brSub, hdrRect.X + 20, hdrRect.Y + 52);

                // Grade Pill Badge (Right side)
                Color gradeCol = r.Grade.StartsWith("A") ? GreenOk : r.Grade.StartsWith("B") ? Gold : r.Grade.StartsWith("C") ? OrangeWarn : RedBad;
                Color gradeFill = Color.FromArgb(42, gradeCol.R, gradeCol.G, gradeCol.B);
                var badgeRect = new Rectangle(hdrRect.Right - 196, hdrRect.Y + 18, 178, 52);
                FillRoundRect(g, badgeRect, 8, gradeFill, gradeCol);
                using (var brGrade = new SolidBrush(gradeCol)) {
                    g.DrawString(r.Grade.ToUpper(), fGrade, brGrade, new RectangleF(badgeRect.X, badgeRect.Y + 2, badgeRect.Width, 30), sfCenter);
                    g.DrawString("MAIN SPEC GRADE", fSmallB, brSub, new RectangleF(badgeRect.X, badgeRect.Y + 31, badgeRect.Width, 16), sfCenter);
                }

                y += headerH + 14;

                // 2. 4 KPI Cards Row
                int gap = 12;
                int kpiW = (W - pad * 2 - gap * 3) / 4;
                DrawKpi(g, new Rectangle(pad, y, kpiW, kpiH), "TOTAL CONSUME SPEND",
                    string.Format("{0:0.0}g", r.TotalG), string.Format("{0:0.0}g per pull  •  Rank #{1}", r.PerPullG, r.Rank), Gold, fKpiLbl, fKpiVal, fKpiSub);

                Color flkCol = r.UnflaskedPulls == 0 ? GreenOk : RedBad;
                string flkVal = r.UnflaskedPulls == 0 ? "100% Flasked" : (r.UnflaskedPulls + "/" + r.Pulls + " No-Flask");
                string flkSub = string.Format("No-Elixir: {0}/{1} pulls", r.NoElixirPulls, r.Pulls);
                DrawKpi(g, new Rectangle(pad + (kpiW + gap), y, kpiW, kpiH), "FLASK & ELIXIR UPTIME", flkVal, flkSub, flkCol, fKpiLbl, fKpiVal, fKpiSub);

                Color potCol = r.TotalPotionsUsed == 0 ? OrangeWarn : CyanAccent;
                DrawKpi(g, new Rectangle(pad + (kpiW + gap) * 2, y, kpiW, kpiH), "COMBAT & MANA POTIONS",
                    r.TotalPotionsUsed + " used", string.Format("{0:0.0}g spent on pots", r.PotionG), potCol, fKpiLbl, fKpiVal, fKpiSub);

                Color dthCol = r.NoDefDeaths == 0 ? GreenOk : r.NoDefDeaths <= 2 ? Gold : OrangeWarn;
                DrawKpi(g, new Rectangle(pad + (kpiW + gap) * 3, y, kpiW, kpiH), "BOSS DEATHS",
                    r.BossDeaths + " total", string.Format("{0} first death  •  {1} early no-def", r.FirstDeaths, r.NoDefDeaths), dthCol, fKpiLbl, fKpiVal, fKpiSub);

                y += kpiH + 14;

                // 2b. Dedicated Untruncated Flagged Issues & Action Items Box (when any issues exist)
                if (issueBoxH > 0) {
                    var issRect = new Rectangle(pad, y, W - pad * 2, issueBoxH);
                    bool severe = r.BadGearPulls > 0 || r.UnflaskedPulls > 0 || r.MissingEnchCount > 0;
                    Color issBorder = severe ? RedBad : OrangeWarn;
                    Color issFill = severe ? Color.FromArgb(44, 24, 28) : Color.FromArgb(44, 35, 22);
                    FillRoundRect(g, issRect, 10, issFill, issBorder);
                    using (var brIssHdr = new SolidBrush(issBorder)) {
                        g.DrawString("FLAGGED ISSUES & DETAILS  (FULL BREAKDOWN)", fSmallB, brIssHdr, issRect.X + 16, issRect.Y + 10);
                    }
                    int iy = issRect.Y + 32;
                    for (int i = 0; i < issueLines.Count; i++) {
                        int lh = issueHeights[i];
                        g.DrawString("•  " + issueLines[i], fRow, brText, new RectangleF(issRect.X + 18, iy, issRect.Width - 36, lh));
                        iy += lh;
                    }
                    y += issueBoxH + 16;
                } else {
                    y += 2;
                }

                // 3. Two-Column Body (Left = Consumes, Right = Gear & Enchants)
                int leftW = 418;
                int rightW = W - pad * 2 - leftW - 14;
                var leftCard = new Rectangle(pad, y, leftW, bodyH);
                var rightCard = new Rectangle(pad + leftW + 14, y, rightW, bodyH);
                FillRoundRect(g, leftCard, 10, CardBg, CardBorder);
                FillRoundRect(g, rightCard, 10, CardBg, CardBorder);

                // --- LEFT: Consumes Used ---
                using (var brSecBg = new SolidBrush(Color.FromArgb(35, 39, 52))) {
                    g.FillRectangle(brSecBg, leftCard.X + 1, leftCard.Y + 1, leftCard.Width - 2, colHdrH);
                    g.FillRectangle(brSecBg, rightCard.X + 1, rightCard.Y + 1, rightCard.Width - 2, colHdrH);
                }
                g.DrawString("CONSUMES USED (" + r.Consumes.Count + " TYPES)", fSecHdr, brGold, new RectangleF(leftCard.X + 14, leftCard.Y, leftCard.Width - 28, colHdrH), sfLeft);

                // Mini stacked spend bar (Flask / Elixir / Potion / Misc)
                int barY = leftCard.Y + colHdrH + 8;
                int barX = leftCard.X + 14;
                int barW = leftCard.Width - 28;
                int barH = 8;
                using (var brBgBar = new SolidBrush(Color.FromArgb(20, 22, 30))) g.FillRectangle(brBgBar, barX, barY, barW, barH);
                double sumCat = r.FlaskG + r.ElixirG + r.PotionG + r.MiscG;
                if (sumCat > 0) {
                    int w1 = (int)Math.Round(barW * r.FlaskG / sumCat);
                    int w2 = (int)Math.Round(barW * r.ElixirG / sumCat);
                    int w3 = (int)Math.Round(barW * r.PotionG / sumCat);
                    int w4 = Math.Max(0, barW - w1 - w2 - w3);
                    int cx = barX;
                    using (var b1 = new SolidBrush(PurpleFlask)) { g.FillRectangle(b1, cx, barY, w1, barH); cx += w1; }
                    using (var b2 = new SolidBrush(GreenOk))     { g.FillRectangle(b2, cx, barY, w2, barH); cx += w2; }
                    using (var b3 = new SolidBrush(CyanAccent))  { g.FillRectangle(b3, cx, barY, w3, barH); cx += w3; }
                    using (var b4 = new SolidBrush(Gold))        { g.FillRectangle(b4, cx, barY, w4, barH); }
                }
                string legTxt = string.Format("Flask {0:0}g  •  Elixir {1:0}g  •  Pot {2:0}g  •  Misc {3:0}g", r.FlaskG, r.ElixirG, r.PotionG, r.MiscG);
                g.DrawString(legTxt, fSmall, brSub, barX, barY + 11);

                int cy = leftCard.Y + colHdrH + 34;
                for (int i = 0; i < r.Consumes.Count; i++) {
                    var cd = r.Consumes[i];
                    if (i % 2 == 1) {
                        using (var brAlt = new SolidBrush(CardAltRow)) g.FillRectangle(brAlt, leftCard.X + 2, cy, leftCard.Width - 4, rowH);
                    }
                    Color catCol = cd.Category == "Flask" ? PurpleFlask : cd.Category == "Elixir" ? GreenOk : cd.Category == "Potion" ? CyanAccent : Gold;
                    using (var brDot = new SolidBrush(catCol)) g.FillEllipse(brDot, leftCard.X + 12, cy + 9, 7, 7);

                    string qtyStr = cd.Count + "x";
                    g.DrawString(qtyStr, fRowBold, brText, new RectangleF(leftCard.X + 22, cy, 44, rowH), sfRight);
                    string nm = Trunc(g, cd.Name, fRow, leftCard.Width - 154);
                    g.DrawString(nm, fRow, brText, new RectangleF(leftCard.X + 74, cy, leftCard.Width - 148, rowH), sfLeft);
                    g.DrawString(string.Format("{0:0.0}g", cd.TotalG), fRowBold, brGold, new RectangleF(leftCard.Right - 76, cy, 64, rowH), sfRight);
                    cy += rowH;
                }
                if (r.Consumes.Count == 0) {
                    g.DrawString("No tracked consumes logged.", fRow, brSub, leftCard.X + 14, cy + 4);
                }

                // --- RIGHT: Gear & Enchants ---
                string gearHdr = (showFlexGear && r.FlexPulls > 0)
                    ? string.Format("FLEX / OFFSPEC GEAR & ENCHANTS ({0}p: {1})", r.FlexPulls, r.FlexEncounters)
                    : string.Format("MAIN SPEC GEAR & ENCHANTS ({0} PULLS)", r.MainPulls);
                g.DrawString(gearHdr, fSecHdr, brGold, new RectangleF(rightCard.X + 14, rightCard.Y, rightCard.Width - 28, colHdrH), sfLeft);

                int gy = rightCard.Y + colHdrH + 4;
                for (int i = 0; i < visibleGear.Count; i++) {
                    var gs = visibleGear[i];
                    if (i % 2 == 1) {
                        using (var brAlt = new SolidBrush(CardAltRow)) g.FillRectangle(brAlt, rightCard.X + 2, gy, rightCard.Width - 4, rowH);
                    }
                    // Highlight flagged/missing rows subtly
                    if (gs.IsBad) {
                        using (var brTint = new SolidBrush(Color.FromArgb(40, 245, 90, 90))) g.FillRectangle(brTint, rightCard.X + 2, gy, rightCard.Width - 4, rowH);
                    } else if (gs.IsMissingCore) {
                        using (var brTint = new SolidBrush(Color.FromArgb(30, 245, 165, 65))) g.FillRectangle(brTint, rightCard.X + 2, gy, rightCard.Width - 4, rowH);
                    }

                    g.DrawString(gs.SlotName, fSmallB, brSub, new RectangleF(rightCard.X + 12, gy, 66, rowH), sfLeft);
                    string itemTxt = Trunc(g, gs.ItemName, fRow, 210);
                    g.DrawString(itemTxt, fRow, brText, new RectangleF(rightCard.X + 80, gy, 214, rowH), sfLeft);

                    // Enchant / Status column on the right
                    string rightTxt;
                    Color rightCol = TextSub;
                    Font rightFont = fRow;

                    if (gs.IsBad) {
                        string cleanNote = gs.Notes.Replace(" [Low iLvl ", " (iLvl ").Replace(" < 48]", ")").Replace(" [Undead-only trinket]", " (Undead-only)");
                        rightTxt = "FLAG: " + cleanNote;
                        rightCol = RedBad;
                        rightFont = fRowBold;
                    } else if (gs.IsMissingCore) {
                        rightTxt = "MISSING ENCHANT";
                        rightCol = OrangeWarn;
                        rightFont = fRowBold;
                    } else if (gs.IsMissingHeadLeg) {
                        rightTxt = gs.Status == "MISSING ARCANUM" ? "MISSING ARCANUM" : gs.Notes;
                        rightCol = Gold;
                        rightFont = fRowBold;
                    } else if (gs.PermEnchantId > 0) {
                        rightTxt = gs.PermEnchantName;
                        if (!string.IsNullOrEmpty(gs.TempEnchantName)) rightTxt += "  [" + gs.TempEnchantName + "]";
                        rightCol = GreenOk;
                    } else if (!string.IsNullOrEmpty(gs.TempEnchantName)) {
                        rightTxt = "[" + gs.TempEnchantName + "]";
                        rightCol = CyanAccent;
                    } else if (gs.Status == "Optional (+5 Res only)") {
                        rightTxt = "Optional (+5 Res only)";
                        rightCol = TextSub;
                    } else {
                        rightTxt = "—";
                        rightCol = Color.FromArgb(95, 102, 120);
                    }

                    rightTxt = Trunc(g, rightTxt, rightFont, rightCard.Width - 310);
                    using (var brR = new SolidBrush(rightCol)) {
                        g.DrawString(rightTxt, rightFont, brR, new RectangleF(rightCard.X + 298, gy, rightCard.Width - 308, rowH), sfLeft);
                    }
                    gy += rowH;
                }

                y += bodyH + 14;

                // 4. Optional Flex / Offspec Callout Box (separate from Main Spec Grade)
                if (flexBoxH > 0) {
                    var flexRect = new Rectangle(pad, y, W - pad * 2, flexBoxH);
                    FillRoundRect(g, flexRect, 10, FlexBlueBg, FlexBorder);
                    using (var brFlexTitle = new SolidBrush(CyanAccent)) {
                        g.DrawString("FLEX / OFFSPEC DETECTED  (AUDITED SEPARATELY — DOES NOT AFFECT MAIN SPEC GRADE)", fSmallB, brFlexTitle, flexRect.X + 16, flexRect.Y + 11);
                    }
                    string fLine = Trunc(g, r.FlexSummary, fRowBold, flexRect.Width - 32);
                    g.DrawString(fLine, fRowBold, brText, flexRect.X + 16, flexRect.Y + 36);
                    y += flexBoxH + 12;
                }

                // 5. Footer
                string foot = string.Format("WoW Forever Raid Audit  •  Pricing: {0}  •  Generated {1}", pricingLabel, DateTime.Now.ToString("MMM dd, yyyy"));
                g.DrawString(foot, fSmall, brSub, new RectangleF(pad, y, W - pad * 2, footerH), sfRight);
            }
        }
        return bmp;
    }

    private static void DrawKpi(Graphics g, Rectangle r, string title, string value, string sub, Color valColor, Font fLbl, Font fVal, Font fSub) {
        FillRoundRect(g, r, 8, CardBg, CardBorder);
        using (var brLbl = new SolidBrush(TextSub))
        using (var brVal = new SolidBrush(valColor)) {
            g.DrawString(title, fLbl, brLbl, r.X + 14, r.Y + 9);
            g.DrawString(value, fVal, brVal, r.X + 12, r.Y + 24);
            g.DrawString(sub, fSub, brLbl, r.X + 14, r.Y + 51);
        }
    }
}

public class UpdateInfo {
    public string LatestVersion;
    public string Notes;
    public string ExeUrl;
    public string ItemsUrl;
    public string EnchantsUrl;
    public string ConsumesUrl;
    public bool HasUpdate;
}

public static class AppUpdater {
    public const string AppVersion = "2.1.0";
    public const string RepoSlug   = "ulkdome-bit/wow-forever-raid-audit";
    public const string Branch     = "main";

    private static string ExtractJsonString(string json, string key) {
        var m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        if (!m.Success) return "";
        return m.Groups[1].Value.Replace("\\n", "\n").Replace("\\r", "").Replace("\\\"", "\"").Replace("\\\\", "\\");
    }

    private static Version ParseVer(string v) {
        if (string.IsNullOrEmpty(v)) return new Version(0, 0, 0);
        v = v.Trim().TrimStart('v', 'V');
        Version parsed;
        return Version.TryParse(v, out parsed) ? parsed : new Version(0, 0, 0);
    }

    public static UpdateInfo CheckForUpdate() {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        var cur = ParseVer(AppVersion);
        var info = new UpdateInfo {
            LatestVersion = AppVersion,
            Notes = "",
            ExeUrl = "https://raw.githubusercontent.com/" + RepoSlug + "/" + Branch + "/WowForeverRaidAudit.exe",
            ItemsUrl = "https://raw.githubusercontent.com/" + RepoSlug + "/" + Branch + "/wowf_items.tsv",
            EnchantsUrl = "https://raw.githubusercontent.com/" + RepoSlug + "/" + Branch + "/wowf_enchants.tsv",
            ConsumesUrl = "https://raw.githubusercontent.com/" + RepoSlug + "/" + Branch + "/wowf_consumes.tsv",
            HasUpdate = false
        };

        using (var wc = new WebClient()) {
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "WowForeverRaidAudit/" + AppVersion);

            // 1. Check version.json directly on GitHub main branch (instant updates on git push!)
            try {
                string rawUrl = "https://raw.githubusercontent.com/" + RepoSlug + "/" + Branch + "/version.json?t=" + DateTime.UtcNow.Ticks;
                string json = wc.DownloadString(rawUrl);
                string ver = ExtractJsonString(json, "version");
                if (!string.IsNullOrEmpty(ver)) {
                    info.LatestVersion = ver.TrimStart('v', 'V');
                    info.Notes = ExtractJsonString(json, "notes");
                    string uExe = ExtractJsonString(json, "exe_url");
                    string uItm = ExtractJsonString(json, "items_url");
                    string uEnc = ExtractJsonString(json, "enchants_url");
                    string uCon = ExtractJsonString(json, "consumes_url");
                    if (!string.IsNullOrEmpty(uExe)) info.ExeUrl = uExe;
                    if (!string.IsNullOrEmpty(uItm)) info.ItemsUrl = uItm;
                    if (!string.IsNullOrEmpty(uEnc)) info.EnchantsUrl = uEnc;
                    if (!string.IsNullOrEmpty(uCon)) info.ConsumesUrl = uCon;
                }
            } catch { }

            // 2. Also check latest GitHub Release (if a newer tag exists, prefer it)
            try {
                string relJson = wc.DownloadString("https://api.github.com/repos/" + RepoSlug + "/releases/latest");
                string tag = ExtractJsonString(relJson, "tag_name");
                if (ParseVer(tag) > ParseVer(info.LatestVersion)) {
                    info.LatestVersion = tag.TrimStart('v', 'V');
                    string body = ExtractJsonString(relJson, "body");
                    if (!string.IsNullOrEmpty(body)) info.Notes = body;
                    var mAsset = Regex.Match(relJson, @"""browser_download_url""\s*:\s*""([^""]*WowForeverRaidAudit\.exe)""");
                    if (mAsset.Success) info.ExeUrl = mAsset.Groups[1].Value;
                }
            } catch { }
        }

        info.HasUpdate = ParseVer(info.LatestVersion) > cur;
        return info;
    }

    public static void DownloadAndApplyUpdate(UpdateInfo info) {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        string currentExe = Process.GetCurrentProcess().MainModule.FileName;
        string appDir = Path.GetDirectoryName(currentExe);
        string newExe = currentExe + ".new";

        using (var wc = new WebClient()) {
            wc.Headers.Add("User-Agent", "WowForeverRaidAudit/" + AppVersion);
            byte[] exeBytes = wc.DownloadData(info.ExeUrl + "?t=" + DateTime.UtcNow.Ticks);
            // Validate Windows PE executable magic ("MZ") and reasonable size
            if (exeBytes.Length < 30000 || exeBytes[0] != 0x4D || exeBytes[1] != 0x5A)
                throw new Exception("Downloaded update file is not a valid Windows executable.");
            File.WriteAllBytes(newExe, exeBytes);

            // Refresh bundled DB2 TSVs if available
            try {
                if (!string.IsNullOrEmpty(info.ItemsUrl)) {
                    byte[] ib = wc.DownloadData(info.ItemsUrl + "?t=" + DateTime.UtcNow.Ticks);
                    if (ib.Length > 10000) File.WriteAllBytes(Path.Combine(appDir, "wowf_items.tsv"), ib);
                }
            } catch { }
            try {
                if (!string.IsNullOrEmpty(info.EnchantsUrl)) {
                    byte[] eb = wc.DownloadData(info.EnchantsUrl + "?t=" + DateTime.UtcNow.Ticks);
                    if (eb.Length > 1000) File.WriteAllBytes(Path.Combine(appDir, "wowf_enchants.tsv"), eb);
                }
            } catch { }
            try {
                if (!string.IsNullOrEmpty(info.ConsumesUrl)) {
                    byte[] cb = wc.DownloadData(info.ConsumesUrl + "?t=" + DateTime.UtcNow.Ticks);
                    if (cb.Length > 1000) File.WriteAllBytes(Path.Combine(appDir, "wowf_consumes.tsv"), cb);
                }
            } catch { }
        }

        // Write self-deleting swap & relaunch batch script
        string batPath = Path.Combine(Path.GetTempPath(), "wf_raid_audit_update_" + Process.GetCurrentProcess().Id + ".cmd");
        bool isGitRepo = Directory.Exists(Path.Combine(appDir, ".git"));
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("timeout /t 2 /nobreak >nul");
        sb.AppendLine("move /y \"" + newExe + "\" \"" + currentExe + "\" >nul");
        if (isGitRepo) {
            sb.AppendLine("pushd \"" + appDir + "\"");
            sb.AppendLine("git pull --ff-only >nul 2>&1");
            sb.AppendLine("popd");
        }
        sb.AppendLine("start \"\" \"" + currentExe + "\"");
        sb.AppendLine("del \"%~f0\"");
        File.WriteAllText(batPath, sb.ToString(), Encoding.ASCII);

        var psi = new ProcessStartInfo {
            FileName = "cmd.exe",
            Arguments = "/c \"" + batPath + "\"",
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        Process.Start(psi);
    }
}

public static class InGameAddonSync {
    public const string AddonFolderName = "ForeverRaidAudit";

    private static string EscLua(string s) {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
    }

    public static string GetAddonDir(string referencePath) {
        string root = "";
        if (!string.IsNullOrEmpty(referencePath)) {
            int idx = referencePath.IndexOf("_forever_", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) root = referencePath.Substring(0, idx + "_forever_".Length);
        }
        if (string.IsNullOrEmpty(root)) root = LocalGameData.FindWowForeverRoot();
        if (string.IsNullOrEmpty(root)) return "";
        return Path.Combine(root, @"Interface\AddOns\" + AddonFolderName);
    }

    public static string InstallAddon(string referencePath) {
        string targetDir = GetAddonDir(referencePath);
        if (string.IsNullOrEmpty(targetDir))
            throw new Exception("Could not locate World of Warcraft\\_forever_ folder. Browse to your combat log first.");
        Directory.CreateDirectory(targetDir);

        string localSrc = Path.Combine(LocalGameData.AppDir, @"Addon\" + AddonFolderName);
        string[] files = { "ForeverRaidAudit.toc", "ForeverRaidAudit.lua" };
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;

        foreach (var fn in files) {
            string dest = Path.Combine(targetDir, fn);
            string src = Path.Combine(localSrc, fn);
            if (File.Exists(src)) {
                File.Copy(src, dest, true);
            } else {
                // Fallback: fetch directly from GitHub repo so standalone .exe users can install in 1 click!
                using (var wc = new WebClient()) {
                    wc.Encoding = Encoding.UTF8;
                    wc.Headers.Add("User-Agent", "WowForeverRaidAudit/" + AppUpdater.AppVersion);
                    string url = "https://raw.githubusercontent.com/" + AppUpdater.RepoSlug + "/" + AppUpdater.Branch + "/Addon/" + AddonFolderName + "/" + fn + "?t=" + DateTime.UtcNow.Ticks;
                    File.WriteAllText(dest, wc.DownloadString(url), Encoding.UTF8);
                }
            }
        }

        string livePath = Path.Combine(targetDir, "LiveData.lua");
        if (!File.Exists(livePath)) {
            File.WriteAllText(livePath, "-- Auto-generated by WowForeverRaidAudit.exe\nForeverRaidAudit_LiveData = {}\n", Encoding.UTF8);
        }
        return targetDir;
    }

    public static string ExportLiveData(AuditSummary s, string logPath, string pricingLabel) {
        string targetDir = GetAddonDir(logPath);
        if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir)) return "";

        var sb = new StringBuilder(64 * 1024);
        string zones = (s.ZonesFound != null && s.ZonesFound.Count > 0) ? string.Join(" + ", s.ZonesFound) : "Raid";
        sb.AppendLine("-- Auto-generated live by WowForeverRaidAudit.exe (read by ForeverRaidAudit addon on /reload)");
        sb.AppendLine("ForeverRaidAudit_LiveData = {");
        sb.AppendLine("  updatedAt = \"" + EscLua(DateTime.Now.ToString("HH:mm:ss")) + "\",");
        sb.AppendLine("  raidDate = \"" + EscLua(s.RaidDateLabel ?? "") + "\",");
        sb.AppendLine("  duration = \"" + EscLua(s.DurationLabel ?? "") + "\",");
        sb.AppendLine("  zone = \"" + EscLua(zones) + "\",");
        sb.AppendLine("  logFile = \"" + EscLua(Path.GetFileName(logPath)) + "\",");
        sb.AppendLine("  pricing = \"" + EscLua(pricingLabel) + "\",");
        sb.AppendLine("  pulls = " + s.TotalPulls + ",");
        sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  guildTotalG = {0:0.0},", s.GuildTotalG));
        sb.AppendLine("  missingCoreRaiders = " + s.TotalMissingEnchRaiders + ",");
        sb.AppendLine("  badGearPulls = " + s.TotalBadGearPulls + ",");
        sb.AppendLine("  unflaskedPulls = " + s.TotalUnflaskedPulls + ",");
        sb.AppendLine("  noDefDeaths = " + s.TotalNoDefDeaths + ",");

        sb.AppendLine("  roles = {");
        var roleGroups = s.Rows.GroupBy(r => r.BaseRole)
            .Select(g => new { Role = g.Key, Cnt = g.Count(), Avg = Math.Round(g.Average(x => x.TotalG), 1) })
            .OrderByDescending(x => x.Avg);
        foreach (var rg in roleGroups) {
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "    {{ role = \"{0}\", count = {1}, avg = {2:0.0} }},", EscLua(rg.Role), rg.Cnt, rg.Avg));
        }
        sb.AppendLine("  },");

        sb.AppendLine("  raiders = {");
        foreach (var r in s.Rows) {
            sb.AppendLine("    {");
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "      rank = {0}, name = \"{1}\", cls = \"{2}\", role = \"{3}\", pulls = {4}, mainPulls = {5}, flexPulls = {6},",
                r.Rank, EscLua(r.Name), EscLua(r.ClassName), EscLua(r.Role), r.Pulls, r.MainPulls, r.FlexPulls));
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "      totalG = {0:0.0}, perPullG = {1:0.0}, flaskG = {2:0.0}, elixirG = {3:0.0}, potG = {4:0.0}, miscG = {5:0.0},",
                r.TotalG, r.PerPullG, r.FlaskG, r.ElixirG, r.PotionG, r.MiscG));
            sb.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "      grade = \"{0}\", score = {1}, unflasked = {2}, noElix = {3}, pots = {4}, deaths = {5}, firstDth = {6}, noDefDth = {7},",
                EscLua(r.Grade), r.IssueScore, r.UnflaskedPulls, r.NoElixirPulls, r.TotalPotionsUsed, r.BossDeaths, r.FirstDeaths, r.NoDefDeaths));
            sb.AppendLine(string.Format("      topItems = \"{0}\", missEnch = \"{1}\", badGear = \"{2}\", flexSummary = \"{3}\",",
                EscLua(r.TopItems), EscLua(r.MissingEnchants), EscLua(r.BadGearNotes), r.FlexPulls > 0 ? EscLua(r.FlexSummary) : ""));

            // Full consumes array
            sb.Append("      consumes = { ");
            foreach (var c in r.Consumes) {
                sb.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{{ n = \"{0}\", q = {1}, g = {2:0.0} }}, ", EscLua(c.Name), c.Count, c.TotalG));
            }
            sb.AppendLine("},");

            // Flagged/missing gear slots array (compact & actionable for in-game tooltip)
            sb.Append("      gearFlags = { ");
            foreach (var g in r.GearSlots) {
                if (g.IsBad || g.IsMissingCore || g.IsMissingHeadLeg) {
                    int sev = g.IsBad ? 2 : 1;
                    string msg = g.IsBad ? g.Notes : g.Status;
                    sb.Append(string.Format("{{ slot = \"{0}\", item = \"{1}\", msg = \"{2}\", sev = {3} }}, ",
                        EscLua(g.SlotName), EscLua(g.ItemName), EscLua(msg), sev));
                }
            }
            sb.AppendLine("},");
            sb.AppendLine("    },");
        }
        sb.AppendLine("  },");
        sb.AppendLine("}");

        // Atomic write via temp file so WoW /reload never reads a half-written Lua file
        string livePath = Path.Combine(targetDir, "LiveData.lua");
        string tmpPath = livePath + ".tmp";
        File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(false));
        File.Copy(tmpPath, livePath, true);
        try { File.Delete(tmpPath); } catch { }
        return livePath;
    }
}

public class UnderminePriceResult {
    public Dictionary<string, AuctionatorEntry> Prices = new Dictionary<string, AuctionatorEntry>();
    public string SnapshotIso = "";
    public string LocalSnapshotLabel = "";
    public bool FromCache = false;
    public string Region = "usf";
    public string Ruleset = "pvp-horde";
}

public static class UndermineExchangeClient {
    private static string ConfigPath { get { return Path.Combine(LocalGameData.AppDir, "undermine_config.ini"); } }
    private static readonly Regex rxItemEntry = new Regex("\"(\\d+)\"\\s*:\\s*\\{[^{}]*?\"price\"\\s*:\\s*(\\d+)[^{}]*?\"quantity\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex rxSnapshot = new Regex("\"snapshot\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex rxLastUpd = new Regex("\"lastUpdated\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);

    public static readonly string[] ForeverRegions = new string[] { "usf", "euf", "twf", "krf" };
    public static readonly string[] ForeverRulesets = new string[] {
        "pvp-horde", "pvp-alliance", "pve-horde", "pve-alliance",
        "rp-horde", "rp-alliance", "rppvp-horde", "rppvp-alliance",
        "pvp-neutral", "pve-neutral"
    };

    public static void LoadConfig(out string pricingSource, out string apiKey, out string region, out string ruleset) {
        pricingSource = "Auctionator";
        apiKey = "";
        region = "usf";
        ruleset = "pvp-horde";
        try {
            if (!File.Exists(ConfigPath)) return;
            foreach (var raw in File.ReadAllLines(ConfigPath, Encoding.UTF8)) {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                string k = raw.Substring(0, eq).Trim().ToLowerInvariant();
                string v = raw.Substring(eq + 1).Trim();
                if (k == "pricing_source" && !string.IsNullOrEmpty(v)) pricingSource = v;
                else if (k == "api_key") apiKey = v;
                else if (k == "region" && !string.IsNullOrEmpty(v)) region = v.ToLowerInvariant();
                else if (k == "ruleset" && !string.IsNullOrEmpty(v)) ruleset = v.ToLowerInvariant();
            }
        } catch { }
    }

    public static void SaveConfig(string pricingSource, string apiKey, string region, string ruleset) {
        try {
            var sb = new StringBuilder();
            sb.AppendLine("pricing_source=" + (string.IsNullOrEmpty(pricingSource) ? "Auctionator" : pricingSource.Trim()));
            sb.AppendLine("api_key=" + (apiKey ?? "").Trim());
            sb.AppendLine("region=" + (string.IsNullOrEmpty(region) ? "usf" : region.Trim().ToLowerInvariant()));
            sb.AppendLine("ruleset=" + (string.IsNullOrEmpty(ruleset) ? "pvp-horde" : ruleset.Trim().ToLowerInvariant()));
            File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
        } catch { }
    }

    public static string GetCachePath(string region, string ruleset) {
        string r = string.IsNullOrEmpty(region) ? "usf" : Regex.Replace(region.ToLowerInvariant(), "[^a-z0-9_-]", "");
        string s = string.IsNullOrEmpty(ruleset) ? "pvp-horde" : Regex.Replace(ruleset.ToLowerInvariant(), "[^a-z0-9_-]", "");
        return Path.Combine(LocalGameData.AppDir, "undermine_cache_" + r + "_" + s + ".json");
    }

    public static UnderminePriceResult FetchOrLoadPrices(string apiKey, string region, string ruleset, bool forceRefresh) {
        region = string.IsNullOrEmpty(region) ? "usf" : region.Trim().ToLowerInvariant();
        ruleset = string.IsNullOrEmpty(ruleset) ? "pvp-horde" : ruleset.Trim().ToLowerInvariant();
        string cachePath = GetCachePath(region, ruleset);

        // Use fresh local disk cache (< 45 minutes old) unless caller explicitly requested refresh
        if (!forceRefresh && File.Exists(cachePath)) {
            try {
                var fi = new FileInfo(cachePath);
                if (fi.Length > 100 && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes < 45.0) {
                    string cachedJson = File.ReadAllText(cachePath, Encoding.UTF8);
                    var parsed = ParseItemsJson(cachedJson, region, ruleset, true);
                    if (parsed.Prices.Count > 0) return parsed;
                }
            } catch { }
        }

        if (string.IsNullOrWhiteSpace(apiKey)) {
            throw new Exception("Undermine Exchange API key is missing. Open Settings to paste your free personal key from api.undermine.exchange.");
        }

        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        string url = string.Format("https://api.undermine.exchange/v1/realm/{0}/{1}/items.json", region, ruleset);
        try {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.Headers["Authorization"] = "ApiKey " + apiKey.Trim();
            req.UserAgent = "WowForeverRaidAudit/" + AppUpdater.AppVersion;
            req.Timeout = 25000;
            req.ReadWriteTimeout = 25000;

            string json;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                json = sr.ReadToEnd();
            }

            var result = ParseItemsJson(json, region, ruleset, false);
            if (result.Prices.Count == 0) {
                throw new Exception("Undermine Exchange returned 0 items for " + region + "/" + ruleset + ". Verify the Region & Ruleset slug.");
            }
            try { File.WriteAllText(cachePath, json, Encoding.UTF8); } catch { }
            return result;
        } catch (WebException wex) {
            int code = 0;
            try {
                var hr = wex.Response as HttpWebResponse;
                if (hr != null) code = (int)hr.StatusCode;
            } catch { }

            // On transient error / 429 rate-limit, gracefully fall back to any existing disk cache
            if (code != 401 && code != 403 && !forceRefresh && File.Exists(cachePath)) {
                try {
                    string cachedJson = File.ReadAllText(cachePath, Encoding.UTF8);
                    var fallback = ParseItemsJson(cachedJson, region, ruleset, true);
                    if (fallback.Prices.Count > 0) return fallback;
                } catch { }
            }

            if (code == 401 || code == 403) {
                throw new Exception("Undermine Exchange rejected your API key (HTTP " + code + "). Sign in with Patreon at https://api.undermine.exchange/ and paste your personal key.");
            }
            if (code == 404) {
                throw new Exception("Undermine Exchange realm/ruleset '" + region + "/" + ruleset + "' was not found (HTTP 404).");
            }
            if (code == 429) {
                throw new Exception("Undermine Exchange hourly quota limit reached (HTTP 429). Wait a few minutes or switch back to local Auctionator.lua.");
            }
            throw new Exception("Undermine Exchange request failed: " + wex.Message);
        }
    }

    public static UnderminePriceResult ParseItemsJson(string json, string region, string ruleset, bool fromCache) {
        var res = new UnderminePriceResult { Region = region, Ruleset = ruleset, FromCache = fromCache };
        if (string.IsNullOrEmpty(json)) return res;

        var mSnap = rxSnapshot.Match(json);
        if (!mSnap.Success) mSnap = rxLastUpd.Match(json);
        if (mSnap.Success) {
            res.SnapshotIso = mSnap.Groups[1].Value;
            DateTime dtUtc;
            if (DateTime.TryParse(res.SnapshotIso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out dtUtc)) {
                res.LocalSnapshotLabel = dtUtc.ToLocalTime().ToString("MMM d h:mm tt");
            } else {
                res.LocalSnapshotLabel = res.SnapshotIso;
            }
        }

        int todayDay = Math.Max(1, (int)(DateTime.UtcNow - new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalDays + 1);
        int itemsIdx = json.IndexOf("\"items\"", StringComparison.Ordinal);
        string scanStr = itemsIdx >= 0 ? json.Substring(itemsIdx) : json;

        foreach (Match m in rxItemEntry.Matches(scanStr)) {
            string id = m.Groups[1].Value;
            long price;
            long qty;
            if (!long.TryParse(m.Groups[2].Value, out price) || price <= 0) continue;
            long.TryParse(m.Groups[3].Value, out qty);

            var entry = new AuctionatorEntry {
                Key = id,
                LatestMin = price,
                LatestDay = todayDay,
                LatestAvail = qty
            };
            entry.Low[todayDay] = price;
            entry.High[todayDay] = price;
            entry.Avail[todayDay] = qty;
            res.Prices[id] = entry;
        }
        return res;
    }
}

public static class WarcraftLogsImporter {
    private static string ConfigPath { get { return Path.Combine(LocalGameData.AppDir, "wcl_config.ini"); } }
    public static string ImportsDir { get { return Path.Combine(LocalGameData.AppDir, "wcl_imports"); } }

    public static void LoadCredentials(out string clientId, out string clientSecret, out string subdomain) {
        clientId = ""; clientSecret = ""; subdomain = "forever";
        try {
            if (!File.Exists(ConfigPath)) return;
            foreach (var raw in File.ReadAllLines(ConfigPath, Encoding.UTF8)) {
                int eq = raw.IndexOf('=');
                if (eq <= 0) continue;
                string k = raw.Substring(0, eq).Trim().ToLowerInvariant();
                string v = raw.Substring(eq + 1).Trim();
                if (k == "client_id") clientId = v;
                else if (k == "client_secret") clientSecret = v;
                else if (k == "subdomain" && !string.IsNullOrEmpty(v)) subdomain = v;
            }
        } catch { }
    }

    public static void SaveCredentials(string clientId, string clientSecret, string subdomain) {
        try {
            var sb = new StringBuilder();
            sb.AppendLine("client_id=" + (clientId ?? "").Trim());
            sb.AppendLine("client_secret=" + (clientSecret ?? "").Trim());
            sb.AppendLine("subdomain=" + (string.IsNullOrEmpty(subdomain) ? "forever" : subdomain.Trim()));
            File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
        } catch { }
    }

    public static bool ParseReportInput(string input, string defaultSub, out string subdomain, out string code) {
        subdomain = string.IsNullOrEmpty(defaultSub) ? "forever" : defaultSub;
        code = "";
        if (string.IsNullOrEmpty(input)) return false;
        string s = input.Trim();
        var mUrl = Regex.Match(s, @"https?://([a-z0-9-]+)\.warcraftlogs\.com/reports/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (mUrl.Success) {
            subdomain = mUrl.Groups[1].Value.ToLowerInvariant();
            code = mUrl.Groups[2].Value;
            return true;
        }
        var mRel = Regex.Match(s, @"reports/([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (mRel.Success) {
            code = mRel.Groups[1].Value;
            return true;
        }
        var mBare = Regex.Match(s, @"^[A-Za-z0-9]{8,24}$");
        if (mBare.Success) {
            code = s;
            return true;
        }
        return false;
    }

    private static Dictionary<string, object> DeserializeDict(string json) {
        var jss = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        return jss.DeserializeObject(json) as Dictionary<string, object>;
    }

    private static string GetStr(Dictionary<string, object> d, string key, string def = "") {
        object v;
        if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
        return def;
    }

    private static long GetLong(Dictionary<string, object> d, string key, long def = 0) {
        object v;
        if (d != null && d.TryGetValue(key, out v) && v != null) {
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            if (v is double) return (long)(double)v;
            if (v is decimal) return (long)(decimal)v;
            long p;
            if (long.TryParse(v.ToString(), out p)) return p;
        }
        return def;
    }

    private static bool GetBool(Dictionary<string, object> d, string key, bool def = false) {
        object v;
        if (d != null && d.TryGetValue(key, out v) && v is bool) return (bool)v;
        return def;
    }

    private static string GetAccessToken(string clientId, string clientSecret) {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        var req = (HttpWebRequest)WebRequest.Create("https://www.warcraftlogs.com/oauth/token");
        req.Method = "POST";
        req.ContentType = "application/x-www-form-urlencoded";
        req.UserAgent = "WowForeverRaidAudit/" + AppUpdater.AppVersion;
        string basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(clientId.Trim() + ":" + clientSecret.Trim()));
        req.Headers.Add("Authorization", "Basic " + basic);
        byte[] body = Encoding.ASCII.GetBytes("grant_type=client_credentials");
        req.ContentLength = body.Length;
        using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
        try {
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                var dict = DeserializeDict(sr.ReadToEnd());
                string tok = GetStr(dict, "access_token");
                if (string.IsNullOrEmpty(tok)) throw new Exception("No access_token returned by WarcraftLogs OAuth.");
                return tok;
            }
        } catch (WebException wex) {
            string errTxt = wex.Message;
            try {
                if (wex.Response != null) using (var sr = new StreamReader(wex.Response.GetResponseStream())) errTxt = sr.ReadToEnd();
            } catch { }
            throw new Exception("WarcraftLogs authentication failed (check Client ID & Secret): " + errTxt);
        }
    }

    private static Dictionary<string, object> GraphQl(string subdomain, string token, string query) {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        string url = "https://" + subdomain + ".warcraftlogs.com/api/v2/client";
        var jss = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        string payload = jss.Serialize(new Dictionary<string, object> { { "query", query } });
        byte[] bytes = Encoding.UTF8.GetBytes(payload);

        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "POST";
        req.ContentType = "application/json";
        req.UserAgent = "WowForeverRaidAudit/" + AppUpdater.AppVersion;
        req.Headers.Add("Authorization", "Bearer " + token);
        req.ContentLength = bytes.Length;
        using (var rs = req.GetRequestStream()) rs.Write(bytes, 0, bytes.Length);
        try {
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                var root = DeserializeDict(sr.ReadToEnd());
                object errs;
                if (root != null && root.TryGetValue("errors", out errs) && errs is object[] && ((object[])errs).Length > 0) {
                    var e0 = ((object[])errs)[0] as Dictionary<string, object>;
                    throw new Exception("WCL GraphQL error: " + GetStr(e0, "message", "Unknown API error"));
                }
                return root;
            }
        } catch (WebException wex) {
            string errTxt = wex.Message;
            try {
                if (wex.Response != null) using (var sr = new StreamReader(wex.Response.GetResponseStream())) errTxt = sr.ReadToEnd();
            } catch { }
            throw new Exception("WCL API request failed (" + url + "): " + errTxt);
        }
    }

    private static List<Dictionary<string, object>> FetchEventsPaged(string subdomain, string token, string code, string dataType, string extraArgs, long startMs, long endMs, Action<string> onProgress, string label) {
        var all = new List<Dictionary<string, object>>();
        long cur = startMs;
        int page = 0;
        while (cur < endMs && page < 60) {
            page++;
            if (onProgress != null) onProgress(string.Format("Fetching {0} (page {1}, {2:N0} events)...", label, page, all.Count));
            string q = string.Format(
                "query {{ reportData {{ report(code: \"{0}\") {{ events(dataType: {1}, startTime: {2}, endTime: {3}, limit: 10000{4}) {{ data nextPageTimestamp }} }} }} }}",
                code, dataType, cur, endMs, extraArgs);
            var root = GraphQl(subdomain, token, q);
            var data = root["data"] as Dictionary<string, object>;
            var rData = data != null ? data["reportData"] as Dictionary<string, object> : null;
            var rep = rData != null ? rData["report"] as Dictionary<string, object> : null;
            var evs = rep != null ? rep["events"] as Dictionary<string, object> : null;
            if (evs == null) break;

            var arr = evs["data"] as object[];
            if (arr != null) {
                foreach (var item in arr) {
                    var d = item as Dictionary<string, object>;
                    if (d != null) all.Add(d);
                }
            }
            long nextTs = GetLong(evs, "nextPageTimestamp", -1);
            if (nextTs <= cur || nextTs < 0) break;
            cur = nextTs;
        }
        return all;
    }

    private static string FormatLogTs(long epochMs) {
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime local = epoch.AddMilliseconds(epochMs).ToLocalTime();
        int offH = (int)TimeZoneInfo.Local.GetUtcOffset(local).TotalHours;
        string tz = offH >= 0 ? ("+" + offH) : offH.ToString();
        return local.ToString("M/d/yyyy HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + tz;
    }

    private static string CleanCsv(string s) {
        return string.IsNullOrEmpty(s) ? "" : s.Replace("\"", "").Replace("\r", "").Replace("\n", " ");
    }

    public class FightSignature {
        public string BossName;
        public long StartMs;
        public long EndMs;
        public HashSet<string> Players = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private class SynthLine {
        public long TsMs;
        public int Priority;
        public string Line;
    }

    private class WclReportBundle {
        public string Code;
        public string Subdomain;
        public long StartMs;
        public string DefaultZone;
        public List<FightSignature> Fights = new List<FightSignature>();
        public List<SynthLine> Lines = new List<SynthLine>();
    }

    private static string StripRealmSimple(string name) {
        if (string.IsNullOrEmpty(name)) return "";
        int i = name.IndexOf("-PvP", StringComparison.OrdinalIgnoreCase);
        if (i > 0) name = name.Substring(0, i);
        i = name.IndexOf("-PvE", StringComparison.OrdinalIgnoreCase);
        if (i > 0) name = name.Substring(0, i);
        return name.Replace("-", "").Replace(" ", "").ToLowerInvariant();
    }

    private static long ParseLogLineEpochMs(string line) {
        int sp = line.IndexOf("  ");
        if (sp < 10) return 0;
        string ts = line.Substring(0, sp);
        int dash = ts.LastIndexOf('-');
        int plus = ts.LastIndexOf('+');
        int cut = Math.Max(dash, plus);
        string core = cut > 10 ? ts.Substring(0, cut) : ts;
        DateTime dt;
        if (!DateTime.TryParse(core, out dt)) return 0;
        var utc = DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();
        return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
    }

    public static List<FightSignature> ScanLocalLogFights(string logPath, out long firstStartMs) {
        firstStartMs = 0;
        var fights = new List<FightSignature>();
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) return fights;

        var guidToName = new Dictionary<string, string>();
        var rawFights = new List<Tuple<FightSignature, HashSet<string>>>();
        Tuple<FightSignature, HashSet<string>> cur = null;

        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                if (line.StartsWith("# SEGMENT_BREAK,")) { cur = null; continue; }
                int sp = line.IndexOf("  ");
                if (sp < 0) continue;
                string rest = line.Substring(sp + 2);
                if (rest.StartsWith("ENCOUNTER_START,")) {
                    long ms = ParseLogLineEpochMs(line);
                    if (firstStartMs == 0 && ms > 0) firstStartMs = ms;
                    int q1 = rest.IndexOf('"');
                    int q2 = q1 >= 0 ? rest.IndexOf('"', q1 + 1) : -1;
                    string bName = (q1 >= 0 && q2 > q1) ? rest.Substring(q1 + 1, q2 - q1 - 1) : "Boss";
                    var fsig = new FightSignature { BossName = bName, StartMs = ms, EndMs = ms };
                    cur = Tuple.Create(fsig, new HashSet<string>());
                    rawFights.Add(cur);
                } else if (rest.StartsWith("ENCOUNTER_END,")) {
                    if (cur != null) {
                        long ms = ParseLogLineEpochMs(line);
                        if (ms > cur.Item1.StartMs) cur.Item1.EndMs = ms;
                        cur = null;
                    }
                } else if (cur != null && rest.StartsWith("COMBATANT_INFO,")) {
                    int c1 = rest.IndexOf(',');
                    int c2 = c1 > 0 ? rest.IndexOf(',', c1 + 1) : -1;
                    if (c2 > c1) cur.Item2.Add(rest.Substring(c1 + 1, c2 - c1 - 1));
                } else if (rest.StartsWith("SPELL_") || rest.StartsWith("SWING_") || rest.StartsWith("RANGE_")) {
                    int c1 = rest.IndexOf(',');
                    int c2 = c1 > 0 ? rest.IndexOf(',', c1 + 1) : -1;
                    if (c2 > c1) {
                        string g = rest.Substring(c1 + 1, c2 - c1 - 1);
                        if (g.StartsWith("Player-") && !guidToName.ContainsKey(g)) {
                            int q1 = rest.IndexOf('"', c2 + 1);
                            int q2 = q1 >= 0 ? rest.IndexOf('"', q1 + 1) : -1;
                            if (q2 > q1) guidToName[g] = StripRealmSimple(rest.Substring(q1 + 1, q2 - q1 - 1));
                        }
                    }
                }
            }
        }
        foreach (var rf in rawFights) {
            foreach (var g in rf.Item2) {
                string nm;
                if (guidToName.TryGetValue(g, out nm) && !string.IsNullOrEmpty(nm)) rf.Item1.Players.Add(nm);
            }
            fights.Add(rf.Item1);
        }
        return fights;
    }

    public static bool IsDuplicateFight(FightSignature candidate, List<FightSignature> existing) {
        foreach (var ex in existing) {
            if (!string.Equals(candidate.BossName, ex.BossName, StringComparison.OrdinalIgnoreCase)) continue;
            if (Math.Abs(candidate.StartMs - ex.StartMs) > 180000) continue; // within 3 min clock skew
            int minRoster = Math.Min(candidate.Players.Count, ex.Players.Count);
            if (minRoster <= 0) return true;
            int shared = 0;
            foreach (var p in candidate.Players) if (ex.Players.Contains(p)) shared++;
            double overlap = (double)shared / minRoster;
            // >= 35% shared players = same 20-man fight logged by 2 people; < 35% = parallel 10-man split!
            if (overlap >= 0.35) return true;
        }
        return false;
    }

    private static WclReportBundle FetchWclReportBundle(string urlOrCode, string fallbackSubdomain, string token, Action<string> onProgress, string prefixLabel) {
        string subdomain, code;
        if (!ParseReportInput(urlOrCode, fallbackSubdomain, out subdomain, out code))
            throw new Exception("Could not recognize WarcraftLogs report URL or code: " + urlOrCode);

        string pfx = string.IsNullOrEmpty(prefixLabel) ? "" : (prefixLabel + ": ");
        if (onProgress != null) onProgress(pfx + "Loading report metadata & boss fights (" + code + ")...");
        string metaQ = string.Format(
            "query {{ reportData {{ report(code: \"{0}\") {{ code title startTime endTime zone {{ name }} fights(killType: All) {{ id encounterID name kill startTime endTime gameZone {{ id name }} }} masterData {{ actors(type: \"Player\") {{ id name subType server }} abilities {{ gameID name }} }} }} }} }}",
            code);
        var metaRoot = GraphQl(subdomain, token, metaQ);
        var mData = metaRoot["data"] as Dictionary<string, object>;
        var mRepData = mData != null ? mData["reportData"] as Dictionary<string, object> : null;
        var rep = mRepData != null ? mRepData["report"] as Dictionary<string, object> : null;
        if (rep == null) throw new Exception("Report '" + code + "' not found on " + subdomain + ".warcraftlogs.com (check the subdomain or report visibility).");

        long repStartMs = GetLong(rep, "startTime", 0);
        long repEndMs = GetLong(rep, "endTime", 0);
        long relEndMs = Math.Max(1000, repEndMs - repStartMs);
        var zoneObj = rep["zone"] as Dictionary<string, object>;
        string defaultZone = GetStr(zoneObj, "name", "WCL Raid");

        var actorGuid = new Dictionary<long, string>();
        var actorName = new Dictionary<long, string>();
        var actorShortName = new Dictionary<long, string>();
        var actorClass = new Dictionary<long, string>();
        var abilityName = new Dictionary<long, string>();
        var master = rep["masterData"] as Dictionary<string, object>;
        if (master != null) {
            var acts = master["actors"] as object[];
            if (acts != null) {
                foreach (var aObj in acts) {
                    var a = aObj as Dictionary<string, object>;
                    if (a == null) continue;
                    long aid = GetLong(a, "id", 0);
                    string nm = GetStr(a, "name", "Player" + aid);
                    string srv = GetStr(a, "server", "WCL");
                    actorGuid[aid] = "Player-WCL-" + code + "-" + aid.ToString("X4");
                    actorName[aid] = nm + (string.IsNullOrEmpty(srv) ? "" : ("-" + srv.Replace(" ", "")));
                    actorShortName[aid] = StripRealmSimple(nm);
                    string subType = GetStr(a, "subType", "");
                    if (!string.IsNullOrEmpty(subType)) actorClass[aid] = subType;
                }
            }
            var abils = master["abilities"] as object[];
            if (abils != null) {
                foreach (var abObj in abils) {
                    var ab = abObj as Dictionary<string, object>;
                    if (ab == null) continue;
                    long gid = GetLong(ab, "gameID", 0);
                    if (gid > 0) {
                        string anm = GetStr(ab, "name", "Spell #" + gid);
                        int rIdx = anm.IndexOf(" (Rank ", StringComparison.OrdinalIgnoreCase);
                        if (rIdx > 0) anm = anm.Substring(0, rIdx);
                        abilityName[gid] = anm;
                    }
                }
            }
        }

        var bossFights = new List<Dictionary<string, object>>();
        var fightsArr = rep["fights"] as object[];
        if (fightsArr != null) {
            foreach (var fObj in fightsArr) {
                var f = fObj as Dictionary<string, object>;
                if (f != null && GetLong(f, "encounterID", 0) > 0) bossFights.Add(f);
            }
        }
        if (bossFights.Count == 0)
            throw new Exception("Report '" + code + "' contains 0 boss encounters.");

        var ciEvents = FetchEventsPaged(subdomain, token, code, "CombatantInfo", "", 0, relEndMs, onProgress, pfx + "Gear & Buff Snapshots");
        var castEvents = FetchEventsPaged(subdomain, token, code, "Casts", ", hostilityType: Friendlies", 0, relEndMs, onProgress, pfx + "Friendly Casts");
        var buffEvents = FetchEventsPaged(subdomain, token, code, "Buffs", ", hostilityType: Friendlies, filterExpression: \"type='applybuff' or type='refreshbuff'\"", 0, relEndMs, onProgress, pfx + "Friendly Buffs");
        var deathEvents = FetchEventsPaged(subdomain, token, code, "Deaths", ", hostilityType: Friendlies", 0, relEndMs, onProgress, pfx + "Deaths");
        var autoShotEvents = FetchEventsPaged(subdomain, token, code, "DamageDone", ", hostilityType: Friendlies, abilityID: 75", 0, relEndMs, onProgress, pfx + "Hunter Auto-Shots");

        var bundle = new WclReportBundle { Code = code, Subdomain = subdomain, StartMs = repStartMs, DefaultZone = defaultZone };
        foreach (var f in bossFights) {
            long fStart = repStartMs + GetLong(f, "startTime", 0);
            long fEnd = repStartMs + GetLong(f, "endTime", 0);
            var sig = new FightSignature { BossName = CleanCsv(GetStr(f, "name", "Boss")), StartMs = fStart, EndMs = fEnd };
            foreach (var ev in ciEvents) {
                long ts = repStartMs + GetLong(ev, "timestamp", 0);
                if (ts >= fStart - 15000 && ts <= fEnd + 15000) {
                    long sid = GetLong(ev, "sourceID", 0);
                    string snm;
                    if (actorShortName.TryGetValue(sid, out snm) && !string.IsNullOrEmpty(snm)) sig.Players.Add(snm);
                }
            }
            bundle.Fights.Add(sig);
        }

        var synth = bundle.Lines;
        synth.Add(new SynthLine { TsMs = repStartMs, Priority = 0, Line = string.Format("{0}  COMBAT_LOG_VERSION,22,ADVANCED_LOG_ENABLED,1,BUILD_VERSION,1.60.1,PROJECT_ID,18", FormatLogTs(repStartMs)) });
        foreach (var kv in actorClass) {
            synth.Add(new SynthLine { TsMs = repStartMs, Priority = 0, Line = string.Format("# ACTOR_CLASS,{0},{1},{2}", actorGuid[kv.Key], CleanCsv(kv.Value), CleanCsv(actorName[kv.Key])) });
        }
        synth.Add(new SynthLine { TsMs = repStartMs, Priority = 1, Line = string.Format("{0}  ZONE_CHANGE,0,\"{1}\",0", FormatLogTs(repStartMs), CleanCsv(defaultZone)) });

        string lastZone = defaultZone;
        foreach (var f in bossFights) {
            long encId = GetLong(f, "encounterID", 0);
            string encNm = CleanCsv(GetStr(f, "name", "Boss"));
            bool kill = GetBool(f, "kill", false);
            long fStart = repStartMs + GetLong(f, "startTime", 0);
            long fEnd = repStartMs + GetLong(f, "endTime", 0);
            long durMs = Math.Max(1000, fEnd - fStart);
            var gz = f["gameZone"] as Dictionary<string, object>;
            string gzName = gz != null ? CleanCsv(GetStr(gz, "name", defaultZone)) : defaultZone;
            long gzId = gz != null ? GetLong(gz, "id", 0) : 0;
            if (!string.IsNullOrEmpty(gzName) && gzName != lastZone) {
                synth.Add(new SynthLine { TsMs = Math.Max(repStartMs, fStart - 500), Priority = 1, Line = string.Format("{0}  ZONE_CHANGE,{1},\"{2}\",0", FormatLogTs(Math.Max(repStartMs, fStart - 500)), gzId, gzName) });
                lastZone = gzName;
            }
            synth.Add(new SynthLine { TsMs = fStart, Priority = 2, Line = string.Format("{0}  ENCOUNTER_START,{1},\"{2}\",0,20,{3}", FormatLogTs(fStart), encId, encNm, gzId) });
            synth.Add(new SynthLine { TsMs = fEnd, Priority = 9, Line = string.Format("{0}  ENCOUNTER_END,{1},\"{2}\",0,20,{3},{4}", FormatLogTs(fEnd), encId, encNm, kill ? 1 : 0, durMs) });
        }

        foreach (var ev in ciEvents) {
            long sid = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(sid)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            string g = actorGuid[sid];

            var slotItems = new string[19];
            for (int i = 0; i < 19; i++) slotItems[i] = "(0,0,(),(),())";
            var gearArr = ev["gear"] as object[];
            if (gearArr != null) {
                for (int idx = 0; idx < gearArr.Length; idx++) {
                    var gi = gearArr[idx] as Dictionary<string, object>;
                    if (gi == null) continue;
                    int slot = (int)GetLong(gi, "slot", idx);
                    if (slot < 0 || slot >= 19) continue;
                    long iid = GetLong(gi, "id", 0);
                    long ilvl = GetLong(gi, "itemLevel", 0);
                    long perm = GetLong(gi, "permanentEnchant", 0);
                    long temp = GetLong(gi, "temporaryEnchant", 0);
                    string enchPart = (perm > 0 || temp > 0) ? (perm + "," + temp) : "";
                    slotItems[slot] = string.Format("({0},{1},({2}),(),())", iid, ilvl, enchPart);
                }
            }

            var auraTokens = new List<string>();
            var auraArr = ev["auras"] as object[];
            if (auraArr != null) {
                foreach (var aObj in auraArr) {
                    var ao = aObj as Dictionary<string, object>;
                    if (ao == null) continue;
                    long aid = GetLong(ao, "ability", 0);
                    if (aid <= 0) aid = GetLong(ao, "abilityGameID", 0);
                    if (aid <= 0) continue;
                    long srcId = GetLong(ao, "source", sid);
                    string srcG = actorGuid.ContainsKey(srcId) ? actorGuid[srcId] : g;
                    long stks = GetLong(ao, "stacks", 1);
                    auraTokens.Add(srcG);
                    auraTokens.Add(aid.ToString());
                    auraTokens.Add(stks.ToString());
                }
            }

            string ciLine = string.Format("{0}  COMBATANT_INFO,{1},0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,(0,0,0),[0,0,0],[{2}],[{3}]",
                FormatLogTs(ts), g, string.Join(",", slotItems), string.Join(",", auraTokens));
            synth.Add(new SynthLine { TsMs = ts, Priority = 3, Line = ciLine });
        }

        foreach (var ev in castEvents) {
            if (GetStr(ev, "type") != "cast") continue;
            long src = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(src)) continue;
            long abId = GetLong(ev, "abilityGameID", 0);
            if (abId <= 0) continue;
            long dst = GetLong(ev, "targetID", src);
            string dstG = actorGuid.ContainsKey(dst) ? actorGuid[dst] : "0000000000000000";
            string dstN = actorName.ContainsKey(dst) ? actorName[dst] : "nil";
            string abNm = abilityName.ContainsKey(abId) ? CleanCsv(abilityName[abId]) : ("Spell #" + abId);
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 5,
                Line = string.Format("{0}  SPELL_CAST_SUCCESS,{1},\"{2}\",0x514,0x80000000,{3},\"{4}\",0x514,0x80000000,{5},\"{6}\",0x1",
                    FormatLogTs(ts), actorGuid[src], CleanCsv(actorName[src]), dstG, CleanCsv(dstN), abId, abNm)
            });
        }

        foreach (var ev in buffEvents) {
            string tp = GetStr(ev, "type");
            if (tp != "applybuff" && tp != "refreshbuff") continue;
            long dst = GetLong(ev, "targetID", 0);
            if (!actorGuid.ContainsKey(dst)) continue;
            long src = GetLong(ev, "sourceID", dst);
            string srcG = actorGuid.ContainsKey(src) ? actorGuid[src] : actorGuid[dst];
            string srcN = actorName.ContainsKey(src) ? actorName[src] : actorName[dst];
            long abId = GetLong(ev, "abilityGameID", 0);
            if (abId <= 0) continue;
            string abNm = abilityName.ContainsKey(abId) ? CleanCsv(abilityName[abId]) : ("Spell #" + abId);
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            string evNm = tp == "refreshbuff" ? "SPELL_AURA_REFRESH" : "SPELL_AURA_APPLIED";
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 4,
                Line = string.Format("{0}  {1},{2},\"{3}\",0x514,0x80000000,{4},\"{5}\",0x514,0x80000000,{6},\"{7}\",0x1,BUFF",
                    FormatLogTs(ts), evNm, srcG, CleanCsv(srcN), actorGuid[dst], CleanCsv(actorName[dst]), abId, abNm)
            });
        }

        foreach (var ev in deathEvents) {
            long dst = GetLong(ev, "targetID", 0);
            if (!actorGuid.ContainsKey(dst)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 6,
                Line = string.Format("{0}  UNIT_DIED,0000000000000000,nil,0x80000000,0x80000000,{1},\"{2}\",0x514,0x80000000,0",
                    FormatLogTs(ts), actorGuid[dst], CleanCsv(actorName[dst]))
            });
        }

        foreach (var ev in autoShotEvents) {
            long src = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(src)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 5,
                Line = string.Format("{0}  RANGE_DAMAGE,{1},\"{2}\",0x514,0x80000000,Creature-0-0-0-0-0-0,\"Boss\",0x10a48,0x80000000,75,\"Auto Shot\",0x1",
                    FormatLogTs(ts), actorGuid[src], CleanCsv(actorName[src]))
            });
        }

        synth.Sort((a, b) => {
            int c = a.TsMs.CompareTo(b.TsMs);
            return c != 0 ? c : a.Priority.CompareTo(b.Priority);
        });
        return bundle;
    }

    public static string ImportCombinedRaid(string baseLocalLogPath, List<string> wclInputs, string fallbackSubdomain, string clientId, string clientSecret, Action<string> onProgress, out string mergeSummary) {
        mergeSummary = "";
        var cleaned = new List<string>();
        if (wclInputs != null) {
            foreach (var raw in wclInputs) {
                if (!string.IsNullOrWhiteSpace(raw)) cleaned.Add(raw.Trim());
            }
        }
        if (cleaned.Count == 0) throw new Exception("Paste at least one WarcraftLogs report URL or code.");
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            throw new Exception("WarcraftLogs Client ID and Client Secret are required (free at warcraftlogs.com/api/clients).");

        bool hasBase = !string.IsNullOrEmpty(baseLocalLogPath) && File.Exists(baseLocalLogPath);
        int totalSources = (hasBase ? 1 : 0) + cleaned.Count;

        if (onProgress != null) onProgress("Authenticating with WarcraftLogs OAuth2...");
        string token = GetAccessToken(clientId, clientSecret);

        var knownFights = new List<FightSignature>();
        long earliestStartMs = 0;
        if (hasBase) {
            if (onProgress != null) onProgress("Indexing open raid log to auto-skip shared 20-man pulls...");
            knownFights.AddRange(ScanLocalLogFights(baseLocalLogPath, out earliestStartMs));
        }

        var bundles = new List<WclReportBundle>();
        for (int i = 0; i < cleaned.Count; i++) {
            string lbl = cleaned.Count > 1 ? string.Format("Report {0}/{1}", i + 1, cleaned.Count) : "";
            var b = FetchWclReportBundle(cleaned[i], fallbackSubdomain, token, onProgress, lbl);
            if (earliestStartMs == 0 || (b.StartMs > 0 && b.StartMs < earliestStartMs)) earliestStartMs = b.StartMs;
            bundles.Add(b);
        }

        Directory.CreateDirectory(ImportsDir);
        var epoch0 = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime localStart = earliestStartMs > 0 ? epoch0.AddMilliseconds(earliestStartMs).ToLocalTime() : DateTime.Now;

        if (totalSources == 1 && bundles.Count == 1) {
            string singleName = string.Format("WoWCombatLog-{0}_WCL_{1}.txt", localStart.ToString("MMddyy_HHmmss"), bundles[0].Code);
            string singlePath = Path.Combine(ImportsDir, singleName);
            using (var sw = new StreamWriter(singlePath, false, new UTF8Encoding(false))) {
                foreach (var sl in bundles[0].Lines) sw.WriteLine(sl.Line);
            }
            mergeSummary = string.Format("Imported WCL {0} ({1} boss pulls)", bundles[0].Code, bundles[0].Fights.Count);
            return singlePath;
        }

        if (onProgress != null) onProgress("Combining raid segments & removing duplicate 20-man pulls...");
        string codeTag = string.Join("_", bundles.Select(x => x.Code.Length > 6 ? x.Code.Substring(0, 6) : x.Code));
        string combName = string.Format("WoWCombatLog-{0}_COMBINED_{1}x_{2}.txt", localStart.ToString("MMddyy_HHmmss"), totalSources, codeTag);
        string combPath = Path.Combine(ImportsDir, combName);

        int keptFightsTotal = knownFights.Count;
        int skippedDupesTotal = 0;
        int segNum = 0;

        using (var sw = new StreamWriter(combPath, false, new UTF8Encoding(false))) {
            if (hasBase) {
                segNum++;
                sw.WriteLine("# SEGMENT_BREAK,Grp 1");
                using (var fs = new FileStream(baseLocalLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                    string ln;
                    while ((ln = sr.ReadLine()) != null) {
                        if (ln.StartsWith("# SEGMENT_BREAK,")) { segNum++; sw.WriteLine(ln); }
                        else sw.WriteLine(ln);
                    }
                }
            }

            foreach (var b in bundles) {
                var skippedFights = new List<FightSignature>();
                var keptFights = new List<FightSignature>();
                foreach (var f in b.Fights) {
                    if (IsDuplicateFight(f, knownFights)) {
                        skippedFights.Add(f);
                        skippedDupesTotal++;
                    } else {
                        keptFights.Add(f);
                        knownFights.Add(f);
                        keptFightsTotal++;
                    }
                }
                if (keptFights.Count == 0) continue;

                segNum++;
                sw.WriteLine("# SEGMENT_BREAK,Grp " + segNum);

                long lastSkippedEnd = skippedFights.Count > 0 ? skippedFights.Max(x => x.EndMs) : 0;
                long firstKeptStart = keptFights.Min(x => x.StartMs);

                foreach (var sl in b.Lines) {
                    bool isZoneOrHeader = sl.Line.StartsWith("# ACTOR_CLASS,") || sl.Line.IndexOf("  ZONE_CHANGE,", StringComparison.Ordinal) > 0 || sl.Line.IndexOf("  COMBAT_LOG_VERSION,", StringComparison.Ordinal) > 0;
                    if (!isZoneOrHeader && skippedFights.Count > 0) {
                        bool inSkipped = false;
                        foreach (var sf in skippedFights) {
                            if (sl.TsMs >= sf.StartMs - 105000 && sl.TsMs <= sf.EndMs + 15000) { inSkipped = true; break; }
                        }
                        if (inSkipped) continue;
                        if (lastSkippedEnd > 0 && sl.TsMs <= lastSkippedEnd + 60000 && sl.TsMs < firstKeptStart - 120000) continue;
                    }
                    sw.WriteLine(sl.Line);
                }
            }
        }

        mergeSummary = skippedDupesTotal > 0
            ? string.Format("Combined {0} logs \u2022 {1} pulls kept (auto-skipped {2} shared 20-man duplicates)", totalSources, keptFightsTotal, skippedDupesTotal)
            : string.Format("Combined {0} logs \u2022 {1} total boss pulls", totalSources, keptFightsTotal);
        return combPath;
    }

    public static string ImportToLocalLog(string urlOrCode, string fallbackSubdomain, string clientId, string clientSecret, Action<string> onProgress) {
        string dummy;
        return ImportCombinedRaid(null, new List<string> { urlOrCode }, fallbackSubdomain, clientId, clientSecret, onProgress, out dummy);
    }

    private static string _UnusedLegacyImport(string urlOrCode, string fallbackSubdomain, string clientId, string clientSecret, Action<string> onProgress) {
        string subdomain, code;
        if (!ParseReportInput(urlOrCode, fallbackSubdomain, out subdomain, out code))
            throw new Exception("Could not recognize WarcraftLogs report URL or code.");
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            throw new Exception("WarcraftLogs Client ID and Client Secret are required (free at warcraftlogs.com/api/clients).");

        if (onProgress != null) onProgress("Authenticating with WarcraftLogs OAuth2...");
        string token = GetAccessToken(clientId, clientSecret);

        if (onProgress != null) onProgress("Loading report metadata & boss fights (" + subdomain + ".warcraftlogs.com)...");
        string metaQ = string.Format(
            "query {{ reportData {{ report(code: \"{0}\") {{ code title startTime endTime zone {{ name }} fights(killType: All) {{ id encounterID name kill startTime endTime gameZone {{ id name }} }} masterData {{ actors(type: \"Player\") {{ id name subType server }} abilities {{ gameID name }} }} }} }} }}",
            code);
        var metaRoot = GraphQl(subdomain, token, metaQ);
        var mData = metaRoot["data"] as Dictionary<string, object>;
        var mRepData = mData != null ? mData["reportData"] as Dictionary<string, object> : null;
        var rep = mRepData != null ? mRepData["report"] as Dictionary<string, object> : null;
        if (rep == null) throw new Exception("Report '" + code + "' not found on " + subdomain + ".warcraftlogs.com (check the subdomain or report visibility).");

        long repStartMs = GetLong(rep, "startTime", 0);
        long repEndMs = GetLong(rep, "endTime", 0);
        long relEndMs = Math.Max(1000, repEndMs - repStartMs);
        var zoneObj = rep["zone"] as Dictionary<string, object>;
        string defaultZone = GetStr(zoneObj, "name", "WCL Raid");

        // Build actor and ability lookup maps
        var actorGuid = new Dictionary<long, string>();
        var actorName = new Dictionary<long, string>();
        var actorClass = new Dictionary<long, string>();
        var abilityName = new Dictionary<long, string>();
        var master = rep["masterData"] as Dictionary<string, object>;
        if (master != null) {
            var acts = master["actors"] as object[];
            if (acts != null) {
                foreach (var aObj in acts) {
                    var a = aObj as Dictionary<string, object>;
                    if (a == null) continue;
                    long aid = GetLong(a, "id", 0);
                    string nm = GetStr(a, "name", "Player" + aid);
                    string srv = GetStr(a, "server", "WCL");
                    actorGuid[aid] = "Player-WCL-" + aid.ToString("X8");
                    actorName[aid] = nm + (string.IsNullOrEmpty(srv) ? "" : ("-" + srv.Replace(" ", "")));
                    actorClass[aid] = GetStr(a, "subType", "Unknown");
                }
            }
            var abils = master["abilities"] as object[];
            if (abils != null) {
                foreach (var abObj in abils) {
                    var ab = abObj as Dictionary<string, object>;
                    if (ab == null) continue;
                    long gid = GetLong(ab, "gameID", 0);
                    if (gid > 0) abilityName[gid] = GetStr(ab, "name", "Spell #" + gid);
                }
            }
        }

        // Collect boss encounters (encounterID > 0)
        var bossFights = new List<Dictionary<string, object>>();
        var fightsArr = rep["fights"] as object[];
        if (fightsArr != null) {
            foreach (var fObj in fightsArr) {
                var f = fObj as Dictionary<string, object>;
                if (f != null && GetLong(f, "encounterID", 0) > 0) bossFights.Add(f);
            }
        }
        if (bossFights.Count == 0)
            throw new Exception("Report '" + code + "' contains 0 boss encounters.");

        // Pull CombatantInfo, Casts, Buffs, Deaths, and Hunter Auto-Shots (ability 75)
        var ciEvents = FetchEventsPaged(subdomain, token, code, "CombatantInfo", "", 0, relEndMs, onProgress, "Gear & Buff Snapshots");
        var castEvents = FetchEventsPaged(subdomain, token, code, "Casts", ", hostilityType: Friendlies", 0, relEndMs, onProgress, "Friendly Casts");
        var buffEvents = FetchEventsPaged(subdomain, token, code, "Buffs", ", hostilityType: Friendlies, filterExpression: \"type='applybuff' or type='refreshbuff'\"", 0, relEndMs, onProgress, "Friendly Buffs");
        var deathEvents = FetchEventsPaged(subdomain, token, code, "Deaths", ", hostilityType: Friendlies", 0, relEndMs, onProgress, "Deaths");
        var autoShotEvents = FetchEventsPaged(subdomain, token, code, "DamageDone", ", hostilityType: Friendlies, abilityID: 75", 0, relEndMs, onProgress, "Hunter Auto-Shots");

        if (onProgress != null) onProgress("Synthesizing local WoW combat log...");
        var synth = new List<SynthLine>(ciEvents.Count + castEvents.Count + buffEvents.Count + deathEvents.Count + autoShotEvents.Count + bossFights.Count * 3 + 10);

        // Emit initial ZONE_CHANGE at t=0
        synth.Add(new SynthLine { TsMs = repStartMs, Priority = 0, Line = string.Format("{0}  COMBAT_LOG_VERSION,22,ADVANCED_LOG_ENABLED,1,BUILD_VERSION,1.60.1,PROJECT_ID,18", FormatLogTs(repStartMs)) });
        synth.Add(new SynthLine { TsMs = repStartMs, Priority = 1, Line = string.Format("{0}  ZONE_CHANGE,0,\"{1}\",0", FormatLogTs(repStartMs), CleanCsv(defaultZone)) });

        // Emit ENCOUNTER_START / ENCOUNTER_END & zone updates for each boss fight
        string lastZone = defaultZone;
        foreach (var f in bossFights) {
            long encId = GetLong(f, "encounterID", 0);
            string encNm = CleanCsv(GetStr(f, "name", "Boss"));
            bool kill = GetBool(f, "kill", false);
            long fStart = repStartMs + GetLong(f, "startTime", 0);
            long fEnd = repStartMs + GetLong(f, "endTime", 0);
            long durMs = Math.Max(1000, fEnd - fStart);
            var gz = f["gameZone"] as Dictionary<string, object>;
            string gzName = gz != null ? CleanCsv(GetStr(gz, "name", defaultZone)) : defaultZone;
            long gzId = gz != null ? GetLong(gz, "id", 0) : 0;
            if (!string.IsNullOrEmpty(gzName) && gzName != lastZone) {
                synth.Add(new SynthLine { TsMs = Math.Max(repStartMs, fStart - 500), Priority = 1, Line = string.Format("{0}  ZONE_CHANGE,{1},\"{2}\",0", FormatLogTs(Math.Max(repStartMs, fStart - 500)), gzId, gzName) });
                lastZone = gzName;
            }
            synth.Add(new SynthLine { TsMs = fStart, Priority = 2, Line = string.Format("{0}  ENCOUNTER_START,{1},\"{2}\",0,20,{3}", FormatLogTs(fStart), encId, encNm, gzId) });
            synth.Add(new SynthLine { TsMs = fEnd, Priority = 9, Line = string.Format("{0}  ENCOUNTER_END,{1},\"{2}\",0,20,{3},{4}", FormatLogTs(fEnd), encId, encNm, kill ? 1 : 0, durMs) });
        }

        // Emit COMBATANT_INFO lines matching exact WoW Forever 1.60.1 bracket format!
        foreach (var ev in ciEvents) {
            long sid = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(sid)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            string g = actorGuid[sid];

            // Build 19-slot gear array: (itemId,ilvl,(permEnch,tempEnch),(),())
            var slotItems = new string[19];
            for (int i = 0; i < 19; i++) slotItems[i] = "(0,0,(),(),())";
            var gearArr = ev["gear"] as object[];
            if (gearArr != null) {
                for (int idx = 0; idx < gearArr.Length; idx++) {
                    var gi = gearArr[idx] as Dictionary<string, object>;
                    if (gi == null) continue;
                    int slot = (int)GetLong(gi, "slot", idx);
                    if (slot < 0 || slot >= 19) continue;
                    long iid = GetLong(gi, "id", 0);
                    long ilvl = GetLong(gi, "itemLevel", 0);
                    long perm = GetLong(gi, "permanentEnchant", 0);
                    long temp = GetLong(gi, "temporaryEnchant", 0);
                    string enchPart = (perm > 0 || temp > 0) ? (perm + "," + temp) : "";
                    slotItems[slot] = string.Format("({0},{1},({2}),(),())", iid, ilvl, enchPart);
                }
            }

            // Build 3-tuple aura array: [sourceGUID,spellId,stacks,...]
            var auraTokens = new List<string>();
            var auraArr = ev["auras"] as object[];
            if (auraArr != null) {
                foreach (var aObj in auraArr) {
                    var ao = aObj as Dictionary<string, object>;
                    if (ao == null) continue;
                    long aid = GetLong(ao, "ability", 0);
                    if (aid <= 0) aid = GetLong(ao, "abilityGameID", 0);
                    if (aid <= 0) continue;
                    long srcId = GetLong(ao, "source", sid);
                    string srcG = actorGuid.ContainsKey(srcId) ? actorGuid[srcId] : g;
                    long stks = GetLong(ao, "stacks", 1);
                    auraTokens.Add(srcG);
                    auraTokens.Add(aid.ToString());
                    auraTokens.Add(stks.ToString());
                }
            }

            string ciLine = string.Format("{0}  COMBATANT_INFO,{1},0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,(0,0,0),[0,0,0],[{2}],[{3}]",
                FormatLogTs(ts), g, string.Join(",", slotItems), string.Join(",", auraTokens));
            synth.Add(new SynthLine { TsMs = ts, Priority = 3, Line = ciLine });
        }

        // Emit SPELL_CAST_SUCCESS lines
        foreach (var ev in castEvents) {
            if (GetStr(ev, "type") != "cast") continue;
            long src = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(src)) continue;
            long abId = GetLong(ev, "abilityGameID", 0);
            if (abId <= 0) continue;
            long dst = GetLong(ev, "targetID", src);
            string dstG = actorGuid.ContainsKey(dst) ? actorGuid[dst] : "0000000000000000";
            string dstN = actorName.ContainsKey(dst) ? actorName[dst] : "nil";
            string abNm = abilityName.ContainsKey(abId) ? CleanCsv(abilityName[abId]) : ("Spell #" + abId);
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 5,
                Line = string.Format("{0}  SPELL_CAST_SUCCESS,{1},\"{2}\",0x514,0x80000000,{3},\"{4}\",0x514,0x80000000,{5},\"{6}\",0x1",
                    FormatLogTs(ts), actorGuid[src], CleanCsv(actorName[src]), dstG, CleanCsv(dstN), abId, abNm)
            });
        }

        // Emit SPELL_AURA_APPLIED / REFRESH lines (for Jujus & Natural Flasks)
        foreach (var ev in buffEvents) {
            string tp = GetStr(ev, "type");
            if (tp != "applybuff" && tp != "refreshbuff") continue;
            long dst = GetLong(ev, "targetID", 0);
            if (!actorGuid.ContainsKey(dst)) continue;
            long src = GetLong(ev, "sourceID", dst);
            string srcG = actorGuid.ContainsKey(src) ? actorGuid[src] : actorGuid[dst];
            string srcN = actorName.ContainsKey(src) ? actorName[src] : actorName[dst];
            long abId = GetLong(ev, "abilityGameID", 0);
            if (abId <= 0) continue;
            string abNm = abilityName.ContainsKey(abId) ? CleanCsv(abilityName[abId]) : ("Spell #" + abId);
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            string evNm = tp == "refreshbuff" ? "SPELL_AURA_REFRESH" : "SPELL_AURA_APPLIED";
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 4,
                Line = string.Format("{0}  {1},{2},\"{3}\",0x514,0x80000000,{4},\"{5}\",0x514,0x80000000,{6},\"{7}\",0x1,BUFF",
                    FormatLogTs(ts), evNm, srcG, CleanCsv(srcN), actorGuid[dst], CleanCsv(actorName[dst]), abId, abNm)
            });
        }

        // Emit UNIT_DIED lines
        foreach (var ev in deathEvents) {
            long dst = GetLong(ev, "targetID", 0);
            if (!actorGuid.ContainsKey(dst)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 6,
                Line = string.Format("{0}  UNIT_DIED,0000000000000000,nil,0x80000000,0x80000000,{1},\"{2}\",0x514,0x80000000,0",
                    FormatLogTs(ts), actorGuid[dst], CleanCsv(actorName[dst]))
            });
        }

        // Emit RANGE_DAMAGE lines for Hunter Auto-Shots (ability 75)
        foreach (var ev in autoShotEvents) {
            long src = GetLong(ev, "sourceID", 0);
            if (!actorGuid.ContainsKey(src)) continue;
            long ts = repStartMs + GetLong(ev, "timestamp", 0);
            synth.Add(new SynthLine {
                TsMs = ts, Priority = 5,
                Line = string.Format("{0}  RANGE_DAMAGE,{1},\"{2}\",0x514,0x80000000,Creature-0-0-0-0-0-0,\"Boss\",0x10a48,0x80000000,75,\"Auto Shot\",0x1",
                    FormatLogTs(ts), actorGuid[src], CleanCsv(actorName[src]))
            });
        }

        // Sort chronologically and write local WoWCombatLog file in wcl_imports/
        synth.Sort((a, b) => {
            int c = a.TsMs.CompareTo(b.TsMs);
            return c != 0 ? c : a.Priority.CompareTo(b.Priority);
        });

        Directory.CreateDirectory(ImportsDir);
        var epoch0 = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime localStart = epoch0.AddMilliseconds(repStartMs).ToLocalTime();
        string fileName = string.Format("WoWCombatLog-{0}_WCL_{1}.txt", localStart.ToString("MMddyy_HHmmss"), code);
        string outPath = Path.Combine(ImportsDir, fileName);
        using (var sw = new StreamWriter(outPath, false, new UTF8Encoding(false))) {
            foreach (var sl in synth) sw.WriteLine(sl.Line);
        }
        return outPath;
    }
}

public class WclImportDialog : Form {
    public string ImportedLogPath { get; private set; }
    private TextBox txtUrl, txtClientId, txtClientSecret;
    private ComboBox cbSubdomain;
    private Button btnImport, btnCancel;
    private Label lblProg;

    public WclImportDialog() {
        Text = "Import Raid Log from WarcraftLogs";
        Size = new Size(560, 340);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(20, 23, 31);
        ForeColor = Color.FromArgb(238, 241, 248);
        Font = new Font("Segoe UI", 9.5f);

        Color gold = Color.FromArgb(244, 198, 78);
        Color muted = Color.FromArgb(152, 162, 182);
        Color inp = Color.FromArgb(36, 42, 56);

        var topBar = new Panel { Dock = DockStyle.Top, Height = 3, BackColor = gold };
        var lblHdr = new Label { Text = "IMPORT FROM WARCRAFTLOGS (v2 API)", Left = 18, Top = 14, AutoSize = true, ForeColor = gold, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), UseMnemonic = false };
        var lblDesc = new Label { Text = "Paste any WarcraftLogs report URL or report code to pull fights, gear, enchants, casts & deaths.", Left = 18, Top = 38, Width = 510, Height = 20, ForeColor = muted, Font = new Font("Segoe UI", 8.5f), UseMnemonic = false };

        var l1 = new Label { Text = "Report URL or Code:", Left = 18, Top = 70, AutoSize = true, ForeColor = muted, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        txtUrl = new TextBox { Left = 18, Top = 90, Width = 390, BackColor = inp, ForeColor = ForeColor, BorderStyle = BorderStyle.FixedSingle };
        cbSubdomain = new ComboBox { Left = 416, Top = 89, Width = 112, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = inp, ForeColor = ForeColor, FlatStyle = FlatStyle.Flat };
        cbSubdomain.Items.AddRange(new object[] { "forever", "fresh", "vanilla", "classic", "sod", "www" });
        cbSubdomain.SelectedIndex = 0;

        var l2 = new Label { Text = "WCL API Client ID (saved locally, one-time setup):", Left = 18, Top = 126, AutoSize = true, ForeColor = muted, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };
        var lnkApi = new LinkLabel { Text = "Get Free API Key (30 sec)", Left = 376, Top = 126, AutoSize = true, LinkColor = Color.FromArgb(105, 204, 240), ActiveLinkColor = gold, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };
        lnkApi.LinkClicked += (s, e) => { try { Process.Start("https://www.warcraftlogs.com/api/clients/"); } catch { } };
        txtClientId = new TextBox { Left = 18, Top = 146, Width = 510, BackColor = inp, ForeColor = ForeColor, BorderStyle = BorderStyle.FixedSingle };

        var l3 = new Label { Text = "WCL API Client Secret:", Left = 18, Top = 178, AutoSize = true, ForeColor = muted, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };
        txtClientSecret = new TextBox { Left = 18, Top = 198, Width = 510, BackColor = inp, ForeColor = ForeColor, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true };

        lblProg = new Label { Text = "Credentials stay in local wcl_config.ini (never shared).", Left = 18, Top = 230, Width = 510, Height = 20, ForeColor = muted, Font = new Font("Segoe UI", 8.5f), AutoEllipsis = true, UseMnemonic = false };

        btnImport = new Button { Text = "Import & Run Audit", Left = 278, Top = 258, Width = 156, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(34, 146, 98), ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Cursor = Cursors.Hand, UseMnemonic = false };
        btnImport.FlatAppearance.BorderColor = Color.FromArgb(52, 184, 126);
        btnImport.Click += async (s, e) => await DoImportAsync();

        btnCancel = new Button { Text = "Cancel", Left = 442, Top = 258, Width = 86, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = inp, ForeColor = ForeColor, Cursor = Cursors.Hand };
        btnCancel.FlatAppearance.BorderColor = Color.FromArgb(62, 70, 90);
        btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] { topBar, lblHdr, lblDesc, l1, txtUrl, cbSubdomain, l2, lnkApi, txtClientId, l3, txtClientSecret, lblProg, btnImport, btnCancel });

        string cid, csec, csub;
        WarcraftLogsImporter.LoadCredentials(out cid, out csec, out csub);
        txtClientId.Text = cid;
        txtClientSecret.Text = csec;
        int si = cbSubdomain.Items.IndexOf(csub);
        if (si >= 0) cbSubdomain.SelectedIndex = si;
    }

    private async Task DoImportAsync() {
        string url = txtUrl.Text.Trim();
        string cid = txtClientId.Text.Trim();
        string csec = txtClientSecret.Text.Trim();
        string sub = cbSubdomain.SelectedItem != null ? cbSubdomain.SelectedItem.ToString() : "forever";
        if (string.IsNullOrEmpty(url)) { MessageBox.Show(this, "Paste a WarcraftLogs report URL or report code first.", "Missing Report"); return; }
        if (string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(csec)) {
            MessageBox.Show(this, "Enter your free WarcraftLogs API Client ID and Secret.\nClick 'Get Free API Key (30 sec)' to create one in your WCL account settings.", "WCL API Key Required");
            return;
        }
        WarcraftLogsImporter.SaveCredentials(cid, csec, sub);
        btnImport.Enabled = false;
        btnCancel.Enabled = false;
        lblProg.ForeColor = Color.FromArgb(105, 204, 240);
        try {
            string path = await Task.Run(() => WarcraftLogsImporter.ImportToLocalLog(url, sub, cid, csec, msg => {
                try { Invoke(new Action(() => lblProg.Text = msg)); } catch { }
            }));
            ImportedLogPath = path;
            DialogResult = DialogResult.OK;
            Close();
        } catch (Exception ex) {
            lblProg.ForeColor = Color.FromArgb(245, 102, 102);
            lblProg.Text = "Import failed — see error details.";
            MessageBox.Show(this, ex.Message, "WarcraftLogs Import Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            btnImport.Enabled = true;
            btnCancel.Enabled = true;
        }
    }
}

public class LogFileOption {
    public string FullPath;
    public string Display;
    public override string ToString() { return Display; }
    public static LogFileOption FromPath(string path) {
        string disp = Path.GetFileName(path);
        try {
            var fi = new FileInfo(path);
            double mb = fi.Length / (1024.0 * 1024.0);
            string sz = mb >= 1.0 ? string.Format("{0:0.0} MB", mb) : string.Format("{0:0} KB", fi.Length / 1024.0);
            var mComb = Regex.Match(fi.Name, @"WoWCombatLog-(\d{2})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})_COMBINED_(\d+)x_", RegexOptions.IgnoreCase);
            var mWcl = Regex.Match(fi.Name, @"WoWCombatLog-(\d{2})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})_WCL_([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
            if (mComb.Success) {
                int mo = int.Parse(mComb.Groups[1].Value), dy = int.Parse(mComb.Groups[2].Value), yr = 2000 + int.Parse(mComb.Groups[3].Value);
                int hr = int.Parse(mComb.Groups[4].Value), mn = int.Parse(mComb.Groups[5].Value), sc = int.Parse(mComb.Groups[6].Value);
                var dt = new DateTime(yr, mo, dy, hr, mn, sc);
                disp = string.Format("[Combined {0}x] {1}  \u2022  {2}  (20m + Splits)", mComb.Groups[7].Value, dt.ToString("ddd, MMM d, yyyy"), dt.ToString("h:mm tt"));
            } else if (mWcl.Success) {
                int mo = int.Parse(mWcl.Groups[1].Value), dy = int.Parse(mWcl.Groups[2].Value), yr = 2000 + int.Parse(mWcl.Groups[3].Value);
                int hr = int.Parse(mWcl.Groups[4].Value), mn = int.Parse(mWcl.Groups[5].Value), sc = int.Parse(mWcl.Groups[6].Value);
                var dt = new DateTime(yr, mo, dy, hr, mn, sc);
                disp = string.Format("[WCL] {0}  \u2022  {1}  ({2})", dt.ToString("ddd, MMM d, yyyy"), dt.ToString("h:mm tt"), mWcl.Groups[7].Value);
            } else {
                var m = Regex.Match(fi.Name, @"WoWCombatLog-(\d{2})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})", RegexOptions.IgnoreCase);
                if (m.Success) {
                    int mo = int.Parse(m.Groups[1].Value), dy = int.Parse(m.Groups[2].Value), yr = 2000 + int.Parse(m.Groups[3].Value);
                    int hr = int.Parse(m.Groups[4].Value), mn = int.Parse(m.Groups[5].Value), sc = int.Parse(m.Groups[6].Value);
                    var dt = new DateTime(yr, mo, dy, hr, mn, sc);
                    disp = string.Format("{0}  •  {1}   ({2})", dt.ToString("ddd, MMM d, yyyy"), dt.ToString("h:mm tt"), sz);
                } else {
                    disp = string.Format("{0}  •  {1}   ({2})", fi.LastWriteTime.ToString("ddd, MMM d, yyyy"), fi.Name, sz);
                }
            }
        } catch { }
        return new LogFileOption { FullPath = path, Display = disp };
    }
}

public class DoubleBufferedPanel : Panel {
    public DoubleBufferedPanel() {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }
}



public static class UiTheme {
    // Refined Obsidian-Slate Design System (WCAG AA+ contrast, restrained semantic accents)
    public static readonly Color Canvas       = Color.FromArgb(13, 16, 23);   // #0D1017
    public static readonly Color Sidebar      = Color.FromArgb(17, 21, 30);   // #11151E
    public static readonly Color TopBar       = Color.FromArgb(20, 25, 36);   // #141924
    public static readonly Color Surface      = Color.FromArgb(22, 27, 38);   // #161B26
    public static readonly Color SurfaceAlt   = Color.FromArgb(27, 33, 46);   // #1B212E
    public static readonly Color SurfaceHover = Color.FromArgb(32, 40, 56);   // #202838
    public static readonly Color InputBg      = Color.FromArgb(28, 34, 48);   // #1C2230
    public static readonly Color Border       = Color.FromArgb(38, 48, 68);   // #263044
    public static readonly Color BorderLight  = Color.FromArgb(52, 65, 92);   // #34415C
    public static readonly Color RowSelect    = Color.FromArgb(34, 48, 72);   // #223048

    public static readonly Color TextPrimary  = Color.FromArgb(241, 245, 249); // #F1F5F9
    public static readonly Color TextSecondary= Color.FromArgb(148, 163, 184); // #94A3B8
    public static readonly Color TextMuted    = Color.FromArgb(100, 116, 139); // #64748B

    public static readonly Color Gold         = Color.FromArgb(244, 198, 78);  // #F4C64E
    public static readonly Color Emerald      = Color.FromArgb(52, 211, 153);  // #34D399
    public static readonly Color EmeraldBtn   = Color.FromArgb(24, 148, 102);
    public static readonly Color Sky          = Color.FromArgb(96, 165, 250);  // #60A5FA
    public static readonly Color SkyBtn       = Color.FromArgb(36, 96, 168);
    public static readonly Color Purple       = Color.FromArgb(192, 132, 252); // #C084FC
    public static readonly Color Amber        = Color.FromArgb(251, 191, 36);  // #FBBF24
    public static readonly Color Coral        = Color.FromArgb(248, 113, 113); // #F87171

    public static readonly Dictionary<string, Color> ClassColors = new Dictionary<string, Color> {
        {"Druid",   Color.FromArgb(255, 132, 24)},
        {"Hunter",  Color.FromArgb(171, 212, 115)},
        {"Mage",    Color.FromArgb(105, 204, 240)},
        {"Paladin", Color.FromArgb(245, 140, 186)},
        {"Priest",  Color.FromArgb(242, 244, 248)},
        {"Rogue",   Color.FromArgb(255, 244, 104)},
        {"Shaman",  Color.FromArgb(64, 156, 255)},
        {"Warlock", Color.FromArgb(168, 148, 240)},
        {"Warrior", Color.FromArgb(215, 175, 130)}
    };

    public static GraphicsPath RoundRect(Rectangle r, int radius) {
        var p = new GraphicsPath();
        int d = radius * 2;
        if (r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillCard(Graphics g, Rectangle r, int radius, Color fill, Color border) {
        using (var path = RoundRect(r, radius))
        using (var br = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f)) {
            g.FillPath(br, path);
            g.DrawPath(pen, path);
        }
    }

    public static void DrawPill(Graphics g, Rectangle r, string text, Color fg, Color bg, Color border, Font font) {
        using (var path = RoundRect(r, r.Height / 2))
        using (var br = new SolidBrush(bg))
        using (var pen = new Pen(border, 1f))
        using (var brTxt = new SolidBrush(fg))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {
            g.FillPath(br, path);
            g.DrawPath(pen, path);
            g.DrawString(text, font, brTxt, r, sf);
        }
    }

    public static void EnableDoubleBuffer(DataGridView dgv) {
        try {
            typeof(DataGridView).InvokeMember("DoubleBuffered",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.SetProperty,
                null, dgv, new object[] { true });
        } catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    public static void EnableDarkTitleBar(IntPtr handle) {
        try {
            int val = 1;
            if (DwmSetWindowAttribute(handle, 20, ref val, sizeof(int)) != 0) {
                DwmSetWindowAttribute(handle, 19, ref val, sizeof(int));
            }
        } catch { }
    }

    public static void SetCueBanner(TextBox tb, string placeholder) {
        try {
            if (tb != null && tb.IsHandleCreated) {
                SendMessage(tb.Handle, 0x1501, (IntPtr)1, placeholder);
            }
        } catch { }
    }

    public static void StyleDarkCombo(ComboBox cb) {
        cb.DrawMode = DrawMode.OwnerDrawFixed;
        cb.ItemHeight = 20;
        cb.DrawItem += (s, e) => {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0 && cb.DroppedDown;
            bool editBox = (e.State & DrawItemState.ComboBoxEdit) != 0;
            Color bg = editBox ? InputBg : (selected ? RowSelect : SurfaceAlt);
            Color fg = editBox ? TextPrimary : (selected ? Gold : TextPrimary);
            using (var brBg = new SolidBrush(bg)) e.Graphics.FillRectangle(brBg, e.Bounds);
            string txt = cb.GetItemText(cb.Items[e.Index]);
            using (var brFg = new SolidBrush(fg))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                var r = new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height);
                e.Graphics.DrawString(txt, cb.Font, brFg, r, sf);
            }
        };
    }
}

public class SettingsDialog : Form {
    public string PricingSource { get; private set; }
    public string AuctionatorPath { get; private set; }
    public int SelectedPriceDayIndex { get; private set; }
    public string UndermineApiKey { get; private set; }
    public string UndermineRegion { get; private set; }
    public string UndermineRuleset { get; private set; }
    public bool RequestedUndermineRefresh { get; private set; }
    public UnderminePriceResult TestedUndermineResult { get; private set; }
    public string AmmoMode { get; private set; }
    public bool DemonicAsDark { get; private set; }
    public bool HideArrowType { get; private set; }
    public bool RequestedSyncDb { get; private set; }
    public bool RequestedUpdateCheck { get; private set; }

    private Button btnSrcAuc, btnSrcUnd, btnTestUnd;
    private Panel panelAuc, panelUnd;
    private TextBox txtAuc, txtUndKey;
    private ComboBox cbPriceDay, cbUndRegion, cbUndRuleset, cbAmmo;
    private Label lblUndStatus;
    private CheckBox chkDem, chkHideArr;
    private bool useUndermine = false;

    public SettingsDialog(string pricingSource, string aucPath, List<string> priceDays, int priceIdx,
                          string undKey, string undRegion, string undRuleset, string undStatusText,
                          string ammoMode, bool demDark, bool hideArrow) {
        Text = "Settings & Pricing";
        Size = new Size(572, 496);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = UiTheme.Canvas;
        ForeColor = UiTheme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        HandleCreated += (s, e) => UiTheme.EnableDarkTitleBar(Handle);

        PricingSource = string.Equals(pricingSource, "Undermine", StringComparison.OrdinalIgnoreCase) ? "Undermine" : "Auctionator";
        useUndermine = (PricingSource == "Undermine");
        AuctionatorPath = aucPath;
        SelectedPriceDayIndex = priceIdx;
        UndermineApiKey = undKey ?? "";
        UndermineRegion = string.IsNullOrEmpty(undRegion) ? "usf" : undRegion;
        UndermineRuleset = string.IsNullOrEmpty(undRuleset) ? "pvp-horde" : undRuleset;
        AmmoMode = ammoMode;
        DemonicAsDark = demDark;
        HideArrowType = hideArrow;

        var topLine = new Panel { Dock = DockStyle.Top, Height = 3, BackColor = UiTheme.Gold };
        var lblTitle = new Label { Text = "SETTINGS & PRICING", Left = 20, Top = 14, AutoSize = true, ForeColor = UiTheme.Gold, Font = new Font("Segoe UI", 11f, FontStyle.Bold), UseMnemonic = false };
        var lblSub = new Label { Text = "Choose Local Auctionator.lua or Live Hourly Undermine Exchange API pricing.", Left = 20, Top = 38, Width = 520, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.5f), UseMnemonic = false };

        // 2-Button Pricing Source Toggle
        btnSrcAuc = MakeBtn("Local Auctionator.lua", 20, 66, 254, 34);
        btnSrcAuc.Click += (s, e) => { useUndermine = false; ApplySourceLayout(); };

        btnSrcUnd = MakeBtn("Undermine Exchange API (Live Hourly)", 282, 66, 254, 34);
        btnSrcUnd.Click += (s, e) => { useUndermine = true; ApplySourceLayout(); };

        // --- Panel A: Local Auctionator.lua ---
        panelAuc = new Panel { Left = 20, Top = 108, Width = 516, Height = 128, BackColor = Color.Transparent };
        var lAuc = new Label { Text = "Auctionator.lua File (SavedVariables):", Left = 0, Top = 4, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
        txtAuc = new TextBox { Left = 0, Top = 25, Width = 432, Text = aucPath ?? "", BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };
        var btnBrowse = MakeBtn("Browse...", 438, 24, 78, 25);
        btnBrowse.Click += (s, e) => {
            using (var dlg = new OpenFileDialog { Filter = "Auctionator.lua|Auctionator.lua|Lua Files (*.lua)|*.lua" }) {
                if (File.Exists(txtAuc.Text)) dlg.InitialDirectory = Path.GetDirectoryName(txtAuc.Text);
                if (dlg.ShowDialog(this) == DialogResult.OK) txtAuc.Text = dlg.FileName;
            }
        };
        var lDay = new Label { Text = "Auctionator Price Day:", Left = 0, Top = 62, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
        cbPriceDay = new ComboBox { Left = 0, Top = 83, Width = 250, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat };
        UiTheme.StyleDarkCombo(cbPriceDay);
        foreach (var d in priceDays) cbPriceDay.Items.Add(d);
        if (priceIdx >= 0 && priceIdx < cbPriceDay.Items.Count) cbPriceDay.SelectedIndex = priceIdx;
        else if (cbPriceDay.Items.Count > 0) cbPriceDay.SelectedIndex = 0;
        var lAucHint = new Label { Text = "Uses your in-game Auctionator full scan (/reload to update).", Left = 264, Top = 86, Width = 250, ForeColor = UiTheme.TextMuted, Font = new Font("Segoe UI", 8.0f), UseMnemonic = false };
        panelAuc.Controls.AddRange(new Control[] { lAuc, txtAuc, btnBrowse, lDay, cbPriceDay, lAucHint });

        // --- Panel B: Undermine Exchange API ---
        panelUnd = new Panel { Left = 20, Top = 108, Width = 516, Height = 128, BackColor = Color.Transparent };
        var lUndKey = new Label { Text = "Personal API Key (saved locally in undermine_config.ini):", Left = 0, Top = 4, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
        var lnkUnd = new LinkLabel { Text = "Get Free Key (Patreon Login)", Left = 352, Top = 4, AutoSize = true, LinkColor = UiTheme.Sky, ActiveLinkColor = UiTheme.Gold, Font = new Font("Segoe UI", 8.3f, FontStyle.Bold) };
        lnkUnd.LinkClicked += (s, e) => { try { Process.Start("https://api.undermine.exchange/"); } catch { } };
        txtUndKey = new TextBox { Left = 0, Top = 25, Width = 516, Text = UndermineApiKey, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true };

        var lReg = new Label { Text = "Region:", Left = 0, Top = 56, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };
        cbUndRegion = new ComboBox { Left = 0, Top = 75, Width = 104, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat };
        UiTheme.StyleDarkCombo(cbUndRegion);
        cbUndRegion.Items.AddRange(UndermineExchangeClient.ForeverRegions);
        int ri = cbUndRegion.Items.IndexOf(UndermineRegion);
        cbUndRegion.SelectedIndex = ri >= 0 ? ri : 0;

        var lRul = new Label { Text = "Ruleset / Faction:", Left = 114, Top = 56, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };
        cbUndRuleset = new ComboBox { Left = 114, Top = 75, Width = 224, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat };
        UiTheme.StyleDarkCombo(cbUndRuleset);
        cbUndRuleset.Items.AddRange(UndermineExchangeClient.ForeverRulesets);
        int rui = cbUndRuleset.Items.IndexOf(UndermineRuleset);
        cbUndRuleset.SelectedIndex = rui >= 0 ? rui : 0;

        btnTestUnd = MakeBtn("Test & Refresh Now", 348, 74, 168, 26);
        btnTestUnd.BackColor = Color.FromArgb(26, 48, 76);
        btnTestUnd.FlatAppearance.BorderColor = UiTheme.Sky;
        btnTestUnd.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
        btnTestUnd.Click += async (s, e) => await TestUndermineAsync();

        lblUndStatus = new Label {
            Text = string.IsNullOrEmpty(undStatusText) ? "Blizzard hourly snapshots \u2022 3 pts/call (3,000/hr free) \u2022 cached 45m locally." : undStatusText,
            Left = 0, Top = 106, Width = 516, Height = 18,
            ForeColor = string.IsNullOrEmpty(undStatusText) ? UiTheme.TextMuted : UiTheme.Emerald,
            Font = new Font("Segoe UI", 8.1f), AutoEllipsis = true, UseMnemonic = false
        };
        panelUnd.Controls.AddRange(new Control[] { lUndKey, lnkUnd, txtUndKey, lReg, cbUndRegion, lRul, cbUndRuleset, btnTestUnd, lblUndStatus });

        // --- Shared Audit Options ---
        var div1 = new Panel { Left = 20, Top = 242, Width = 516, Height = 1, BackColor = UiTheme.Border };

        var lAmmo = new Label { Text = "Hunter Ammo Pricing:", Left = 20, Top = 254, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) };
        cbAmmo = new ComboBox { Left = 164, Top = 251, Width = 170, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat };
        UiTheme.StyleDarkCombo(cbAmmo);
        cbAmmo.Items.AddRange(new object[] { "Thorium", "Swiftfeather", "None" });
        int ai = cbAmmo.Items.IndexOf(ammoMode);
        cbAmmo.SelectedIndex = ai >= 0 ? ai : 0;

        chkDem = new CheckBox { Text = "Price Demonic Runes equal to Dark Runes (recommended)", Left = 20, Top = 288, Width = 490, Checked = demDark, ForeColor = UiTheme.TextPrimary, UseMnemonic = false };
        chkHideArr = new CheckBox { Text = "Label Hunter ammo neutrally as 'Ammo' in exports", Left = 20, Top = 314, Width = 490, Checked = hideArrow, ForeColor = UiTheme.TextSecondary, UseMnemonic = false };

        var div2 = new Panel { Left = 20, Top = 348, Width = 516, Height = 1, BackColor = UiTheme.Border };
        var lTools = new Label { Text = "Maintenance Tools:", Left = 20, Top = 360, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) };

        var btnSync = MakeBtn("Sync DB2 Names (wago.tools)", 20, 382, 214, 30);
        btnSync.Click += (s, e) => { RequestedSyncDb = true; ApplyAndClose(); };

        var btnUpd = MakeBtn("Check GitHub Updates", 242, 382, 174, 30);
        btnUpd.Click += (s, e) => { RequestedUpdateCheck = true; ApplyAndClose(); };

        var btnSave = MakeBtn("Save & Apply", 346, 420, 114, 32);
        btnSave.BackColor = UiTheme.EmeraldBtn;
        btnSave.FlatAppearance.BorderColor = UiTheme.Emerald;
        btnSave.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        btnSave.Click += (s, e) => ApplyAndClose();

        var btnCancel = MakeBtn("Cancel", 466, 420, 70, 32);
        btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] {
            topLine, lblTitle, lblSub, btnSrcAuc, btnSrcUnd, panelAuc, panelUnd,
            div1, lAmmo, cbAmmo, chkDem, chkHideArr, div2, lTools, btnSync, btnUpd, btnSave, btnCancel
        });
        ApplySourceLayout();
    }

    private void StyleToggle(Button b, bool active) {
        b.BackColor = active ? Color.FromArgb(30, 54, 84) : UiTheme.Surface;
        b.ForeColor = active ? UiTheme.Gold : UiTheme.TextSecondary;
        b.Font = new Font("Segoe UI", 9.0f, active ? FontStyle.Bold : FontStyle.Regular);
        b.FlatAppearance.BorderColor = active ? UiTheme.Gold : UiTheme.Border;
    }

    private void ApplySourceLayout() {
        StyleToggle(btnSrcAuc, !useUndermine);
        StyleToggle(btnSrcUnd, useUndermine);
        panelAuc.Visible = !useUndermine;
        panelUnd.Visible = useUndermine;
    }

    private async Task TestUndermineAsync() {
        string key = txtUndKey.Text.Trim();
        string reg = cbUndRegion.SelectedItem != null ? cbUndRegion.SelectedItem.ToString() : "usf";
        string rul = cbUndRuleset.SelectedItem != null ? cbUndRuleset.SelectedItem.ToString() : "pvp-horde";
        if (string.IsNullOrEmpty(key)) {
            lblUndStatus.ForeColor = UiTheme.Amber;
            lblUndStatus.Text = "Paste your personal Undermine API key first (free Patreon login).";
            return;
        }
        btnTestUnd.Enabled = false;
        lblUndStatus.ForeColor = UiTheme.Sky;
        lblUndStatus.Text = string.Format("Fetching live {0}/{1} prices from api.undermine.exchange...", reg, rul);
        try {
            var sw = Stopwatch.StartNew();
            var res = await Task.Run(() => UndermineExchangeClient.FetchOrLoadPrices(key, reg, rul, true));
            sw.Stop();
            TestedUndermineResult = res;
            RequestedUndermineRefresh = true;
            lblUndStatus.ForeColor = UiTheme.Emerald;
            lblUndStatus.Text = string.Format("\u2713 Loaded {0:N0} items in {1}ms  \u2022  Snapshot: {2}",
                res.Prices.Count, sw.ElapsedMilliseconds, string.IsNullOrEmpty(res.LocalSnapshotLabel) ? "Live" : res.LocalSnapshotLabel);
        } catch (Exception ex) {
            lblUndStatus.ForeColor = UiTheme.Coral;
            lblUndStatus.Text = ex.Message;
        } finally {
            btnTestUnd.Enabled = true;
        }
    }

    private Button MakeBtn(string text, int x, int y, int w, int h) {
        var b = new Button { Text = text, Left = x, Top = y, Width = w, Height = h, FlatStyle = FlatStyle.Flat, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, Cursor = Cursors.Hand, UseMnemonic = false };
        b.FlatAppearance.BorderColor = UiTheme.BorderLight;
        b.FlatAppearance.MouseOverBackColor = UiTheme.SurfaceHover;
        return b;
    }

    private void ApplyAndClose() {
        PricingSource = useUndermine ? "Undermine" : "Auctionator";
        AuctionatorPath = txtAuc.Text.Trim();
        SelectedPriceDayIndex = Math.Max(0, cbPriceDay.SelectedIndex);
        UndermineApiKey = txtUndKey.Text.Trim();
        UndermineRegion = cbUndRegion.SelectedItem != null ? cbUndRegion.SelectedItem.ToString() : "usf";
        UndermineRuleset = cbUndRuleset.SelectedItem != null ? cbUndRuleset.SelectedItem.ToString() : "pvp-horde";
        AmmoMode = cbAmmo.SelectedItem != null ? cbAmmo.SelectedItem.ToString() : "Thorium";
        DemonicAsDark = chkDem.Checked;
        HideArrowType = chkHideArr.Checked;
        DialogResult = DialogResult.OK;
        Close();
    }
}

public class WclCombineDialog : Form {
    public string ImportedLogPath { get; private set; }
    public string MergeSummary { get; private set; }

    private string baseLogPath, baseLogLabel;
    private bool mergeIntoOpen = false;
    private bool credsExpanded = false;

    private Button btnModeMerge, btnModeNew, btnToggleCreds, btnImport, btnCancel;
    private Panel baseBadgePanel, slot3Panel, credsPanel;
    private Label lblSlot1, lblSlot2, lblSlot3, lblCredStatus, lblProg;
    private TextBox txtUrl1, txtUrl2, txtUrl3, txtClientId, txtClientSecret;
    private ComboBox cbSubdomain;

    public WclCombineDialog(string currentOpenLogPath, string currentOpenLogLabel) {
        baseLogPath = currentOpenLogPath ?? "";
        baseLogLabel = currentOpenLogLabel ?? "";
        bool hasOpen = !string.IsNullOrEmpty(baseLogPath) && File.Exists(baseLogPath);
        mergeIntoOpen = hasOpen;

        Text = "Import & Combine WarcraftLogs";
        Size = new Size(610, 520);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = UiTheme.Canvas;
        ForeColor = UiTheme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        HandleCreated += (s, e) => UiTheme.EnableDarkTitleBar(Handle);

        var topLine = new Panel { Dock = DockStyle.Top, Height = 3, BackColor = UiTheme.Sky };
        var lblTitle = new Label { Text = "IMPORT & COMBINE WARCRAFTLOGS", Left = 20, Top = 14, AutoSize = true, ForeColor = UiTheme.Gold, Font = new Font("Segoe UI", 11f, FontStyle.Bold), UseMnemonic = false };
        var lblSub = new Label { Text = "Import a single report, or combine your 20-man + 10-man splits into one unified raid night.", Left = 20, Top = 38, Width = 556, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.6f), UseMnemonic = false };

        // Simple 2-Button Mode Selector
        btnModeMerge = MakeBtn("Merge Split into Open Raid", 20, 68, 274, 34);
        btnModeMerge.Enabled = hasOpen;
        btnModeMerge.Click += (s, e) => { mergeIntoOpen = true; ApplyModeLayout(); };

        btnModeNew = MakeBtn("New Raid (1\u20133 WCL Links)", 302, 68, 274, 34);
        btnModeNew.Click += (s, e) => { mergeIntoOpen = false; ApplyModeLayout(); };

        // Current open raid badge (shown in Merge mode)
        baseBadgePanel = new DoubleBufferedPanel { Left = 20, Top = 112, Width = 556, Height = 32, BackColor = Color.Transparent };
        baseBadgePanel.Paint += (s, e) => {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            UiTheme.FillCard(g, new Rectangle(0, 0, baseBadgePanel.Width - 1, baseBadgePanel.Height - 1), 6, Color.FromArgb(20, 32, 46), Color.FromArgb(46, 94, 148));
            using (var fB = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var fN = new Font("Segoe UI", 8.5f))
            using (var brSky = new SolidBrush(UiTheme.Sky))
            using (var brTxt = new SolidBrush(UiTheme.TextPrimary))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap }) {
                g.DrawString("BASE RAID:", fB, brSky, new RectangleF(12, 0, 74, 32), sf);
                g.DrawString(string.IsNullOrEmpty(baseLogLabel) ? Path.GetFileName(baseLogPath) : baseLogLabel, fN, brTxt, new RectangleF(88, 0, baseBadgePanel.Width - 100, 32), sf);
            }
        };

        // URL Slot 1
        lblSlot1 = new Label { Left = 20, Top = 154, AutoSize = true, ForeColor = UiTheme.TextPrimary, Font = new Font("Segoe UI", 9f, FontStyle.Bold), UseMnemonic = false };
        txtUrl1 = new TextBox { Left = 20, Top = 175, Width = 556, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };
        txtUrl1.TextChanged += (s, e) => UpdateActionButtonLabel();

        // URL Slot 2 (Optional Split)
        lblSlot2 = new Label { Left = 20, Top = 208, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold), UseMnemonic = false };
        txtUrl2 = new TextBox { Left = 20, Top = 229, Width = 556, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };
        txtUrl2.TextChanged += (s, e) => UpdateActionButtonLabel();

        // URL Slot 3 (Only shown in New Raid mode for 20m + 10m A + 10m B!)
        slot3Panel = new Panel { Left = 20, Top = 262, Width = 556, Height = 50, BackColor = Color.Transparent };
        lblSlot3 = new Label { Text = "Split / 10-Man #3 WCL URL or Code (Optional):", Left = 0, Top = 0, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold), UseMnemonic = false };
        txtUrl3 = new TextBox { Left = 0, Top = 21, Width = 556, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };
        txtUrl3.TextChanged += (s, e) => UpdateActionButtonLabel();
        slot3Panel.Controls.AddRange(new Control[] { lblSlot3, txtUrl3 });

        // Reassuring Smart-Dedup Notice Card
        var smartNote = new DoubleBufferedPanel { Left = 20, Top = 320, Width = 556, Height = 36, BackColor = Color.Transparent };
        smartNote.Paint += (s, e) => {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            UiTheme.FillCard(g, new Rectangle(0, 0, smartNote.Width - 1, smartNote.Height - 1), 6, Color.FromArgb(18, 36, 32), Color.FromArgb(36, 108, 82));
            using (var fB = new Font("Segoe UI", 8.3f, FontStyle.Bold))
            using (var brEm = new SolidBrush(UiTheme.Emerald))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center }) {
                g.DrawString("\u2713  Smart Merge: Shared 20-man pulls are auto-deduplicated; parallel 10-mans stay separate.", fB, brEm, new RectangleF(12, 0, smartNote.Width - 20, 36), sf);
            }
        };

        // Collapsible API Credentials Bar
        var credHeader = new Panel { Left = 20, Top = 366, Width = 556, Height = 28, BackColor = Color.Transparent };
        lblCredStatus = new Label { Left = 0, Top = 5, Width = 440, Height = 18, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold), UseMnemonic = false };
        btnToggleCreds = MakeBtn("Edit API Key", 456, 2, 100, 24);
        btnToggleCreds.Font = new Font("Segoe UI", 8f);
        btnToggleCreds.Click += (s, e) => { credsExpanded = !credsExpanded; ApplyModeLayout(); };
        credHeader.Controls.AddRange(new Control[] { lblCredStatus, btnToggleCreds });

        credsPanel = new Panel { Left = 20, Top = 396, Width = 556, Height = 108, BackColor = Color.Transparent };
        var lCid = new Label { Text = "WCL Client ID:", Left = 0, Top = 2, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.3f, FontStyle.Bold) };
        var lnkApi = new LinkLabel { Text = "Get Free API Key (30 sec)", Left = 420, Top = 2, AutoSize = true, LinkColor = UiTheme.Sky, ActiveLinkColor = UiTheme.Gold, Font = new Font("Segoe UI", 8.3f, FontStyle.Bold) };
        lnkApi.LinkClicked += (s, e) => { try { Process.Start("https://www.warcraftlogs.com/api/clients/"); } catch { } };
        txtClientId = new TextBox { Left = 0, Top = 21, Width = 434, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle };
        cbSubdomain = new ComboBox { Left = 442, Top = 20, Width = 114, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat };
        UiTheme.StyleDarkCombo(cbSubdomain);
        cbSubdomain.Items.AddRange(new object[] { "forever", "fresh", "vanilla", "classic", "sod", "www" });
        cbSubdomain.SelectedIndex = 0;
        var lSec = new Label { Text = "WCL Client Secret (saved locally in wcl_config.ini):", Left = 0, Top = 54, AutoSize = true, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 8.3f, FontStyle.Bold) };
        txtClientSecret = new TextBox { Left = 0, Top = 73, Width = 556, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true };
        credsPanel.Controls.AddRange(new Control[] { lCid, lnkApi, txtClientId, cbSubdomain, lSec, txtClientSecret });

        lblProg = new Label { Text = "", Left = 20, Top = 404, Width = 556, Height = 20, ForeColor = UiTheme.Sky, Font = new Font("Segoe UI", 8.5f), AutoEllipsis = true, UseMnemonic = false };

        btnImport = MakeBtn("Combine & Run Audit", 308, 432, 174, 34);
        btnImport.BackColor = UiTheme.EmeraldBtn;
        btnImport.FlatAppearance.BorderColor = UiTheme.Emerald;
        btnImport.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        btnImport.Click += async (s, e) => await DoImportAsync();

        btnCancel = MakeBtn("Cancel", 490, 432, 86, 34);
        btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.AddRange(new Control[] {
            topLine, lblTitle, lblSub, btnModeMerge, btnModeNew, baseBadgePanel,
            lblSlot1, txtUrl1, lblSlot2, txtUrl2, slot3Panel, smartNote,
            credHeader, credsPanel, lblProg, btnImport, btnCancel
        });

        string cid, csec, csub;
        WarcraftLogsImporter.LoadCredentials(out cid, out csec, out csub);
        txtClientId.Text = cid;
        txtClientSecret.Text = csec;
        int si = cbSubdomain.Items.IndexOf(csub);
        if (si >= 0) cbSubdomain.SelectedIndex = si;
        credsExpanded = string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(csec);

        // Reposition dynamic elements cleanly on mode/creds toggle
        smartNote.Tag = "SMARTNOTE";
        credHeader.Tag = "CREDHEADER";
        ApplyModeLayout();
    }

    private Button MakeBtn(string text, int x, int y, int w, int h) {
        var b = new Button { Text = text, Left = x, Top = y, Width = w, Height = h, FlatStyle = FlatStyle.Flat, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, Cursor = Cursors.Hand, UseMnemonic = false };
        b.FlatAppearance.BorderColor = UiTheme.BorderLight;
        b.FlatAppearance.MouseOverBackColor = UiTheme.SurfaceHover;
        return b;
    }

    private void StyleModeToggle(Button b, bool active) {
        b.BackColor = active ? Color.FromArgb(30, 54, 84) : UiTheme.Surface;
        b.ForeColor = active ? UiTheme.Gold : UiTheme.TextSecondary;
        b.Font = new Font("Segoe UI", 9.2f, active ? FontStyle.Bold : FontStyle.Regular);
        b.FlatAppearance.BorderColor = active ? UiTheme.Gold : UiTheme.Border;
    }

    private void UpdateActionButtonLabel() {
        int extra = 0;
        if (!string.IsNullOrWhiteSpace(txtUrl1.Text)) extra++;
        if (!string.IsNullOrWhiteSpace(txtUrl2.Text)) extra++;
        if (!mergeIntoOpen && !string.IsNullOrWhiteSpace(txtUrl3.Text)) extra++;
        bool combining = mergeIntoOpen || extra >= 2;
        btnImport.Text = combining ? "Combine & Run Audit" : "Import & Run Audit";
    }

    private void ApplyModeLayout() {
        StyleModeToggle(btnModeMerge, mergeIntoOpen);
        StyleModeToggle(btnModeNew, !mergeIntoOpen);

        baseBadgePanel.Visible = mergeIntoOpen;
        slot3Panel.Visible = !mergeIntoOpen;

        int y = mergeIntoOpen ? 154 : 114;
        lblSlot1.Text = mergeIntoOpen ? "Other 10-Man / Split WCL URL or Code:" : "Primary Report (20-Man or Raid) WCL URL or Code:";
        lblSlot1.Top = y; txtUrl1.Top = y + 21; y += 56;

        lblSlot2.Text = mergeIntoOpen ? "Second Split WCL URL or Code (Optional):" : "Split / 10-Man #2 WCL URL or Code (Optional):";
        lblSlot2.Top = y; txtUrl2.Top = y + 21; y += 56;

        if (!mergeIntoOpen) {
            slot3Panel.Top = y;
            y += 56;
        }

        foreach (Control c in Controls) {
            if ((c.Tag as string) == "SMARTNOTE") { c.Top = y; y += 44; }
            if ((c.Tag as string) == "CREDHEADER") { c.Top = y; y += 30; }
        }

        bool hasCreds = !string.IsNullOrWhiteSpace(txtClientId.Text) && !string.IsNullOrWhiteSpace(txtClientSecret.Text);
        string sub = cbSubdomain.SelectedItem != null ? cbSubdomain.SelectedItem.ToString() : "forever";
        lblCredStatus.Text = hasCreds
            ? string.Format("WCL API Key: Saved \u2713   \u2022   Subdomain: {0}", sub)
            : "WCL API Key: Required (free 30-second setup at warcraftlogs.com)";
        lblCredStatus.ForeColor = hasCreds ? UiTheme.Emerald : UiTheme.Amber;
        btnToggleCreds.Text = credsExpanded ? "Hide API Key" : "Edit API Key";

        credsPanel.Visible = credsExpanded;
        if (credsExpanded) { credsPanel.Top = y; y += 110; }

        lblProg.Top = y + 2;
        btnImport.Top = y + 26;
        btnCancel.Top = y + 26;
        ClientSize = new Size(596, y + 74);
        UpdateActionButtonLabel();
    }

    private async Task DoImportAsync() {
        var urls = new List<string>();
        if (!string.IsNullOrWhiteSpace(txtUrl1.Text)) urls.Add(txtUrl1.Text.Trim());
        if (!string.IsNullOrWhiteSpace(txtUrl2.Text)) urls.Add(txtUrl2.Text.Trim());
        if (!mergeIntoOpen && !string.IsNullOrWhiteSpace(txtUrl3.Text)) urls.Add(txtUrl3.Text.Trim());

        string cid = txtClientId.Text.Trim();
        string csec = txtClientSecret.Text.Trim();
        string sub = cbSubdomain.SelectedItem != null ? cbSubdomain.SelectedItem.ToString() : "forever";

        if (urls.Count == 0) {
            MessageBox.Show(this, "Paste at least one WarcraftLogs report URL or code.", "Missing Report");
            return;
        }
        if (string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(csec)) {
            credsExpanded = true;
            ApplyModeLayout();
            MessageBox.Show(this, "Enter your free WarcraftLogs API Client ID and Secret.\nClick 'Get Free API Key (30 sec)' to create one in your WCL account settings.", "WCL API Key Required");
            return;
        }
        WarcraftLogsImporter.SaveCredentials(cid, csec, sub);
        btnImport.Enabled = false;
        btnCancel.Enabled = false;
        lblProg.ForeColor = UiTheme.Sky;
        try {
            string useBase = mergeIntoOpen ? baseLogPath : null;
            string mSum = "";
            string path = await Task.Run(() => WarcraftLogsImporter.ImportCombinedRaid(useBase, urls, sub, cid, csec, msg => {
                try { Invoke(new Action(() => lblProg.Text = msg)); } catch { }
            }, out mSum));
            ImportedLogPath = path;
            MergeSummary = mSum;
            DialogResult = DialogResult.OK;
            Close();
        } catch (Exception ex) {
            lblProg.ForeColor = UiTheme.Coral;
            lblProg.Text = "Import failed — see details.";
            MessageBox.Show(this, ex.Message, "WarcraftLogs Import Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            btnImport.Enabled = true;
            btnCancel.Enabled = true;
        }
    }
}

public class OverviewDashboard : DoubleBufferedPanel {
    private AuditSummary summary;
    private string pricingLabel = "Latest Live Scan";
    private bool anon = false;

    private List<KeyValuePair<Rectangle, RaiderResult>> raiderHits = new List<KeyValuePair<Rectangle, RaiderResult>>();
    private List<KeyValuePair<Rectangle, BossAuditResult>> bossHits = new List<KeyValuePair<Rectangle, BossAuditResult>>();
    private Rectangle hoveredRect = Rectangle.Empty;

    public event Action<RaiderResult> RaiderClicked;
    public event Action<BossAuditResult> BossClicked;

    public OverviewDashboard() {
        BackColor = UiTheme.Canvas;
        Cursor = Cursors.Default;
        MouseMove += (s, e) => {
            Rectangle found = Rectangle.Empty;
            foreach (var kv in raiderHits) if (kv.Key.Contains(e.Location)) { found = kv.Key; break; }
            if (found.IsEmpty) foreach (var kv in bossHits) if (kv.Key.Contains(e.Location)) { found = kv.Key; break; }
            Cursor = found.IsEmpty ? Cursors.Default : Cursors.Hand;
            if (found != hoveredRect) { hoveredRect = found; Invalidate(); }
        };
        MouseLeave += (s, e) => { if (!hoveredRect.IsEmpty) { hoveredRect = Rectangle.Empty; Cursor = Cursors.Default; Invalidate(); } };
        MouseClick += (s, e) => {
            foreach (var kv in raiderHits) {
                if (kv.Key.Contains(e.Location)) { if (RaiderClicked != null) RaiderClicked(kv.Value); return; }
            }
            foreach (var kv in bossHits) {
                if (kv.Key.Contains(e.Location)) { if (BossClicked != null) BossClicked(kv.Value); return; }
            }
        };
    }

    public void SetData(AuditSummary s, string pricing, bool hideNames) {
        summary = s;
        pricingLabel = pricing;
        anon = hideNames;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        raiderHits.Clear();
        bossHits.Clear();

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int pad = 18, gap = 14;
        int w = Width - pad * 2;
        if (w < 500) return;

        using (var fLbl = new Font("Segoe UI", 8f, FontStyle.Bold))
        using (var fKpi = new Font("Segoe UI", 17f, FontStyle.Bold))
        using (var fSub = new Font("Segoe UI", 8.5f, FontStyle.Regular))
        using (var fHdr = new Font("Segoe UI", 9.5f, FontStyle.Bold))
        using (var fRow = new Font("Segoe UI", 9f, FontStyle.Regular))
        using (var fRowB = new Font("Segoe UI", 9f, FontStyle.Bold))
        using (var fSmall = new Font("Segoe UI", 8.2f, FontStyle.Regular))
        using (var brPri = new SolidBrush(UiTheme.TextPrimary))
        using (var brSec = new SolidBrush(UiTheme.TextSecondary))
        using (var brMut = new SolidBrush(UiTheme.TextMuted))
        using (var brGold = new SolidBrush(UiTheme.Gold))
        using (var sfLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        using (var sfRight = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap }) {

            if (summary == null || summary.Rows.Count == 0) {
                var emptyRect = new Rectangle(pad, pad, w, Math.Max(220, Height - pad * 2));
                UiTheme.FillCard(g, emptyRect, 12, UiTheme.Surface, UiTheme.Border);
                using (var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString("Ready to Audit Your Raid", fKpi, brGold, new Rectangle(emptyRect.X, emptyRect.Y + 60, emptyRect.Width, 36), sfC);
                    g.DrawString("Pick a raid night in the top bar (or click Import WCL) and press Run Audit.\nYou'll get an instant overview of gold spent, biggest mistakes, and per-boss costs.", fRow, brSec, new Rectangle(emptyRect.X + 40, emptyRect.Y + 104, emptyRect.Width - 80, 56), sfC);
                }
                return;
            }

            // ROW 1: 4 Elevated KPI Cards with colored left accent stripes
            int kpiH = 92;
            int kpiW = (w - gap * 3) / 4;
            int y = pad;

            string zoneMain = summary.ZonesFound.Count > 0 ? summary.ZonesFound[0] : "Raid";
            if (summary.ZonesFound.Contains("Hyjal Summit") && summary.ZonesFound.Contains("The Barrow Deeps")) zoneMain = "Hyjal + Barrow Deeps";
            else if (summary.ZonesFound.Contains("Hyjal Summit")) zoneMain = "Hyjal Summit";
            string shortDate = summary.RaidDateLabel.Replace(", 2026", "").Replace(", 2025", "").Replace(", 2027", "");
            string sub1 = string.Format("{0}  \u2022  {1}  ({2})", shortDate, summary.DurationLabel, summary.TimeRangeLabel);
            DrawAccentKpi(g, new Rectangle(pad, y, kpiW, kpiH), UiTheme.Sky, "RAID SESSION  (" + summary.TotalPulls + " PULLS)", zoneMain, sub1, UiTheme.Sky, fLbl, fKpi, fSub);

            double avgRaider = summary.GuildTotalG / Math.Max(1, summary.Rows.Count);
            string shortPrice = pricingLabel == "Latest Live Scan" ? "Live AH" : pricingLabel;
            string sub2 = string.Format("{0:0.0}g avg  \u2022  {1} raiders  \u2022  {2}", avgRaider, summary.Rows.Count, shortPrice);
            DrawAccentKpi(g, new Rectangle(pad + (kpiW + gap), y, kpiW, kpiH), UiTheme.Gold, "GUILD CONSUME SPEND", string.Format("{0:N1}g", summary.GuildTotalG), sub2, UiTheme.Gold, fLbl, fKpi, fSub);

            int cleanCount = summary.Rows.Count(x => x.Grade.StartsWith("A"));
            int cleanPct = (int)Math.Round(cleanCount * 100.0 / Math.Max(1, summary.Rows.Count));
            Color hygCol = cleanPct >= 80 ? UiTheme.Emerald : cleanPct >= 60 ? UiTheme.Amber : UiTheme.Coral;
            string sub3 = string.Format("{0} missing core ench  \u2022  {1} unflasked pulls", summary.TotalMissingEnchRaiders, summary.TotalUnflaskedPulls);
            DrawAccentKpi(g, new Rectangle(pad + (kpiW + gap) * 2, y, kpiW, kpiH), hygCol, "RAID PREP GRADE (A / A+)", string.Format("{0}% Clean", cleanPct), sub3, hygCol, fLbl, fKpi, fSub);

            int totalPots = summary.Rows.Sum(x => x.TotalPotionsUsed);
            int totalDeaths = summary.Rows.Sum(x => x.BossDeaths);
            string sub4 = string.Format("{0} total deaths  \u2022  {1} early no-defensive", totalDeaths, summary.TotalNoDefDeaths);
            DrawAccentKpi(g, new Rectangle(pad + (kpiW + gap) * 3, y, kpiW, kpiH), UiTheme.Purple, "COMBAT & MANA POTIONS", string.Format("{0:N0} used", totalPots), sub4, UiTheme.TextPrimary, fLbl, fKpi, fSub);

            y += kpiH + gap;

            // ROW 2: Top Spenders Visual Bar Chart (Left 52%) + Plain-English Raid Issues Callouts (Right 48%)
            int availH = Math.Max(360, Height - y - pad);
            int row2H = Math.Min(320, (int)(availH * 0.57));
            int row3H = Math.Max(160, availH - row2H - gap);

            int leftW = (int)(w * 0.52);
            int rightW = w - leftW - gap;

            // --- Left Card: Top 8 Spenders ---
            var spendRect = new Rectangle(pad, y, leftW, row2H);
            UiTheme.FillCard(g, spendRect, 10, UiTheme.Surface, UiTheme.Border);
            g.DrawString("TOP CONSUME SPENDERS", fHdr, brGold, spendRect.X + 16, spendRect.Y + 13);
            g.DrawString("Click any bar to inspect", fSmall, brMut, new RectangleF(spendRect.Right - 170, spendRect.Y + 14, 154, 16), sfRight);

            int topN = Math.Min(8, summary.Rows.Count);
            double maxG = summary.Rows.Count > 0 ? Math.Max(1.0, summary.Rows[0].TotalG) : 1.0;
            int barAreaY = spendRect.Y + 42;
            int slotH = Math.Max(26, (row2H - 52) / Math.Max(1, topN));
            for (int i = 0; i < topN; i++) {
                var r = summary.Rows[i];
                int ry = barAreaY + i * slotH;
                var hitR = new Rectangle(spendRect.X + 8, ry, spendRect.Width - 16, slotH - 2);
                raiderHits.Add(new KeyValuePair<Rectangle, RaiderResult>(hitR, r));
                if (hoveredRect == hitR) {
                    using (var brHov = new SolidBrush(UiTheme.SurfaceHover))
                    using (var pHov = UiTheme.RoundRect(hitR, 6)) g.FillPath(brHov, pHov);
                }

                Color clsCol;
                if (!UiTheme.ClassColors.TryGetValue(r.ClassName, out clsCol)) clsCol = UiTheme.TextPrimary;
                string label = anon ? (r.ClassName + " (" + r.BaseRole.Replace(" DPS", "") + ")") : r.Name;
                g.DrawString((i + 1).ToString(), fSmall, brMut, new RectangleF(spendRect.X + 12, ry, 18, slotH - 2), sfRight);
                using (var brCls = new SolidBrush(clsCol)) {
                    g.DrawString(label, fRowB, brCls, new RectangleF(spendRect.X + 36, ry, 134, slotH - 2), sfLeft);
                }

                int bx = spendRect.X + 174;
                int bwMax = Math.Max(60, spendRect.Width - 294);
                int bh = Math.Min(15, slotH - 11);
                int by = ry + (slotH - 2 - bh) / 2;
                using (var brTrack = new SolidBrush(Color.FromArgb(26, 33, 48)))
                using (var pTrk = UiTheme.RoundRect(new Rectangle(bx, by, bwMax, bh), 4)) g.FillPath(brTrack, pTrk);

                int fillW = Math.Max(6, (int)Math.Round(bwMax * (r.TotalG / maxG)));
                using (var brFill = new SolidBrush(Color.FromArgb(215, clsCol.R, clsCol.G, clsCol.B)))
                using (var pFil = UiTheme.RoundRect(new Rectangle(bx, by, fillW, bh), 4)) g.FillPath(brFill, pFil);

                string gTxt = string.Format("{0:0.0}g", r.TotalG);
                g.DrawString(gTxt, fRowB, brGold, new RectangleF(spendRect.Right - 116, ry, 58, slotH - 2), sfRight);
                g.DrawString(string.Format("{0:0.0}/p", r.PerPullG), fSmall, brMut, new RectangleF(spendRect.Right - 56, ry, 42, slotH - 2), sfRight);
            }

            // --- Right Card: Plain-English Raid Issues & Action Items ---
            var issRect = new Rectangle(pad + leftW + gap, y, rightW, row2H);
            UiTheme.FillCard(g, issRect, 10, UiTheme.Surface, UiTheme.Border);
            g.DrawString("KEY ERRORS & ACTION ITEMS", fHdr, brGold, issRect.X + 16, issRect.Y + 13);
            g.DrawString("Click any flagged item to inspect", fSmall, brMut, new RectangleF(issRect.Right - 200, issRect.Y + 14, 184, 16), sfRight);

            var callouts = BuildOverviewCallouts();
            int iy = issRect.Y + 42;
            int itemMax = Math.Min(callouts.Count, Math.Max(4, (row2H - 52) / 34));
            using (var fTag = new Font("Segoe UI", 7.2f, FontStyle.Bold)) {
                for (int i = 0; i < itemMax; i++) {
                    var c = callouts[i];
                    var cRect = new Rectangle(issRect.X + 12, iy, issRect.Width - 24, 30);
                    if (c.Raider != null) raiderHits.Add(new KeyValuePair<Rectangle, RaiderResult>(cRect, c.Raider));
                    bool isHov = (c.Raider != null && hoveredRect == cRect);
                    Color bgC = isHov ? UiTheme.SurfaceHover : Color.FromArgb(26, 32, 46);
                    using (var brC = new SolidBrush(bgC))
                    using (var pC = UiTheme.RoundRect(cRect, 6)) g.FillPath(brC, pC);

                    var tagRect = new Rectangle(cRect.X + 8, cRect.Y + 6, 54, 18);
                    Color tagBg = Color.FromArgb(38, c.SeverityColor.R, c.SeverityColor.G, c.SeverityColor.B);
                    Color tagBdr = Color.FromArgb(120, c.SeverityColor.R, c.SeverityColor.G, c.SeverityColor.B);
                    UiTheme.DrawPill(g, tagRect, c.Tag, c.SeverityColor, tagBg, tagBdr, fTag);

                    g.DrawString(c.Text, fRow, brPri, new RectangleF(cRect.X + 70, cRect.Y, cRect.Width - 82, cRect.Height), sfLeft);
                    iy += 34;
                }
            }

            y += row2H + gap;

            // ROW 3: Role Spend Breakdown (Left) + Costliest Bosses (Right)
            var roleRect = new Rectangle(pad, y, leftW, row3H);
            UiTheme.FillCard(g, roleRect, 10, UiTheme.Surface, UiTheme.Border);
            g.DrawString("AVERAGE SPEND BY ROLE  &  CATEGORY MIX", fHdr, brGold, roleRect.X + 16, roleRect.Y + 12);

            // Stacked guild category bar with clean rounded ends
            double totFlk = summary.Rows.Sum(x => x.FlaskG);
            double totElx = summary.Rows.Sum(x => x.ElixirG);
            double totPot = summary.Rows.Sum(x => x.PotionG);
            double totMsc = summary.Rows.Sum(x => x.MiscG);
            double totAll = Math.Max(1.0, totFlk + totElx + totPot + totMsc);
            int sbX = roleRect.X + 16, sbY = roleRect.Y + 38, sbW = roleRect.Width - 32, sbH = 12;
            int wF = (int)Math.Round(sbW * totFlk / totAll);
            int wE = (int)Math.Round(sbW * totElx / totAll);
            int wP = (int)Math.Round(sbW * totPot / totAll);
            int wM = Math.Max(0, sbW - wF - wE - wP);
            var stState = g.Save();
            using (var clipPath = UiTheme.RoundRect(new Rectangle(sbX, sbY, sbW, sbH), 5)) {
                g.SetClip(clipPath);
                int cx = sbX;
                using (var b1 = new SolidBrush(UiTheme.Purple))  { g.FillRectangle(b1, cx, sbY, wF, sbH); cx += wF; }
                using (var b2 = new SolidBrush(UiTheme.Emerald)) { g.FillRectangle(b2, cx, sbY, wE, sbH); cx += wE; }
                using (var b3 = new SolidBrush(UiTheme.Sky))     { g.FillRectangle(b3, cx, sbY, wP, sbH); cx += wP; }
                using (var b4 = new SolidBrush(UiTheme.Gold))    { g.FillRectangle(b4, cx, sbY, wM, sbH); }
            }
            g.Restore(stState);
            string mixTxt = string.Format("Flasks {0:0}g ({1:0}%)   \u2022   Elixirs {2:0}g ({3:0}%)   \u2022   Potions {4:0}g ({5:0}%)   \u2022   Misc/Runes {6:0}g ({7:0}%)",
                totFlk, totFlk * 100 / totAll, totElx, totElx * 100 / totAll, totPot, totPot * 100 / totAll, totMsc, totMsc * 100 / totAll);
            g.DrawString(mixTxt, fSmall, brSec, sbX, sbY + 16);

            var roleGroups = summary.Rows.GroupBy(r => r.BaseRole)
                .Select(gr => new { Role = gr.Key, Cnt = gr.Count(), Avg = Math.Round(gr.Average(x => x.TotalG), 1) })
                .OrderByDescending(x => x.Avg).ToList();
            double maxRoleAvg = roleGroups.Count > 0 ? Math.Max(1.0, roleGroups[0].Avg) : 1.0;
            int ry0 = roleRect.Y + 76;
            int rStep = Math.Max(22, (row3H - 86) / Math.Max(1, roleGroups.Count));
            for (int i = 0; i < roleGroups.Count; i++) {
                var rg = roleGroups[i];
                int ryy = ry0 + i * rStep;
                g.DrawString(string.Format("{0} ({1})", rg.Role, rg.Cnt), fRowB, brPri, new RectangleF(roleRect.X + 16, ryy, 128, rStep), sfLeft);
                int rbx = roleRect.X + 148;
                int rbw = Math.Max(60, roleRect.Width - 246);
                int rbh = 12;
                int rby = ryy + (rStep - rbh) / 2;
                using (var brTr = new SolidBrush(Color.FromArgb(26, 33, 48)))
                using (var pTr = UiTheme.RoundRect(new Rectangle(rbx, rby, rbw, rbh), 4)) g.FillPath(brTr, pTr);
                int fw = Math.Max(6, (int)Math.Round(rbw * (rg.Avg / maxRoleAvg)));
                Color rc = i == 0 ? UiTheme.Gold : i == 1 ? UiTheme.Sky : i == 2 ? UiTheme.Emerald : UiTheme.Purple;
                using (var brF = new SolidBrush(rc))
                using (var pF = UiTheme.RoundRect(new Rectangle(rbx, rby, fw, rbh), 4)) g.FillPath(brF, pF);
                g.DrawString(string.Format("{0:0.0}g avg", rg.Avg), fRowB, brGold, new RectangleF(roleRect.Right - 90, ryy, 74, rStep), sfRight);
            }

            // --- Right Card: Costliest Bosses ---
            var bossRect = new Rectangle(pad + leftW + gap, y, rightW, row3H);
            UiTheme.FillCard(g, bossRect, 10, UiTheme.Surface, UiTheme.Border);
            g.DrawString("COSTLIEST BOSSES (IN-FIGHT & PRE-PULL)", fHdr, brGold, bossRect.X + 16, bossRect.Y + 12);
            g.DrawString("Click to inspect pull breakdown", fSmall, brMut, new RectangleF(bossRect.Right - 190, bossRect.Y + 13, 174, 16), sfRight);

            var realBosses = summary.Bosses.Where(x => !x.IsBetweenBossRow).OrderByDescending(x => x.TotalG).Take(5).ToList();
            double maxBG = realBosses.Count > 0 ? Math.Max(1.0, realBosses[0].TotalG) : 1.0;
            int by0 = bossRect.Y + 38;
            int bStep = Math.Max(24, (row3H - 48) / Math.Max(1, realBosses.Count));
            for (int i = 0; i < realBosses.Count; i++) {
                var b = realBosses[i];
                int byy = by0 + i * bStep;
                var bhRect = new Rectangle(bossRect.X + 8, byy, bossRect.Width - 16, bStep - 2);
                bossHits.Add(new KeyValuePair<Rectangle, BossAuditResult>(bhRect, b));
                if (hoveredRect == bhRect) {
                    using (var brHov = new SolidBrush(UiTheme.SurfaceHover))
                    using (var pHov = UiTheme.RoundRect(bhRect, 6)) g.FillPath(brHov, pHov);
                }
                bool bossClean = (b.ErrorSummary == "Clean");
                Color dotCol = !b.Killed ? UiTheme.Coral : (bossClean ? UiTheme.Emerald : UiTheme.Amber);
                using (var brDot = new SolidBrush(dotCol)) g.FillEllipse(brDot, bossRect.X + 16, byy + (bStep - 2 - 7) / 2, 7, 7);
                g.DrawString(b.BossName, fRowB, brPri, new RectangleF(bossRect.X + 30, byy, 174, bStep - 2), sfLeft);
                int bbx = bossRect.X + 208;
                int bbw = Math.Max(50, bossRect.Width - 318);
                int bbh = 12;
                int bby = byy + (bStep - 2 - bbh) / 2;
                using (var brTr = new SolidBrush(Color.FromArgb(26, 33, 48)))
                using (var pTr = UiTheme.RoundRect(new Rectangle(bbx, bby, bbw, bbh), 4)) g.FillPath(brTr, pTr);
                int fw = Math.Max(6, (int)Math.Round(bbw * (b.TotalG / maxBG)));
                Color bc = b.Killed ? UiTheme.Emerald : UiTheme.Coral;
                using (var brF = new SolidBrush(bc))
                using (var pF = UiTheme.RoundRect(new Rectangle(bbx, bby, fw, bbh), 4)) g.FillPath(brF, pF);
                g.DrawString(string.Format("{0:0.0}g", b.TotalG), fRowB, brGold, new RectangleF(bossRect.Right - 104, byy, 58, bStep - 2), sfRight);
                g.DrawString(string.Format("{0}p", b.Pulls), fSmall, brMut, new RectangleF(bossRect.Right - 44, byy, 28, bStep - 2), sfRight);
            }
        }
    }

    private class CalloutItem {
        public Color SeverityColor;
        public string Tag;
        public string Text;
        public RaiderResult Raider;
    }

    private List<CalloutItem> BuildOverviewCallouts() {
        var list = new List<CalloutItem>();
        foreach (var r in summary.Rows.Where(x => x.BadGearPulls > 0).OrderByDescending(x => x.BadGearPulls)) {
            string who = anon ? (r.ClassName + " (" + r.BaseRole + ")") : r.Name;
            list.Add(new CalloutItem { SeverityColor = UiTheme.Coral, Tag = "GEAR", Text = string.Format("{0} \u2014 {1}", who, r.BadGearNotes), Raider = r });
        }
        foreach (var r in summary.Rows.Where(x => x.UnflaskedPulls > 0).OrderByDescending(x => x.UnflaskedPulls)) {
            string who = anon ? (r.ClassName + " (" + r.BaseRole + ")") : r.Name;
            list.Add(new CalloutItem { SeverityColor = UiTheme.Coral, Tag = "FLASK", Text = string.Format("{0} unflasked on {1}/{2} boss pulls", who, r.UnflaskedPulls, r.Pulls), Raider = r });
        }
        foreach (var r in summary.Rows.Where(x => x.MissingEnchants != "None" && !x.MissingEnchants.EndsWith("*"))) {
            string who = anon ? (r.ClassName + " (" + r.BaseRole + ")") : r.Name;
            list.Add(new CalloutItem { SeverityColor = UiTheme.Amber, Tag = "ENCH", Text = string.Format("{0} missing core enchants: {1}", who, r.MissingEnchants), Raider = r });
        }
        foreach (var r in summary.Rows.Where(x => x.TotalPotionsUsed == 0 && x.Pulls >= 3)) {
            string who = anon ? (r.ClassName + " (" + r.BaseRole + ")") : r.Name;
            list.Add(new CalloutItem { SeverityColor = UiTheme.Amber, Tag = "0 POTS", Text = string.Format("{0} used 0 potions across {1} boss pulls", who, r.Pulls), Raider = r });
        }
        foreach (var r in summary.Rows.Where(x => x.NoDefDeaths >= 2).OrderByDescending(x => x.NoDefDeaths)) {
            string who = anon ? (r.ClassName + " (" + r.BaseRole + ")") : r.Name;
            list.Add(new CalloutItem { SeverityColor = UiTheme.Amber, Tag = "DEATHS", Text = string.Format("{0} had {1} early deaths without using a defensive", who, r.NoDefDeaths), Raider = r });
        }
        if (summary.TotalMissingEnchRaiders == 0 && list.Count < 7) {
            list.Add(new CalloutItem { SeverityColor = UiTheme.Emerald, Tag = "CLEAN", Text = "0 raiders missing core enchants across the entire raid!" });
        }
        if (list.Count == 0) {
            list.Add(new CalloutItem { SeverityColor = UiTheme.Emerald, Tag = "CLEAN", Text = "Clean raid! No major gear, flask, enchant, or potion issues flagged." });
        }
        return list;
    }

    private void DrawAccentKpi(Graphics g, Rectangle r, Color accent, string title, string value, string sub, Color valCol, Font fLbl, Font fVal, Font fSub) {
        UiTheme.FillCard(g, r, 10, UiTheme.Surface, UiTheme.Border);
        using (var brAcc = new SolidBrush(accent)) g.FillRectangle(brAcc, r.X + 1, r.Y + 12, 3, r.Height - 24);
        using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        using (var brLbl = new SolidBrush(UiTheme.TextMuted))
        using (var brVal = new SolidBrush(valCol))
        using (var brSub = new SolidBrush(UiTheme.TextSecondary)) {
            g.DrawString(title, fLbl, brLbl, new RectangleF(r.X + 16, r.Y + 11, r.Width - 24, 16), sf);
            g.DrawString(value, fVal, brVal, new RectangleF(r.X + 15, r.Y + 28, r.Width - 22, 32), sf);
            g.DrawString(sub, fSub, brSub, new RectangleF(r.X + 16, r.Y + 63, r.Width - 24, 18), sf);
        }
    }
}

public class MainForm : Form {
    // Navigation & Views
    private int activeNav = 0; // 0=Overview, 1=Spend, 2=Hygiene, 3=ByBoss
    private string[] navBadges = new string[4];
    private Color[] navBadgeColors = new Color[4];
    private Panel sidebarPanel, topBarPanel, contentHost, tableWorkspace, filterBarPanel, liveCardPanel;
    private Button navOverview, navSpend, navHygiene, navBosses;
    private Button btnLiveWatch, btnInstallAddon, btnSettings;
    private OverviewDashboard overviewPanel;

    // Top Context Bar
    private ComboBox cbLog, cbZone;
    private Button btnBrowseLog, btnImportWcl, btnRun, btnAnonPill, btnCopyMd, btnExportCsv;
    private Label lblStatus;
    private ToolTip tip;
    private bool suppressAutoRun = true;

    // Filter Toolbar above Tables
    private TextBox txtSearch;
    private Button btnClearSearch;
    private bool isSearchPlaceholder = true;
    private string searchPlaceholderText = "Search raider or class...";
    private FlowLayoutPanel filterPillsFlow;
    private Button btnToggleInspector;
    private string activeFilterPill = "All";
    private bool inspectorCollapsed = false;

    // Tables & Bottom Inspector Drawer
    private SplitContainer mainSplit, detailSplit;
    private DataGridView gridSpend, gridHygiene, gridBosses, gridPlayerConsumes, gridPlayerGear;
    private Label lblDetailTitle, lblDetailMeta, lblLeftHdr, lblGearHdr;
    private ComboBox cbGearSpec;
    private Button btnCopyCardImg, btnSaveCardImg, btnCopyPlayer;

    // Persisted Settings
    private string pricingSource = "Auctionator";
    private string auctionatorPath = "";
    private string undermineApiKey = "";
    private string undermineRegion = "usf";
    private string undermineRuleset = "pvp-horde";
    private string undermineSnapshotLabel = "";
    private List<string> priceDayLabels = new List<string> { "Latest Live Scan" };
    private int selectedPriceDayIdx = 0;
    private string ammoMode = "Thorium";
    private bool anonMode = false;
    private bool demonicAsDark = true;
    private bool hideArrowType = true;

    // Live Watch & Data State
    private System.Windows.Forms.Timer liveTimer;
    private NotifyIcon trayIcon;
    private bool liveWatchEnabled = false;
    private bool liveParseRunning = false;
    private string liveTrackedLog = "";
    private long liveLastLength = 0;
    private DateTime liveLastSyncTime = DateTime.MinValue;
    private Dictionary<string, AuctionatorEntry> cachedPrices;
    private string cachedAucPath = "";
    private AuditSummary lastSummary;
    private RaiderResult selectedRaider;
    private BossAuditResult selectedBoss;
    private double maxSpendForBars = 1.0;
    private double maxBossSpendForBars = 1.0;

    public MainForm() {
        Text = "WoW Forever Raid Audit  \u2014  v" + AppUpdater.AppVersion;
        Size = new Size(1420, 910);
        MinimumSize = new Size(1120, 720);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = UiTheme.Canvas;
        ForeColor = UiTheme.TextPrimary;
        Font = new Font("Segoe UI", 9.5f);
        HandleCreated += (s, e) => UiTheme.EnableDarkTitleBar(Handle);
        tip = new ToolTip { InitialDelay = 250, AutoPopDelay = 8000 };

        BuildUI();
        SetupTrayAndWatcher();
        PopulateDefaults();
        suppressAutoRun = false;
        Shown += async (s, e) => {
            ActiveControl = overviewPanel;
            var _upd = CheckForUpdatesAsync(true);
            // Auto-load the newest non-empty raid automatically so non-sweats immediately see live insights!
            string lp = GetSelectedLogPath();
            bool hasPriceSource = (pricingSource == "Undermine" && !string.IsNullOrWhiteSpace(undermineApiKey))
                || (!string.IsNullOrEmpty(auctionatorPath) && File.Exists(auctionatorPath));
            if (!string.IsNullOrEmpty(lp) && File.Exists(lp) && hasPriceSource) {
                await RunAuditAsync();
            }
        };
    }

    private string GetSelectedLogPath() {
        var opt = cbLog.SelectedItem as LogFileOption;
        if (opt != null) return opt.FullPath;
        return cbLog.Text != null ? cbLog.Text.Trim() : "";
    }

    private void SelectOrAddLogPath(string fullPath) {
        for (int i = 0; i < cbLog.Items.Count; i++) {
            var o = cbLog.Items[i] as LogFileOption;
            if (o != null && string.Equals(o.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) {
                cbLog.SelectedIndex = i;
                return;
            }
        }
        var opt = LogFileOption.FromPath(fullPath);
        cbLog.Items.Insert(0, opt);
        cbLog.SelectedIndex = 0;
    }

    private void BuildUI() {
        // ============================================================
        // 1. LEFT NAVIGATION SIDEBAR (224px — Clean Linear/WCL Layout)
        // ============================================================
        sidebarPanel = new Panel { Dock = DockStyle.Left, Width = 224, BackColor = UiTheme.Sidebar };
        sidebarPanel.Paint += (s, e) => {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var pen = new Pen(UiTheme.Border, 1)) g.DrawLine(pen, sidebarPanel.Width - 1, 0, sidebarPanel.Width - 1, sidebarPanel.Height);

            // Brand Shield Emblem + Lockup
            var shieldRect = new Rectangle(18, 18, 30, 32);
            using (var p = new GraphicsPath()) {
                p.AddPolygon(new Point[] {
                    new Point(shieldRect.X + 15, shieldRect.Y),
                    new Point(shieldRect.Right, shieldRect.Y + 6),
                    new Point(shieldRect.Right - 2, shieldRect.Y + 20),
                    new Point(shieldRect.X + 15, shieldRect.Bottom),
                    new Point(shieldRect.X + 2, shieldRect.Y + 20),
                    new Point(shieldRect.X, shieldRect.Y + 6)
                });
                using (var br = new LinearGradientBrush(shieldRect, UiTheme.Gold, Color.FromArgb(196, 138, 32), 45f)) g.FillPath(br, p);
                using (var fEm = new Font("Segoe UI", 11f, FontStyle.Bold))
                using (var brDk = new SolidBrush(UiTheme.Canvas))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) {
                    g.DrawString("F", fEm, brDk, new Rectangle(shieldRect.X, shieldRect.Y + 1, shieldRect.Width, shieldRect.Height - 2), sf);
                }
            }
            using (var fBrand = new Font("Segoe UI", 11.5f, FontStyle.Bold))
            using (var fVer = new Font("Segoe UI", 7.5f, FontStyle.Bold))
            using (var brT = new SolidBrush(UiTheme.TextPrimary))
            using (var brSub = new SolidBrush(UiTheme.Sky)) {
                g.DrawString("Forever Audit", fBrand, brT, 56, 16);
                g.DrawString("v" + AppUpdater.AppVersion, fVer, brSub, 57, 36);
            }

            // Section labels
            using (var fSec = new Font("Segoe UI", 7.5f, FontStyle.Bold))
            using (var brSec = new SolidBrush(UiTheme.TextMuted)) {
                g.DrawString("VIEWS", fSec, brSec, 20, 74);
                g.DrawString("LIVE RAID COMPANION", fSec, brSec, 20, 294);
            }
        };

        navOverview = MakeNavBtn("Overview", 96, 0);
        navSpend    = MakeNavBtn("Consume Spend", 140, 1);
        navHygiene  = MakeNavBtn("Raid Hygiene", 184, 2);
        navBosses   = MakeNavBtn("By Boss & Pulls", 228, 3);

        // Live Companion Card in Sidebar
        liveCardPanel = new DoubleBufferedPanel { Left = 14, Top = 314, Width = 196, Height = 122, BackColor = Color.Transparent };
        liveCardPanel.Paint += (s, e) => {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bdr = liveWatchEnabled ? UiTheme.Emerald : UiTheme.Border;
            UiTheme.FillCard(g, new Rectangle(0, 0, liveCardPanel.Width - 1, liveCardPanel.Height - 1), 10, UiTheme.Surface, bdr);
            Color dot = liveWatchEnabled ? UiTheme.Emerald : UiTheme.TextMuted;
            using (var br = new SolidBrush(dot)) g.FillEllipse(br, 14, 15, 8, 8);
            using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var brT = new SolidBrush(liveWatchEnabled ? UiTheme.Emerald : UiTheme.TextSecondary)) {
                g.DrawString(liveWatchEnabled ? "LIVE SYNC ACTIVE" : "LIVE SYNC OFF", f, brT, 28, 12);
            }
        };

        btnLiveWatch = MakeBtn("Start Live Watch", 12, 38, 172, 32);
        btnLiveWatch.BackColor = UiTheme.SurfaceAlt;
        btnLiveWatch.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        btnLiveWatch.Click += (s, e) => ToggleLiveWatch();
        tip.SetToolTip(btnLiveWatch, "Watch active WoW combat log & auto-sync /reload in-game every pull");

        btnInstallAddon = MakeBtn("Install / Sync AddOn", 12, 78, 172, 30);
        btnInstallAddon.Font = new Font("Segoe UI", 8.5f);
        btnInstallAddon.ForeColor = UiTheme.TextSecondary;
        btnInstallAddon.Click += (s, e) => InstallInGameAddon();
        liveCardPanel.Controls.AddRange(new Control[] { btnLiveWatch, btnInstallAddon });

        // Bottom Settings Dock inside Sidebar
        var sideFooter = new Panel { Dock = DockStyle.Bottom, Height = 96, BackColor = UiTheme.Sidebar, Padding = new Padding(14, 8, 14, 14) };
        sideFooter.Paint += (s, e) => {
            using (var pen = new Pen(UiTheme.Border, 1)) {
                e.Graphics.DrawLine(pen, 14, 0, sideFooter.Width - 14, 0);
                e.Graphics.DrawLine(pen, sideFooter.Width - 1, 0, sideFooter.Width - 1, sideFooter.Height);
            }
        };
        btnSettings = MakeBtn("Settings & AH Prices", 14, 14, 196, 34);
        btnSettings.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        btnSettings.Click += (s, e) => OpenSettingsModal();
        lblStatus = new Label {
            Text = "Ready", Left = 14, Top = 56, Width = 196, Height = 32,
            ForeColor = UiTheme.TextMuted, Font = new Font("Segoe UI", 8f),
            AutoEllipsis = true, UseMnemonic = false
        };
        sideFooter.Controls.AddRange(new Control[] { btnSettings, lblStatus });

        sidebarPanel.Controls.AddRange(new Control[] { navOverview, navSpend, navHygiene, navBosses, liveCardPanel, sideFooter });

        // ============================================================
        // 2. SINGLE-ROW MINIMAL TOP CONTEXT BAR (58px — Zero Clutter!)
        // ============================================================
        topBarPanel = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = UiTheme.TopBar };
        topBarPanel.Paint += (s, e) => {
            using (var pen = new Pen(UiTheme.Border, 1)) e.Graphics.DrawLine(pen, 0, topBarPanel.Height - 1, topBarPanel.Width, topBarPanel.Height - 1);
        };

        cbLog = new ComboBox { Left = 16, Top = 15, Width = 286, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9.2f) };
        UiTheme.StyleDarkCombo(cbLog);
        cbLog.SelectedIndexChanged += async (s, e) => {
            if (!suppressAutoRun && IsHandleCreated && lastSummary != null) await RunAuditAsync();
        };

        btnBrowseLog = MakeBtn("...", 308, 15, 32, 27);
        btnBrowseLog.Click += async (s, e) => {
            using (var dlg = new OpenFileDialog { Filter = "Combat Logs (*.txt)|*.txt|All Files|*.*" }) {
                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    suppressAutoRun = true;
                    SelectOrAddLogPath(dlg.FileName);
                    suppressAutoRun = false;
                    await RunAuditAsync();
                }
            }
        };
        tip.SetToolTip(btnBrowseLog, "Browse for any local combat log .txt file");

        btnImportWcl = MakeBtn("Import / Merge WCL", 346, 15, 134, 27);
        btnImportWcl.BackColor = UiTheme.SkyBtn;
        btnImportWcl.FlatAppearance.BorderColor = UiTheme.Sky;
        btnImportWcl.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        btnImportWcl.Click += async (s, e) => {
            string curPath = GetSelectedLogPath();
            string curLbl = cbLog.SelectedItem != null ? cbLog.SelectedItem.ToString() : "";
            using (var dlg = new WclCombineDialog(curPath, curLbl)) {
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.ImportedLogPath)) {
                    suppressAutoRun = true;
                    SelectOrAddLogPath(dlg.ImportedLogPath);
                    cbZone.SelectedIndex = 0;
                    suppressAutoRun = false;
                    await RunAuditAsync();
                    if (!string.IsNullOrEmpty(dlg.MergeSummary)) lblStatus.Text = dlg.MergeSummary;
                }
            }
        };
        tip.SetToolTip(btnImportWcl, "Import a WarcraftLogs report OR combine your 20-man + 10-man splits into one unified raid");

        cbZone = new ComboBox { Left = 486, Top = 15, Width = 136, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9.2f) };
        UiTheme.StyleDarkCombo(cbZone);
        cbZone.Items.AddRange(new object[] { "All Raid Zones", "Hyjal Summit", "The Barrow Deeps", "Onyxia's Lair" });
        cbZone.SelectedIndex = 0;
        cbZone.SelectedIndexChanged += async (s, e) => {
            if (!suppressAutoRun && IsHandleCreated && lastSummary != null) await RunAuditAsync();
        };

        btnRun = MakeBtn("\u25B6  Run Audit", 628, 13, 114, 31);
        btnRun.BackColor = UiTheme.EmeraldBtn;
        btnRun.FlatAppearance.BorderColor = UiTheme.Emerald;
        btnRun.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        btnRun.Click += async (s, e) => await RunAuditAsync();

        var topRight = new Panel { Dock = DockStyle.Right, Width = 342, BackColor = Color.Transparent };
        btnAnonPill = MakeBtn("Names: Shown", 8, 14, 110, 29);
        btnAnonPill.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        btnAnonPill.Click += (s, e) => {
            anonMode = !anonMode;
            btnAnonPill.Text = anonMode ? "Names: Hidden" : "Names: Shown";
            btnAnonPill.ForeColor = anonMode ? UiTheme.Gold : UiTheme.TextPrimary;
            if (lastSummary != null) RenderAll(lastSummary);
        };

        btnCopyMd = MakeBtn("Copy Discord", 124, 14, 116, 29);
        btnCopyMd.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        btnCopyMd.Enabled = false;
        btnCopyMd.Click += (s, e) => CopyDiscord();

        btnExportCsv = MakeBtn("Export CSV", 246, 14, 82, 29);
        btnExportCsv.Font = new Font("Segoe UI", 8.5f);
        btnExportCsv.Enabled = false;
        btnExportCsv.Click += (s, e) => ExportCsv();

        topRight.Controls.AddRange(new Control[] { btnAnonPill, btnCopyMd, btnExportCsv });
        topBarPanel.Controls.AddRange(new Control[] { cbLog, btnBrowseLog, btnImportWcl, cbZone, btnRun, topRight });

        // ============================================================
        // 3. CONTENT HOST: OVERVIEW DASHBOARD + TABLE WORKSPACE
        // ============================================================
        contentHost = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Canvas };

        // 3A. Overview Executive Dashboard
        overviewPanel = new OverviewDashboard { Dock = DockStyle.Fill };
        overviewPanel.RaiderClicked += (r) => {
            SwitchNav(1);
            SelectRaiderInGrid(gridSpend, r);
            ShowRaiderDetail(r);
        };
        overviewPanel.BossClicked += (b) => {
            SwitchNav(3);
            SelectBossInGrid(b);
            ShowBossDetail(b);
        };

        // 3B. Table Workspace (Filter Bar + SplitContainer with Tables & Collapsible Inspector)
        tableWorkspace = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Canvas, Visible = false };

        filterBarPanel = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = UiTheme.Canvas, Padding = new Padding(16, 8, 16, 6) };
        var searchBoxWrap = new DoubleBufferedPanel { Left = 16, Top = 9, Width = 232, Height = 29, BackColor = Color.Transparent };
        searchBoxWrap.Paint += (s, e) => {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            UiTheme.FillCard(g, new Rectangle(0, 0, searchBoxWrap.Width - 1, searchBoxWrap.Height - 1), 6, UiTheme.InputBg, UiTheme.BorderLight);
            using (var pen = new Pen(UiTheme.TextMuted, 1.6f)) {
                g.DrawEllipse(pen, 10, 8, 9, 9);
                g.DrawLine(pen, 18, 16, 22, 20);
            }
        };
        txtSearch = new TextBox { Left = 30, Top = 6, Width = 176, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextMuted, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 9.2f), Text = searchPlaceholderText };
        txtSearch.GotFocus += (s, e) => {
            if (isSearchPlaceholder) { isSearchPlaceholder = false; txtSearch.Text = ""; txtSearch.ForeColor = UiTheme.TextPrimary; }
        };
        txtSearch.LostFocus += (s, e) => {
            if (string.IsNullOrWhiteSpace(txtSearch.Text)) { isSearchPlaceholder = true; txtSearch.Text = searchPlaceholderText; txtSearch.ForeColor = UiTheme.TextMuted; }
        };
        txtSearch.TextChanged += (s, e) => {
            if (isSearchPlaceholder) return;
            if (btnClearSearch != null) btnClearSearch.Visible = !string.IsNullOrEmpty(txtSearch.Text);
            ApplyCurrentTableFilters();
        };
        btnClearSearch = new Button { Text = "\u00D7", Left = 208, Top = 4, Width = 20, Height = 21, FlatStyle = FlatStyle.Flat, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextSecondary, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Cursor = Cursors.Hand, Visible = false, UseMnemonic = false };
        btnClearSearch.FlatAppearance.BorderSize = 0;
        btnClearSearch.Click += (s, e) => { isSearchPlaceholder = false; txtSearch.Text = ""; txtSearch.ForeColor = UiTheme.TextPrimary; txtSearch.Focus(); };
        searchBoxWrap.Controls.AddRange(new Control[] { txtSearch, btnClearSearch });
        tip.SetToolTip(txtSearch, "Type to filter raiders or bosses instantly");

        filterPillsFlow = new FlowLayoutPanel { Left = 258, Top = 9, Width = 640, Height = 30, BackColor = Color.Transparent, WrapContents = false };

        btnToggleInspector = MakeBtn("Hide Inspector", 900, 10, 118, 28);
        btnToggleInspector.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnToggleInspector.Font = new Font("Segoe UI", 8.5f);
        btnToggleInspector.Click += (s, e) => {
            inspectorCollapsed = !inspectorCollapsed;
            mainSplit.Panel2Collapsed = inspectorCollapsed;
            btnToggleInspector.Text = inspectorCollapsed ? "Show Inspector" : "Hide Inspector";
        };
        filterBarPanel.Resize += (s, e) => {
            btnToggleInspector.Left = Math.Max(420, filterBarPanel.Width - 134);
            filterPillsFlow.Width = Math.Max(160, btnToggleInspector.Left - 268);
        };
        filterBarPanel.Controls.AddRange(new Control[] { searchBoxWrap, filterPillsFlow, btnToggleInspector });

        var gridContainer = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Canvas, Padding = new Padding(16, 0, 16, 6) };
        gridSpend = CreateModernGrid();
        gridSpend.CellFormatting += GridSpend_CellFormatting;
        gridSpend.CellPainting += GridSpend_CellPainting;
        gridSpend.SelectionChanged += (s, e) => OnGridRowSelected(gridSpend);
        gridSpend.CellClick += (s, e) => OnGridRowSelected(gridSpend);

        gridHygiene = CreateModernGrid();
        gridHygiene.Visible = false;
        gridHygiene.CellFormatting += GridHygiene_CellFormatting;
        gridHygiene.CellPainting += GridHygiene_CellPainting;
        gridHygiene.SelectionChanged += (s, e) => OnGridRowSelected(gridHygiene);
        gridHygiene.CellClick += (s, e) => OnGridRowSelected(gridHygiene);

        gridBosses = CreateModernGrid();
        gridBosses.Visible = false;
        gridBosses.CellFormatting += GridBosses_CellFormatting;
        gridBosses.CellPainting += GridBosses_CellPainting;
        gridBosses.SelectionChanged += (s, e) => OnBossRowSelected();
        gridBosses.CellClick += (s, e) => OnBossRowSelected();

        gridContainer.Controls.Add(gridBosses);
        gridContainer.Controls.Add(gridHygiene);
        gridContainer.Controls.Add(gridSpend);

        // Inspector Drawer (Bottom)
        var detailHeader = new Panel { Dock = DockStyle.Top, Height = 56, BackColor = UiTheme.Surface, Padding = new Padding(16, 7, 16, 7) };
        detailHeader.Paint += (s, e) => {
            using (var pen = new Pen(UiTheme.Border, 1)) {
                e.Graphics.DrawLine(pen, 0, 0, detailHeader.Width, 0);
                e.Graphics.DrawLine(pen, 0, detailHeader.Height - 1, detailHeader.Width, detailHeader.Height - 1);
            }
        };
        var detailBtnPanel = new Panel { Dock = DockStyle.Right, Width = 398, BackColor = Color.Transparent };
        btnCopyCardImg = MakeBtn("Copy Review Card (PNG)", 4, 6, 192, 30);
        btnCopyCardImg.BackColor = UiTheme.SkyBtn;
        btnCopyCardImg.FlatAppearance.BorderColor = UiTheme.Sky;
        btnCopyCardImg.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
        btnCopyCardImg.Enabled = false;
        btnCopyCardImg.Click += (s, e) => CopyPlayerCardImage();

        btnSaveCardImg = MakeBtn("Save PNG", 202, 6, 88, 30);
        btnSaveCardImg.Enabled = false;
        btnSaveCardImg.Click += (s, e) => SavePlayerCardImage();

        btnCopyPlayer = MakeBtn("Copy Text", 296, 6, 94, 30);
        btnCopyPlayer.Enabled = false;
        btnCopyPlayer.Click += (s, e) => CopyPlayerDiscord();
        detailBtnPanel.Controls.AddRange(new Control[] { btnCopyCardImg, btnSaveCardImg, btnCopyPlayer });

        var detailTxtPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
        lblDetailTitle = new Label { Text = "Click any row above to inspect breakdown", Dock = DockStyle.Top, Height = 22, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), ForeColor = UiTheme.Gold, AutoEllipsis = true, UseMnemonic = false };
        lblDetailMeta = new Label { Text = "", Dock = DockStyle.Bottom, Height = 17, Font = new Font("Segoe UI", 8.5f), ForeColor = UiTheme.TextSecondary, AutoEllipsis = true, UseMnemonic = false };
        detailTxtPanel.Controls.Add(lblDetailMeta);
        detailTxtPanel.Controls.Add(lblDetailTitle);
        detailHeader.Controls.Add(detailTxtPanel);
        detailHeader.Controls.Add(detailBtnPanel);

        detailSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, BackColor = UiTheme.Border, SplitterWidth = 4 };
        detailSplit.Panel1.BackColor = UiTheme.Canvas;
        detailSplit.Panel2.BackColor = UiTheme.Canvas;

        lblLeftHdr = new Label { Text = "    CONSUMES USED", Dock = DockStyle.Top, Height = 28, BackColor = UiTheme.Sidebar, ForeColor = UiTheme.Gold, Font = new Font("Segoe UI", 8f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        gridPlayerConsumes = CreateModernGrid();
        gridPlayerConsumes.RowTemplate.Height = 27;
        gridPlayerConsumes.ColumnHeadersHeight = 30;
        gridPlayerConsumes.CellFormatting += GridPlayerConsumes_CellFormatting;
        detailSplit.Panel1.Controls.Add(gridPlayerConsumes);
        detailSplit.Panel1.Controls.Add(lblLeftHdr);

        var gearHdrPanel = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = UiTheme.Sidebar };
        lblGearHdr = new Label { Text = "    EQUIPPED GEAR & ENCHANTS (MAIN SPEC)", Left = 2, Top = 5, Width = 330, Height = 18, ForeColor = UiTheme.Gold, Font = new Font("Segoe UI", 8f, FontStyle.Bold), UseMnemonic = false };
        cbGearSpec = new ComboBox { Left = 340, Top = 3, Width = 260, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 8.5f), Visible = false };
        UiTheme.StyleDarkCombo(cbGearSpec);
        cbGearSpec.SelectedIndexChanged += (s, e) => RenderSelectedGearSpec();
        gearHdrPanel.Controls.Add(lblGearHdr);
        gearHdrPanel.Controls.Add(cbGearSpec);

        gridPlayerGear = CreateModernGrid();
        gridPlayerGear.RowTemplate.Height = 27;
        gridPlayerGear.ColumnHeadersHeight = 30;
        gridPlayerGear.CellFormatting += GridPlayerGear_CellFormatting;
        gridPlayerGear.CellPainting += GridPlayerGear_CellPainting;
        detailSplit.Panel2.Controls.Add(gridPlayerGear);
        detailSplit.Panel2.Controls.Add(gearHdrPanel);

        mainSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BackColor = UiTheme.Border, SplitterWidth = 5 };
        mainSplit.Panel1.BackColor = UiTheme.Canvas;
        mainSplit.Panel1.Controls.Add(gridContainer);
        mainSplit.Panel2.BackColor = UiTheme.Canvas;
        mainSplit.Panel2.Controls.Add(detailSplit);
        mainSplit.Panel2.Controls.Add(detailHeader);

        tableWorkspace.Controls.Add(mainSplit);
        tableWorkspace.Controls.Add(filterBarPanel);

        contentHost.Controls.Add(tableWorkspace);
        contentHost.Controls.Add(overviewPanel);

        var mainRight = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Canvas };
        mainRight.Controls.Add(contentHost);
        mainRight.Controls.Add(topBarPanel);

        Controls.Add(mainRight);
        Controls.Add(sidebarPanel);

        Load += (s, e) => {
            try {
                mainSplit.SplitterDistance = (int)(mainSplit.Height * 0.57);
                detailSplit.SplitterDistance = (int)(detailSplit.Width * 0.42);
            } catch { }
            SwitchNav(0);
        };
    }

    private Button MakeNavBtn(string label, int topY, int navIdx) {
        var b = new Button {
            Text = "   " + label, Left = 12, Top = topY, Width = 200, Height = 38,
            FlatStyle = FlatStyle.Flat, BackColor = Color.Transparent, ForeColor = UiTheme.TextSecondary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
            Cursor = Cursors.Hand, UseMnemonic = false, Tag = navIdx
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = UiTheme.SurfaceHover;
        b.Paint += (s, e) => {
            int idx = (int)b.Tag;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (idx == activeNav) {
                using (var br = new SolidBrush(UiTheme.Gold)) e.Graphics.FillRectangle(br, 0, 7, 3, b.Height - 14);
            }
            string badge = (idx >= 0 && idx < navBadges.Length) ? navBadges[idx] : null;
            if (!string.IsNullOrEmpty(badge)) {
                Color bc = navBadgeColors[idx];
                if (bc.IsEmpty) bc = UiTheme.TextSecondary;
                using (var fB = new Font("Segoe UI", 7.8f, FontStyle.Bold)) {
                    int bw = Math.Max(28, (int)e.Graphics.MeasureString(badge, fB).Width + 14);
                    var brRect = new Rectangle(b.Width - bw - 10, (b.Height - 20) / 2, bw, 20);
                    Color bg = Color.FromArgb(36, bc.R, bc.G, bc.B);
                    Color bdr = Color.FromArgb(110, bc.R, bc.G, bc.B);
                    UiTheme.DrawPill(e.Graphics, brRect, badge, bc, bg, bdr, fB);
                }
            }
        };
        b.Click += (s, e) => SwitchNav(navIdx);
        return b;
    }

    private Button MakeBtn(string text, int x, int y, int w, int h) {
        var b = new Button { Text = text, Left = x, Top = y, Width = w, Height = h, FlatStyle = FlatStyle.Flat, BackColor = UiTheme.InputBg, ForeColor = UiTheme.TextPrimary, Cursor = Cursors.Hand, UseMnemonic = false };
        b.FlatAppearance.BorderColor = UiTheme.BorderLight;
        b.FlatAppearance.MouseOverBackColor = UiTheme.SurfaceHover;
        return b;
    }

    private DataGridView CreateModernGrid() {
        var g = new DataGridView {
            Dock = DockStyle.Fill, BackgroundColor = UiTheme.Canvas, BorderStyle = BorderStyle.None,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, GridColor = Color.FromArgb(26, 32, 46),
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            EnableHeadersVisualStyles = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        UiTheme.EnableDoubleBuffer(g);
        g.ColumnHeadersDefaultCellStyle.BackColor = UiTheme.Surface;
        g.ColumnHeadersDefaultCellStyle.ForeColor = UiTheme.TextSecondary;
        g.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        g.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        g.ColumnHeadersHeight = 36;
        g.DefaultCellStyle.BackColor = UiTheme.Canvas;
        g.DefaultCellStyle.ForeColor = UiTheme.TextPrimary;
        g.DefaultCellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        g.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        g.DefaultCellStyle.SelectionBackColor = UiTheme.RowSelect;
        g.DefaultCellStyle.SelectionForeColor = Color.White;
        g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(17, 21, 30);
        g.RowTemplate.Height = 34;
        return g;
    }

    private void SwitchNav(int idx) {
        activeNav = idx;
        Button[] navs = { navOverview, navSpend, navHygiene, navBosses };
        for (int i = 0; i < navs.Length; i++) {
            bool act = (i == idx);
            navs[i].BackColor = act ? UiTheme.SurfaceAlt : Color.Transparent;
            navs[i].ForeColor = act ? UiTheme.TextPrimary : UiTheme.TextSecondary;
            navs[i].Invalidate();
        }
        overviewPanel.Visible = (idx == 0);
        tableWorkspace.Visible = (idx > 0);
        if (idx > 0) {
            gridSpend.Visible = (idx == 1);
            gridHygiene.Visible = (idx == 2);
            gridBosses.Visible = (idx == 3);
            activeFilterPill = "All";
            searchPlaceholderText = idx == 3 ? "Search boss or error..." : "Search raider or class...";
            isSearchPlaceholder = true;
            txtSearch.Text = searchPlaceholderText;
            txtSearch.ForeColor = UiTheme.TextMuted;
            if (btnClearSearch != null) btnClearSearch.Visible = false;
            RebuildFilterPills();
            ApplyCurrentTableFilters();
            if (idx == 3) OnBossRowSelected();
            else OnGridRowSelected(idx == 1 ? gridSpend : gridHygiene);
        }
    }

    private void RebuildFilterPills() {
        filterPillsFlow.Controls.Clear();
        string[] pills;
        if (activeNav == 1) pills = new string[] { "All", "Tanks", "Melee DPS", "Ranged DPS", "Healers" };
        else if (activeNav == 2) pills = new string[] { "All", "Needs Attention", "Clean" };
        else pills = new string[] { "All", "Has Errors", "Wipes", "Clean" };

        foreach (var p in pills) {
            string pillName = p;
            bool act = (pillName == activeFilterPill);
            var b = new Button {
                Text = pillName, AutoSize = true, Height = 26, Margin = new Padding(0, 1, 6, 0), Padding = new Padding(8, 0, 8, 0),
                FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Font = new Font("Segoe UI", 8.5f, act ? FontStyle.Bold : FontStyle.Regular),
                BackColor = act ? Color.FromArgb(44, 58, 86) : UiTheme.Surface,
                ForeColor = act ? UiTheme.Gold : UiTheme.TextSecondary, UseMnemonic = false
            };
            b.FlatAppearance.BorderColor = act ? UiTheme.Gold : UiTheme.Border;
            b.Click += (s, e) => { activeFilterPill = pillName; RebuildFilterPills(); ApplyCurrentTableFilters(); };
            filterPillsFlow.Controls.Add(b);
        }
    }

    private void ApplyCurrentTableFilters() {
        string q = isSearchPlaceholder ? "" : txtSearch.Text.Trim().ToLowerInvariant();
        if (activeNav == 1) {
            foreach (DataGridViewRow row in gridSpend.Rows) {
                var r = row.Tag as RaiderResult;
                if (r == null) continue;
                bool okRole = (activeFilterPill == "All" || r.BaseRole == activeFilterPill);
                bool okTxt = string.IsNullOrEmpty(q) || r.Name.ToLowerInvariant().Contains(q) || r.ClassName.ToLowerInvariant().Contains(q) || r.Role.ToLowerInvariant().Contains(q);
                row.Visible = okRole && okTxt;
            }
        } else if (activeNav == 2) {
            foreach (DataGridViewRow row in gridHygiene.Rows) {
                var r = row.Tag as RaiderResult;
                if (r == null) continue;
                bool isFlagged = (!r.Grade.StartsWith("A") || r.BadGearPulls > 0 || r.UnflaskedPulls > 0 || r.MissingEnchCount > 0);
                bool okPill = (activeFilterPill == "All") || (activeFilterPill == "Needs Attention" && isFlagged) || (activeFilterPill == "Clean" && !isFlagged);
                bool okTxt = string.IsNullOrEmpty(q) || r.Name.ToLowerInvariant().Contains(q) || r.ClassName.ToLowerInvariant().Contains(q) || r.BadGearNotes.ToLowerInvariant().Contains(q);
                row.Visible = okPill && okTxt;
            }
        } else if (activeNav == 3) {
            foreach (DataGridViewRow row in gridBosses.Rows) {
                var b = row.Tag as BossAuditResult;
                if (b == null) continue;
                bool hasErr = (!b.IsBetweenBossRow && b.ErrorSummary != "Clean");
                bool okPill = (activeFilterPill == "All") || (activeFilterPill == "Has Errors" && hasErr) || (activeFilterPill == "Wipes" && b.Wipes > 0) || (activeFilterPill == "Clean" && !b.IsBetweenBossRow && b.ErrorSummary == "Clean");
                bool okTxt = string.IsNullOrEmpty(q) || b.BossName.ToLowerInvariant().Contains(q) || b.ErrorSummary.ToLowerInvariant().Contains(q);
                row.Visible = okPill && okTxt;
            }
        }
    }

    private void SelectRaiderInGrid(DataGridView g, RaiderResult target) {
        foreach (DataGridViewRow row in g.Rows) {
            if (row.Tag == target && row.Visible) { g.ClearSelection(); row.Selected = true; return; }
        }
    }

    private void SelectBossInGrid(BossAuditResult target) {
        foreach (DataGridViewRow row in gridBosses.Rows) {
            if (row.Tag == target && row.Visible) { gridBosses.ClearSelection(); row.Selected = true; return; }
        }
    }

    private async void OpenSettingsModal() {
        string undHint = !string.IsNullOrEmpty(undermineSnapshotLabel)
            ? string.Format("\u2713 Last synced ({0}/{1}): {2}", undermineRegion, undermineRuleset, undermineSnapshotLabel)
            : "";
        using (var dlg = new SettingsDialog(pricingSource, auctionatorPath, priceDayLabels, selectedPriceDayIdx,
                                            undermineApiKey, undermineRegion, undermineRuleset, undHint,
                                            ammoMode, demonicAsDark, hideArrowType)) {
            if (dlg.ShowDialog(this) == DialogResult.OK) {
                bool srcChanged = !string.Equals(pricingSource, dlg.PricingSource, StringComparison.OrdinalIgnoreCase);
                bool aucChanged = !string.Equals(auctionatorPath, dlg.AuctionatorPath, StringComparison.OrdinalIgnoreCase);
                bool undChanged = !string.Equals(undermineApiKey, dlg.UndermineApiKey, StringComparison.Ordinal)
                    || !string.Equals(undermineRegion, dlg.UndermineRegion, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(undermineRuleset, dlg.UndermineRuleset, StringComparison.OrdinalIgnoreCase);

                pricingSource = dlg.PricingSource;
                auctionatorPath = dlg.AuctionatorPath;
                selectedPriceDayIdx = dlg.SelectedPriceDayIndex;
                undermineApiKey = dlg.UndermineApiKey;
                undermineRegion = dlg.UndermineRegion;
                undermineRuleset = dlg.UndermineRuleset;
                ammoMode = dlg.AmmoMode;
                demonicAsDark = dlg.DemonicAsDark;
                hideArrowType = dlg.HideArrowType;

                UndermineExchangeClient.SaveConfig(pricingSource, undermineApiKey, undermineRegion, undermineRuleset);

                if (dlg.TestedUndermineResult != null && pricingSource == "Undermine") {
                    cachedPrices = dlg.TestedUndermineResult.Prices;
                    cachedAucPath = "UNDERMINE:" + undermineRegion + "/" + undermineRuleset;
                    undermineSnapshotLabel = dlg.TestedUndermineResult.LocalSnapshotLabel;
                } else if (srcChanged || aucChanged || undChanged || dlg.RequestedUndermineRefresh) {
                    cachedPrices = null;
                    cachedAucPath = "";
                    if (pricingSource == "Auctionator") LoadPriceDays();
                }

                if (dlg.RequestedSyncDb) { await SyncDbAsync(); return; }
                if (dlg.RequestedUpdateCheck) { await CheckForUpdatesAsync(false); return; }
                if (lastSummary != null) await RunAuditAsync();
            }
        }
    }

    private void PopulateDefaults() {
        UndermineExchangeClient.LoadConfig(out pricingSource, out undermineApiKey, out undermineRegion, out undermineRuleset);
        string root = LocalGameData.FindWowForeverRoot();
        var allLogFiles = new List<FileInfo>();
        if (Directory.Exists(WarcraftLogsImporter.ImportsDir)) {
            allLogFiles.AddRange(new DirectoryInfo(WarcraftLogsImporter.ImportsDir).GetFiles("WoWCombatLog-*.txt"));
        }
        if (!string.IsNullOrEmpty(root)) {
            string defaultLogs = Path.Combine(root, "Logs");
            if (Directory.Exists(defaultLogs)) allLogFiles.AddRange(new DirectoryInfo(defaultLogs).GetFiles("WoWCombatLog-*.txt"));
        }
        var sortedLogs = allLogFiles.OrderByDescending(f => Math.Max(f.CreationTimeUtc.Ticks, f.LastWriteTimeUtc.Ticks)).ToList();
        foreach (var f in sortedLogs) cbLog.Items.Add(LogFileOption.FromPath(f.FullName));
        if (sortedLogs.Count > 0) cbLog.SelectedIndex = 0;

        if (!string.IsNullOrEmpty(root)) {
            string wtfAcc = Path.Combine(root, @"WTF\Account");
            if (Directory.Exists(wtfAcc)) {
                try {
                    var accountAucs = new List<FileInfo>();
                    foreach (var accDir in Directory.GetDirectories(wtfAcc)) {
                        string cand = Path.Combine(accDir, @"SavedVariables\Auctionator.lua");
                        if (File.Exists(cand)) accountAucs.Add(new FileInfo(cand));
                    }
                    var best = accountAucs.OrderByDescending(fi => fi.Length).ThenByDescending(fi => fi.LastWriteTime).FirstOrDefault();
                    if (best != null) {
                        auctionatorPath = best.FullName;
                        if (pricingSource != "Undermine") LoadPriceDays();
                    }
                } catch { }
            }
        }
        // Smart auto-fallback: if Auctionator.lua wasn't found locally but user saved an Undermine API key, use Undermine!
        if (string.IsNullOrEmpty(auctionatorPath) && !string.IsNullOrWhiteSpace(undermineApiKey)) {
            pricingSource = "Undermine";
        }
    }

    private void LoadPriceDays() {
        string pPath = auctionatorPath;
        if (string.IsNullOrEmpty(pPath) || !File.Exists(pPath)) return;
        Task.Run(() => {
            try {
                var db = CborDecoder.ParseRealm(pPath, "PvP Horde");
                cachedPrices = db;
                cachedAucPath = pPath;
                var days = new HashSet<int>();
                AuctionatorEntry refItem;
                if (db.TryGetValue("13512", out refItem) || db.TryGetValue("13444", out refItem)) {
                    foreach (var d in refItem.High.Keys) days.Add(d);
                    foreach (var d in refItem.Low.Keys) days.Add(d);
                }
                var sortedDays = days.OrderByDescending(x => x).ToList();
                var epoch = new DateTime(2020, 1, 1);
                var lbls = new List<string> { "Latest Live Scan" };
                foreach (var d in sortedDays) lbls.Add(d + " (" + epoch.AddDays(d - 1).ToString("MMM dd") + ")");
                Invoke(new Action(() => {
                    priceDayLabels = lbls;
                    if (selectedPriceDayIdx >= priceDayLabels.Count) selectedPriceDayIdx = 0;
                    if (lastSummary == null) lblStatus.Text = "Prices: " + db.Count.ToString("N0") + " items loaded";
                }));
            } catch { }
        });
    }

    private string CurrentPricingLabel() {
        if (pricingSource == "Undermine") {
            if (!string.IsNullOrEmpty(undermineSnapshotLabel))
                return string.Format("Undermine ({0})", undermineSnapshotLabel);
            return string.Format("Undermine ({0}/{1})", undermineRegion, undermineRuleset);
        }
        return (selectedPriceDayIdx >= 0 && selectedPriceDayIdx < priceDayLabels.Count) ? priceDayLabels[selectedPriceDayIdx] : "Latest Live Scan";
    }

    private int CurrentPriceDayInt() {
        if (pricingSource == "Undermine") return 0;
        if (selectedPriceDayIdx <= 0 || selectedPriceDayIdx >= priceDayLabels.Count) return 0;
        string s = priceDayLabels[selectedPriceDayIdx];
        int sp = s.IndexOf(' ');
        int v = 0;
        int.TryParse(sp > 0 ? s.Substring(0, sp) : s, out v);
        return v;
    }

    private async Task RunAuditAsync() {
        string logPath = GetSelectedLogPath();
        string aucPath = auctionatorPath;
        bool useUnd = (pricingSource == "Undermine");
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath)) { MessageBox.Show("Select a combat log first.", "Missing Log"); return; }
        if (useUnd && string.IsNullOrWhiteSpace(undermineApiKey)) { OpenSettingsModal(); return; }
        if (!useUnd && (string.IsNullOrEmpty(aucPath) || !File.Exists(aucPath))) { OpenSettingsModal(); return; }

        string zoneMode = cbZone.SelectedIndex == 1 ? "Hyjal" : cbZone.SelectedIndex == 2 ? "Barrow" : cbZone.SelectedIndex == 3 ? "Onyxia" : "All";
        int priceDay = CurrentPriceDayInt();
        string undKey = undermineApiKey;
        string undReg = undermineRegion;
        string undRul = undermineRuleset;
        btnRun.Enabled = false;
        lblStatus.Text = useUnd ? "Loading Undermine AH prices & parsing raid..." : "Parsing raid log...";
        try {
            var sw = Stopwatch.StartNew();
            var summary = await Task.Run(() => {
                if (useUnd) {
                    string cacheKey = "UNDERMINE:" + undReg + "/" + undRul;
                    if (cachedPrices == null || cachedAucPath != cacheKey) {
                        var undRes = UndermineExchangeClient.FetchOrLoadPrices(undKey, undReg, undRul, false);
                        cachedPrices = undRes.Prices;
                        cachedAucPath = cacheKey;
                        undermineSnapshotLabel = undRes.LocalSnapshotLabel;
                    }
                } else {
                    if (cachedPrices == null || cachedAucPath != aucPath) {
                        cachedPrices = CborDecoder.ParseRealm(aucPath, "PvP Horde");
                        cachedAucPath = aucPath;
                    }
                }
                return AuditEngine.Run(logPath, cachedPrices, zoneMode, ammoMode, hideArrowType, demonicAsDark, priceDay);
            });
            sw.Stop();
            lastSummary = summary;
            RenderAll(summary);
            btnCopyMd.Enabled = summary.Rows.Count > 0;
            btnExportCsv.Enabled = summary.Rows.Count > 0;
            if (summary.Rows.Count > 0) {
                try { InGameAddonSync.ExportLiveData(summary, logPath, CurrentPricingLabel()); } catch { }
            }
            lblStatus.Text = string.Format("Synced in {0:0.0}s ({1}p, {2:0}g \u2022 {3})", sw.Elapsed.TotalSeconds, summary.TotalPulls, summary.GuildTotalG, useUnd ? "Undermine API" : "Auctionator");
        } catch (Exception ex) {
            MessageBox.Show("Error running raid audit:\n" + ex.Message, "Audit Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            lblStatus.Text = "Audit error";
        } finally {
            btnRun.Enabled = true;
        }
    }

    private void RenderAll(AuditSummary s) {
        maxSpendForBars = s.Rows.Count > 0 ? Math.Max(1.0, s.Rows.Max(x => x.TotalG)) : 1.0;
        var realB = s.Bosses.Where(x => !x.IsBetweenBossRow).ToList();
        maxBossSpendForBars = realB.Count > 0 ? Math.Max(1.0, realB.Max(x => x.TotalG)) : 1.0;

        // Update crisp right-aligned sidebar pill badges (consistent with Overview Prep Grade)
        int flagged = s.Rows.Count(x => !x.Grade.StartsWith("A") || x.BadGearPulls > 0 || x.UnflaskedPulls > 0 || x.MissingEnchCount > 0);
        navBadges[1] = s.Rows.Count.ToString();
        navBadgeColors[1] = UiTheme.TextSecondary;
        navBadges[2] = flagged > 0 ? (flagged + " flags") : "Clean";
        navBadgeColors[2] = flagged > 0 ? UiTheme.Amber : UiTheme.Emerald;
        navBadges[3] = realB.Count.ToString();
        navBadgeColors[3] = UiTheme.TextSecondary;
        navSpend.Invalidate();
        navHygiene.Invalidate();
        navBosses.Invalidate();

        overviewPanel.SetData(s, CurrentPricingLabel(), anonMode);
        RenderSpendGrid(s);
        RenderHygieneGrid(s);
        RenderBossGrid(s);
        ApplyCurrentTableFilters();

        if (activeNav == 3) {
            if (s.Bosses.Count > 0) ShowBossDetail(s.Bosses[0]);
        } else {
            if (selectedRaider != null && s.Rows.Contains(selectedRaider)) ShowRaiderDetail(selectedRaider);
            else if (s.Rows.Count > 0) ShowRaiderDetail(s.Rows[0]);
        }
    }

    private DataGridViewTextBoxColumn AddCol(DataGridView g, string header, int minWidth, DataGridViewContentAlignment align, bool isFloat = false) {
        var col = new DataGridViewTextBoxColumn {
            HeaderText = header, Name = header, MinimumWidth = minWidth, Width = minWidth,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = align }
        };
        if (isFloat) col.DefaultCellStyle.Format = "0.0";
        g.Columns.Add(col);
        return col;
    }

    private void RenderSpendGrid(AuditSummary s) {
        gridSpend.Columns.Clear(); gridSpend.Rows.Clear();
        if (s.Rows.Count == 0) return;
        AddCol(gridSpend, "#", 36, DataGridViewContentAlignment.MiddleRight);
        if (!anonMode) AddCol(gridSpend, "Raider", 156, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridSpend, "Class", 78, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridSpend, "Role", 142, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridSpend, "Pulls", 48, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridSpend, "Total (g)", 110, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "g/Pull", 58, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "Flask", 60, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "Elixir", 58, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "Potion", 60, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "Misc", 58, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridSpend, "Top Ticket Items", 220, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        foreach (var r in s.Rows) {
            int idx = anonMode
                ? gridSpend.Rows.Add(r.Rank, r.ClassName, r.Role, r.Pulls, r.TotalG, r.PerPullG, r.FlaskG, r.ElixirG, r.PotionG, r.MiscG, r.TopItems)
                : gridSpend.Rows.Add(r.Rank, r.Name, r.ClassName, r.Role, r.Pulls, r.TotalG, r.PerPullG, r.FlaskG, r.ElixirG, r.PotionG, r.MiscG, r.TopItems);
            gridSpend.Rows[idx].Tag = r;
        }
    }

    private void RenderHygieneGrid(AuditSummary s) {
        gridHygiene.Columns.Clear(); gridHygiene.Rows.Clear();
        if (s.Rows.Count == 0) return;
        AddCol(gridHygiene, "Grade", 102, DataGridViewContentAlignment.MiddleCenter);
        if (!anonMode) AddCol(gridHygiene, "Raider", 148, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridHygiene, "Class", 74, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridHygiene, "Role", 126, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridHygiene, "No-Flask", 78, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridHygiene, "Pots", 50, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridHygiene, "Deaths (1st/ND)", 114, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridHygiene, "Enchants Missing", 130, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridHygiene, "Bad Gear / Trinkets", 220, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        foreach (var r in s.Rows.OrderByDescending(x => x.IssueScore).ThenByDescending(x => x.BossDeaths)) {
            string nf = r.UnflaskedPulls + "/" + r.Pulls;
            string dth = string.Format("{0} ({1} / {2})", r.BossDeaths, r.FirstDeaths, r.NoDefDeaths);
            int idx = anonMode
                ? gridHygiene.Rows.Add(r.Grade, r.ClassName, r.Role, nf, r.TotalPotionsUsed, dth, r.MissingEnchants, r.BadGearNotes)
                : gridHygiene.Rows.Add(r.Grade, r.Name, r.ClassName, r.Role, nf, r.TotalPotionsUsed, dth, r.MissingEnchants, r.BadGearNotes);
            gridHygiene.Rows[idx].Tag = r;
        }
    }

    private void RenderBossGrid(AuditSummary s) {
        gridBosses.Columns.Clear(); gridBosses.Rows.Clear();
        if (s.Bosses == null || s.Bosses.Count == 0) return;
        AddCol(gridBosses, "#", 34, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridBosses, "Boss / Encounter", 224, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridBosses, "Pulls", 46, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridBosses, "Result", 104, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridBosses, "Duration", 68, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridBosses, "Spend (g)", 108, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridBosses, "g / Pull", 64, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridBosses, "Pots", 46, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridBosses, "Deaths (ND)", 82, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridBosses, "Errors & Flags on Boss", 240, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        foreach (var b in s.Bosses) {
            string dth = b.IsBetweenBossRow ? "—" : string.Format("{0} ({1})", b.Deaths, b.NoDefDeaths);
            string pots = b.IsBetweenBossRow ? "—" : b.PotsUsed.ToString();
            string ord = b.IsBetweenBossRow ? "•" : b.Order.ToString();
            int idx = gridBosses.Rows.Add(ord, b.BossName, b.Pulls, b.ResultLabel, b.DurationLabel, b.TotalG, b.PerPullG, pots, dth, b.ErrorSummary);
            gridBosses.Rows[idx].Tag = b;
        }
    }

    // Custom Owner-Drawn Visual Spend Bars & Rounded Pill Badges!
    private void GridSpend_CellPainting(object sender, DataGridViewCellPaintingEventArgs e) {
        if (e.RowIndex < 0) return;
        if (e.ColumnIndex == 0 && (e.State & DataGridViewElementStates.Selected) != 0) {
            e.Paint(e.CellBounds, DataGridViewPaintParts.All);
            using (var br = new SolidBrush(UiTheme.Gold)) e.Graphics.FillRectangle(br, e.CellBounds.X, e.CellBounds.Y + 2, 3, e.CellBounds.Height - 4);
            e.Handled = true;
            return;
        }
        if (gridSpend.Columns[e.ColumnIndex].Name == "Total (g)") {
            var r = gridSpend.Rows[e.RowIndex].Tag as RaiderResult;
            if (r == null) return;
            e.PaintBackground(e.ClipBounds, true);
            int maxW = Math.Max(12, e.CellBounds.Width - 14);
            int barW = Math.Max(4, (int)Math.Round(maxW * (r.TotalG / maxSpendForBars)));
            using (var brTrk = new SolidBrush(Color.FromArgb(30, 38, 54)))
                e.Graphics.FillRectangle(brTrk, new Rectangle(e.CellBounds.X + 6, e.CellBounds.Bottom - 6, maxW, 3));
            using (var br = new SolidBrush(Color.FromArgb(185, UiTheme.Gold.R, UiTheme.Gold.G, UiTheme.Gold.B)))
                e.Graphics.FillRectangle(br, new Rectangle(e.CellBounds.X + 6, e.CellBounds.Bottom - 6, barW, 3));
            e.PaintContent(e.ClipBounds);
            e.Handled = true;
        }
    }

    private void GridHygiene_CellPainting(object sender, DataGridViewCellPaintingEventArgs e) {
        if (e.RowIndex < 0 || gridHygiene.Columns[e.ColumnIndex].Name != "Grade") return;
        var r = gridHygiene.Rows[e.RowIndex].Tag as RaiderResult;
        if (r == null) return;
        e.PaintBackground(e.ClipBounds, true);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if ((e.State & DataGridViewElementStates.Selected) != 0) {
            using (var brSel = new SolidBrush(UiTheme.Gold)) e.Graphics.FillRectangle(brSel, e.CellBounds.X, e.CellBounds.Y + 2, 3, e.CellBounds.Height - 4);
        }
        Color fg = r.Grade.StartsWith("A") ? UiTheme.Emerald : r.Grade.StartsWith("B") ? UiTheme.Gold : r.Grade.StartsWith("C") ? UiTheme.Amber : UiTheme.Coral;
        Color bg = Color.FromArgb(36, fg.R, fg.G, fg.B);
        var pill = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 6, e.CellBounds.Width - 16, e.CellBounds.Height - 12);
        using (var f = new Font("Segoe UI", 8.2f, FontStyle.Bold)) UiTheme.DrawPill(e.Graphics, pill, r.Grade, fg, bg, Color.FromArgb(125, fg.R, fg.G, fg.B), f);
        e.Handled = true;
    }

    private void GridBosses_CellPainting(object sender, DataGridViewCellPaintingEventArgs e) {
        if (e.RowIndex < 0) return;
        var b = gridBosses.Rows[e.RowIndex].Tag as BossAuditResult;
        if (b == null) return;
        if (e.ColumnIndex == 0 && (e.State & DataGridViewElementStates.Selected) != 0) {
            e.Paint(e.CellBounds, DataGridViewPaintParts.All);
            using (var br = new SolidBrush(UiTheme.Gold)) e.Graphics.FillRectangle(br, e.CellBounds.X, e.CellBounds.Y + 2, 3, e.CellBounds.Height - 4);
            e.Handled = true;
            return;
        }
        string col = gridBosses.Columns[e.ColumnIndex].Name;
        if (col == "Result" && !b.IsBetweenBossRow) {
            e.PaintBackground(e.ClipBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color fg = b.Killed ? UiTheme.Emerald : UiTheme.Coral;
            Color bg = Color.FromArgb(34, fg.R, fg.G, fg.B);
            var pill = new Rectangle(e.CellBounds.X + 7, e.CellBounds.Y + 6, e.CellBounds.Width - 14, e.CellBounds.Height - 12);
            using (var f = new Font("Segoe UI", 8f, FontStyle.Bold)) UiTheme.DrawPill(e.Graphics, pill, b.ResultLabel, fg, bg, Color.FromArgb(115, fg.R, fg.G, fg.B), f);
            e.Handled = true;
        } else if (col == "Spend (g)" && !b.IsBetweenBossRow) {
            e.PaintBackground(e.ClipBounds, true);
            int maxW = Math.Max(12, e.CellBounds.Width - 14);
            int barW = Math.Max(4, (int)Math.Round(maxW * (b.TotalG / maxBossSpendForBars)));
            using (var brTrk = new SolidBrush(Color.FromArgb(30, 38, 54)))
                e.Graphics.FillRectangle(brTrk, new Rectangle(e.CellBounds.X + 6, e.CellBounds.Bottom - 6, maxW, 3));
            using (var br = new SolidBrush(Color.FromArgb(175, UiTheme.Gold.R, UiTheme.Gold.G, UiTheme.Gold.B)))
                e.Graphics.FillRectangle(br, new Rectangle(e.CellBounds.X + 6, e.CellBounds.Bottom - 6, barW, 3));
            e.PaintContent(e.ClipBounds);
            e.Handled = true;
        }
    }

    private void GridPlayerGear_CellPainting(object sender, DataGridViewCellPaintingEventArgs e) {
        if (e.RowIndex < 0) return;
        var pd = gridPlayerGear.Rows[e.RowIndex].Tag as BossPullDetail;
        if (pd == null || gridPlayerGear.Columns[e.ColumnIndex].Name != "Result") return;
        if (pd.Outcome != "Kill" && pd.Outcome != "Wipe") return;
        e.PaintBackground(e.ClipBounds, true);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color fg = pd.Outcome == "Kill" ? UiTheme.Emerald : UiTheme.Coral;
        Color bg = Color.FromArgb(34, fg.R, fg.G, fg.B);
        var pill = new Rectangle(e.CellBounds.X + 7, e.CellBounds.Y + 4, e.CellBounds.Width - 14, e.CellBounds.Height - 8);
        using (var f = new Font("Segoe UI", 8f, FontStyle.Bold)) UiTheme.DrawPill(e.Graphics, pill, pd.Outcome, fg, bg, Color.FromArgb(115, fg.R, fg.G, fg.B), f);
        e.Handled = true;
    }

    private void GridSpend_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) {
        if (e.RowIndex < 0 || e.Value == null) return;
        var r = gridSpend.Rows[e.RowIndex].Tag as RaiderResult;
        string col = gridSpend.Columns[e.ColumnIndex].Name;
        if ((col == "Raider" || col == "Class") && r != null) {
            Color c; if (UiTheme.ClassColors.TryGetValue(r.ClassName, out c)) { e.CellStyle.ForeColor = c; e.CellStyle.SelectionForeColor = c; e.CellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); }
        } else if (col == "Total (g)") { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; e.CellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); }
        else if (col == "Role" || col == "Top Ticket Items") { e.CellStyle.ForeColor = UiTheme.TextSecondary; }
    }

    private void GridHygiene_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) {
        if (e.RowIndex < 0 || e.Value == null) return;
        var r = gridHygiene.Rows[e.RowIndex].Tag as RaiderResult;
        string col = gridHygiene.Columns[e.ColumnIndex].Name;
        string val = e.Value.ToString();
        if ((col == "Raider" || col == "Class") && r != null) {
            Color c; if (UiTheme.ClassColors.TryGetValue(r.ClassName, out c)) { e.CellStyle.ForeColor = c; e.CellStyle.SelectionForeColor = c; e.CellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); }
        } else if (col == "Bad Gear / Trinkets" && val != "None") { e.CellStyle.ForeColor = UiTheme.Coral; e.CellStyle.SelectionForeColor = UiTheme.Coral; e.CellStyle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold); }
        else if (col == "Enchants Missing" && val != "None") { e.CellStyle.ForeColor = UiTheme.Amber; e.CellStyle.SelectionForeColor = UiTheme.Amber; }
        else if (col == "No-Flask" && !val.StartsWith("0/")) { e.CellStyle.ForeColor = UiTheme.Coral; e.CellStyle.SelectionForeColor = UiTheme.Coral; e.CellStyle.Font = new Font("Segoe UI", 9.2f, FontStyle.Bold); }
        else if (col == "Pots" && val == "0") { e.CellStyle.ForeColor = UiTheme.Amber; e.CellStyle.SelectionForeColor = UiTheme.Amber; }
    }

    private void GridBosses_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) {
        if (e.RowIndex < 0 || e.Value == null) return;
        var b = gridBosses.Rows[e.RowIndex].Tag as BossAuditResult;
        if (b == null) return;
        string col = gridBosses.Columns[e.ColumnIndex].Name;
        if (b.IsBetweenBossRow) { e.CellStyle.ForeColor = (col == "Spend (g)") ? UiTheme.Gold : UiTheme.TextMuted; e.CellStyle.SelectionForeColor = e.CellStyle.ForeColor; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Italic); return; }
        if (col == "Boss / Encounter") e.CellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        else if (col == "Spend (g)") { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; e.CellStyle.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); }
        else if (col == "Errors & Flags on Boss") {
            if (b.ErrorSummary == "Clean") { e.CellStyle.ForeColor = UiTheme.Emerald; e.CellStyle.SelectionForeColor = UiTheme.Emerald; }
            else {
                Color ec = (b.BadGearPulls > 0 || b.UnflaskedPulls > 0) ? UiTheme.Coral : UiTheme.Amber;
                e.CellStyle.ForeColor = ec; e.CellStyle.SelectionForeColor = ec; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            }
        }
    }

    private void OnGridRowSelected(DataGridView g) {
        if (g == null || g.SelectedRows.Count == 0) return;
        var r = g.SelectedRows[0].Tag as RaiderResult;
        if (r != null) ShowRaiderDetail(r);
    }

    private void OnBossRowSelected() {
        if (gridBosses == null || gridBosses.SelectedRows.Count == 0) return;
        var b = gridBosses.SelectedRows[0].Tag as BossAuditResult;
        if (b != null) ShowBossDetail(b);
    }

    private static string FormatCopper(long c) {
        if (c >= 10000) return string.Format("{0:0.00}g", c / 10000.0);
        if (c >= 100) return string.Format("{0:0.#}s", c / 100.0);
        return c + "c";
    }

    private void ShowRaiderDetail(RaiderResult r) {
        selectedRaider = r;
        selectedBoss = null;
        btnCopyCardImg.Visible = true; btnSaveCardImg.Visible = true;
        btnCopyCardImg.Enabled = true; btnSaveCardImg.Enabled = true; btnCopyPlayer.Enabled = true;
        btnCopyPlayer.Text = "Copy Text";
        lblLeftHdr.Text = "    CONSUMES USED";

        string displayName = anonMode ? (r.ClassName + " — " + r.Role) : (r.Name + "  (" + r.ClassName + " — " + r.Role + ")");
        lblDetailTitle.Text = string.Format("{0}   •   {1:0.0}g ({2:0.0}g/pull)   •   Grade: {3}", displayName, r.TotalG, r.PerPullG, r.Grade);
        Color clsCol; lblDetailTitle.ForeColor = UiTheme.ClassColors.TryGetValue(r.ClassName, out clsCol) ? clsCol : UiTheme.Gold;
        lblDetailMeta.Text = string.Format("Pulls: {0}   •   No-Flask: {1}/{0}   •   Potions: {2}   •   Deaths: {3} ({4} first / {5} early no-def)",
            r.Pulls, r.UnflaskedPulls, r.TotalPotionsUsed, r.BossDeaths, r.FirstDeaths, r.NoDefDeaths);

        gridPlayerConsumes.Columns.Clear(); gridPlayerConsumes.Rows.Clear();
        AddCol(gridPlayerConsumes, "Consume", 150, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        AddCol(gridPlayerConsumes, "Cat", 68, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridPlayerConsumes, "Qty", 56, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerConsumes, "Unit", 68, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerConsumes, "Total (g)", 78, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridPlayerConsumes, "%", 56, DataGridViewContentAlignment.MiddleRight);
        foreach (var cd in r.Consumes) gridPlayerConsumes.Rows.Add(cd.Name, cd.Category, cd.Count, FormatCopper(cd.UnitCopper), cd.TotalG, cd.Pct.ToString("0.0") + "%");

        cbGearSpec.Items.Clear();
        if (r.FlexPulls > 0) {
            lblGearHdr.Text = "    EQUIPPED GEAR & ENCHANTS  |  Viewing:";
            cbGearSpec.Items.Add(string.Format("Main Spec ({0}p — {1})", r.MainPulls, r.Grade));
            cbGearSpec.Items.Add(string.Format("Flex / Offspec ({0}p — {1})", r.FlexPulls, r.FlexGrade));
            cbGearSpec.Visible = true;
            cbGearSpec.SelectedIndex = 0;
        } else {
            lblGearHdr.Text = string.Format("    EQUIPPED GEAR & ENCHANTS (MAIN SPEC — {0} PULLS)", r.MainPulls);
            cbGearSpec.Visible = false;
            RenderGearList(r.GearSlots);
        }
    }

    private void RenderSelectedGearSpec() {
        if (selectedRaider == null) return;
        bool showFlex = cbGearSpec.Visible && cbGearSpec.SelectedIndex == 1;
        RenderGearList(showFlex ? selectedRaider.FlexGearSlots : selectedRaider.GearSlots);
    }

    private void RenderGearList(List<GearSlotDetail> slots) {
        gridPlayerGear.Columns.Clear(); gridPlayerGear.Rows.Clear();
        AddCol(gridPlayerGear, "Slot", 76, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerGear, "Equipped Item", 164, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerGear, "iLvl", 40, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerGear, "Enchant", 154, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerGear, "Temp / Oil", 96, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerGear, "Status / Flags", 110, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        foreach (var g in slots) {
            string st = string.IsNullOrEmpty(g.Notes) ? g.Status : (g.Status == "OK" || g.Status == "—" || g.Status == "Swap unenchanted" ? g.Notes : g.Status + ": " + g.Notes);
            int idx = gridPlayerGear.Rows.Add(g.SlotName, g.ItemName, g.ItemLevel > 0 ? (object)g.ItemLevel : "", g.PermEnchantName, g.TempEnchantName, st);
            gridPlayerGear.Rows[idx].Tag = g;
        }
    }

    private void ShowBossDetail(BossAuditResult b) {
        selectedBoss = b;
        selectedRaider = null;
        btnCopyCardImg.Visible = false; btnSaveCardImg.Visible = false;
        btnCopyPlayer.Text = "Copy Boss"; btnCopyPlayer.Enabled = true;
        cbGearSpec.Visible = false;

        lblDetailTitle.Text = string.Format("{0}   •   {1} ({2})   •   {3:0.0}g ({4:0.0}g/pull)", b.BossName, b.ResultLabel, b.DurationLabel, b.TotalG, b.PerPullG);
        lblDetailTitle.ForeColor = b.IsBetweenBossRow ? UiTheme.TextSecondary : (b.Killed ? UiTheme.Emerald : UiTheme.Coral);
        lblDetailMeta.Text = b.IsBetweenBossRow
            ? "Long-duration flasks, pre-raid elixirs, oils/stones & trash consumes popped >90s before a boss pull."
            : string.Format("Pulls: {0}   •   Potions: {1}   •   Deaths: {2} ({3} early no-def)   •   Unflasked: {4}   •   Bad Gear Pulls: {5}", b.Pulls, b.PotsUsed, b.Deaths, b.NoDefDeaths, b.UnflaskedPulls, b.BadGearPulls);

        lblLeftHdr.Text = "    SPEND BY RAIDER ON THIS BOSS";
        lblGearHdr.Text = string.Format("    PULLS & ERRORS ({0} PULLS)", b.Pulls);

        gridPlayerConsumes.Columns.Clear(); gridPlayerConsumes.Rows.Clear();
        if (!anonMode) AddCol(gridPlayerConsumes, "Raider", 118, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerConsumes, "Class", 64, DataGridViewContentAlignment.MiddleLeft);
        AddCol(gridPlayerConsumes, "Gold", 62, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridPlayerConsumes, "g/Pull", 52, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridPlayerConsumes, "Pots", 48, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerConsumes, "Consumes Used", 110, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        foreach (var rs in b.RaiderSpends) {
            int idx = anonMode ? gridPlayerConsumes.Rows.Add(rs.ClassName, rs.TotalG, rs.PerPullG, rs.PotsUsed, rs.TopConsumes)
                               : gridPlayerConsumes.Rows.Add(rs.Name, rs.ClassName, rs.TotalG, rs.PerPullG, rs.PotsUsed, rs.TopConsumes);
            gridPlayerConsumes.Rows[idx].Tag = rs;
        }

        gridPlayerGear.Columns.Clear(); gridPlayerGear.Rows.Clear();
        bool hasGroupTags = b.PullDetails.Any(x => !string.IsNullOrEmpty(x.GroupTag));
        AddCol(gridPlayerGear, "Pull", hasGroupTags ? 84 : 50, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridPlayerGear, "Time", 74, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerGear, "Result", 68, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridPlayerGear, "Dur", 62, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerGear, "Gold", 62, DataGridViewContentAlignment.MiddleRight, true);
        AddCol(gridPlayerGear, "Pots", 44, DataGridViewContentAlignment.MiddleRight);
        AddCol(gridPlayerGear, "Deaths", 68, DataGridViewContentAlignment.MiddleCenter);
        AddCol(gridPlayerGear, "Errors on Pull", 180, DataGridViewContentAlignment.MiddleLeft).AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        foreach (var pd in b.PullDetails) {
            string pLbl = pd.PullNum > 0 ? (string.IsNullOrEmpty(pd.GroupTag) ? ("#" + pd.PullNum) : ("#" + pd.PullNum + " (" + pd.GroupTag + ")")) : "\u2014";
            string dLbl = pd.PullNum > 0 ? string.Format("{0} ({1}nd)", pd.Deaths, pd.NoDefDeaths) : "—";
            int idx = gridPlayerGear.Rows.Add(pLbl, pd.StartTimeLabel, pd.Outcome, pd.DurationLabel, pd.TotalG, pd.PotsUsed, dLbl, pd.ErrorSummary);
            gridPlayerGear.Rows[idx].Tag = pd;
        }
    }

    private void GridPlayerConsumes_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) {
        if (e.RowIndex < 0 || e.Value == null) return;
        string col = gridPlayerConsumes.Columns[e.ColumnIndex].Name;
        var rs = gridPlayerConsumes.Rows[e.RowIndex].Tag as BossRaiderSpend;
        if (rs != null) {
            if (col == "Raider" || col == "Class") { Color c; if (UiTheme.ClassColors.TryGetValue(rs.ClassName, out c)) { e.CellStyle.ForeColor = c; e.CellStyle.SelectionForeColor = c; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); } }
            else if (col == "Gold" || col == "Spend (g)") { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
            return;
        }
        if (col == "Total (g)") { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
        else if (col == "Cat") {
            string v = e.Value.ToString();
            Color cc = v == "Flask" ? UiTheme.Purple : v == "Elixir" ? UiTheme.Emerald : v == "Potion" ? UiTheme.Sky : UiTheme.TextSecondary;
            e.CellStyle.ForeColor = cc;
            e.CellStyle.SelectionForeColor = cc;
        }
    }

    private void GridPlayerGear_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e) {
        if (e.RowIndex < 0 || e.Value == null) return;
        var pd = gridPlayerGear.Rows[e.RowIndex].Tag as BossPullDetail;
        if (pd != null) {
            string colP = gridPlayerGear.Columns[e.ColumnIndex].Name;
            if (colP == "Result") { Color rc = pd.Outcome == "Kill" ? UiTheme.Emerald : pd.Outcome == "Wipe" ? UiTheme.Coral : UiTheme.TextMuted; e.CellStyle.ForeColor = rc; e.CellStyle.SelectionForeColor = rc; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
            else if (colP == "Gold") { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
            else if (colP == "Errors on Pull") { Color ec = pd.Errors.Count > 0 ? UiTheme.Amber : UiTheme.Emerald; e.CellStyle.ForeColor = ec; e.CellStyle.SelectionForeColor = ec; }
            return;
        }
        var g = gridPlayerGear.Rows[e.RowIndex].Tag as GearSlotDetail;
        if (g == null) return;
        string col = gridPlayerGear.Columns[e.ColumnIndex].Name;
        if (col == "Enchant" || col == "Status / Flags") {
            if (g.IsBad) { e.CellStyle.ForeColor = UiTheme.Coral; e.CellStyle.SelectionForeColor = UiTheme.Coral; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
            else if (g.IsMissingCore) { e.CellStyle.ForeColor = UiTheme.Amber; e.CellStyle.SelectionForeColor = UiTheme.Amber; e.CellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold); }
            else if (g.IsMissingHeadLeg) { e.CellStyle.ForeColor = UiTheme.Gold; e.CellStyle.SelectionForeColor = UiTheme.Gold; }
            else if (col == "Enchant" && g.PermEnchantId > 0) { e.CellStyle.ForeColor = UiTheme.Emerald; e.CellStyle.SelectionForeColor = UiTheme.Emerald; }
        } else if (col == "Temp / Oil" && g.TempEnchantId > 0) { e.CellStyle.ForeColor = UiTheme.Sky; e.CellStyle.SelectionForeColor = UiTheme.Sky; }
    }

    // Export, Card, Live Watch & Maintenance helpers
    private Bitmap BuildCurrentPlayerCard() {
        string zoneLabel = (lastSummary != null && lastSummary.ZonesFound.Count > 0) ? string.Join(" + ", lastSummary.ZonesFound) : cbZone.SelectedItem.ToString();
        if (lastSummary != null && lastSummary.ZonesFound.Contains("Hyjal Summit") && !lastSummary.ZonesFound.Contains("The Barrow Deeps")) zoneLabel = "Hyjal Summit";
        bool showFlex = cbGearSpec.Visible && cbGearSpec.SelectedIndex == 1;
        return ReviewCardRenderer.Render(selectedRaider, zoneLabel, CurrentPricingLabel(), anonMode, showFlex,
            lastSummary != null ? lastSummary.RaidDateLabel : "", lastSummary != null ? lastSummary.DurationLabel : "");
    }

    private void CopyPlayerCardImage() {
        if (selectedRaider == null) return;
        using (var bmp = BuildCurrentPlayerCard()) Clipboard.SetImage(bmp);
        lblStatus.Text = "Copied PNG card for " + (anonMode ? selectedRaider.ClassName : selectedRaider.Name);
    }

    private void SavePlayerCardImage() {
        if (selectedRaider == null) return;
        string safe = Regex.Replace(anonMode ? selectedRaider.ClassName : selectedRaider.Name, @"[^A-Za-z0-9_-]", "_");
        using (var dlg = new SaveFileDialog { Filter = "PNG Image (*.png)|*.png", FileName = "raid_review_" + safe + "_" + DateTime.Now.ToString("yyyyMMdd") + ".png" }) {
            if (dlg.ShowDialog() != DialogResult.OK) return;
            using (var bmp = BuildCurrentPlayerCard()) bmp.Save(dlg.FileName, ImageFormat.Png);
            lblStatus.Text = "Saved " + Path.GetFileName(dlg.FileName);
        }
    }

    private void CopyPlayerDiscord() {
        if (activeNav == 3 && selectedBoss != null) {
            var b = selectedBoss;
            var sb = new StringBuilder();
            sb.AppendLine(string.Format("### Boss Audit: {0} — {1} ({2})", b.BossName, b.ResultLabel, b.DurationLabel));
            sb.AppendLine(string.Format("**Spend:** `{0:0.0}g` (`{1:0.0}g`/pull · `{2}` pulls) · **Pots:** `{3}` · **Deaths:** `{4}` (`{5}` no-def) · **Errors:** {6}",
                b.TotalG, b.PerPullG, b.Pulls, b.PotsUsed, b.Deaths, b.NoDefDeaths, b.ErrorSummary));
            Clipboard.SetText(sb.ToString());
            lblStatus.Text = "Copied " + b.BossName;
            return;
        }
        if (selectedRaider == null) return;
        var r = selectedRaider;
        Clipboard.SetText(string.Format("### {0} ({1} — {2}) | Spend: `{3:0.0}g` (`{4:0.0}g`/p) | Grade: `{5}` | Pots: `{6}` | Flags: {7}",
            anonMode ? r.ClassName : r.Name, r.ClassName, r.Role, r.TotalG, r.PerPullG, r.Grade, r.TotalPotionsUsed,
            r.BadGearNotes != "None" ? r.BadGearNotes : r.MissingEnchants));
        lblStatus.Text = "Copied summary for " + (anonMode ? r.ClassName : r.Name);
    }

    private void CopyDiscord() {
        if (lastSummary == null || lastSummary.Rows.Count == 0) return;
        var sb = new StringBuilder();
        string zones = string.Join(" + ", lastSummary.ZonesFound);
        string dm = string.IsNullOrEmpty(lastSummary.RaidDateLabel) ? "" : (" · " + lastSummary.RaidDateLabel + " (" + lastSummary.DurationLabel + ")");
        if (activeNav == 3) {
            sb.AppendLine(string.Format("### By-Boss Gold & Errors — {0}{1} ({2} pulls)", zones, dm, lastSummary.TotalPulls));
            sb.AppendLine("```");
            foreach (var b in lastSummary.Bosses) sb.AppendLine(string.Format("{0,-26} {1,2}p {2,-13} {3,6:0.0}g ({4,4:0.0}/p) | {5}", b.BossName.Length > 26 ? b.BossName.Substring(0, 26) : b.BossName, b.Pulls, b.ResultLabel, b.TotalG, b.PerPullG, b.ErrorSummary));
            sb.AppendLine("```");
        } else {
            sb.AppendLine(string.Format("### Raid Consume Audit — {0}{1} ({2} pulls · `{3:0.0}g`)", zones, dm, lastSummary.TotalPulls, lastSummary.GuildTotalG));
            sb.AppendLine("```");
            foreach (var r in lastSummary.Rows) sb.AppendLine(string.Format("{0,2}. {1,-18} {2,-7} {3,6:0.0}g ({4,4:0.0}/p)  {5}", r.Rank, anonMode ? r.Role : r.Name, r.ClassName, r.TotalG, r.PerPullG, r.Grade));
            sb.AppendLine("```");
        }
        Clipboard.SetText(sb.ToString());
        lblStatus.Text = "Copied Discord table!";
    }

    private void ExportCsv() {
        if (lastSummary == null || lastSummary.Rows.Count == 0) return;
        using (var dlg = new SaveFileDialog { Filter = "CSV File (*.csv)|*.csv", FileName = "raid_audit_" + DateTime.Now.ToString("yyyyMMdd") + ".csv" }) {
            if (dlg.ShowDialog() != DialogResult.OK) return;
            var sb = new StringBuilder();
            sb.AppendLine("Rank,Raider,Class,Role,Pulls,TotalG,PerPullG,FlaskG,ElixirG,PotionG,MiscG,Grade,Unflasked,Pots,Deaths,NoDefDeaths,MissingEnchants,BadGear");
            foreach (var r in lastSummary.Rows) sb.AppendLine(string.Format("{0},\"{1}\",{2},\"{3}\",{4},{5:0.0},{6:0.0},{7:0.0},{8:0.0},{9:0.0},{10:0.0},\"{11}\",{12},{13},{14},{15},\"{16}\",\"{17}\"",
                r.Rank, anonMode ? r.ClassName : r.Name, r.ClassName, r.Role, r.Pulls, r.TotalG, r.PerPullG, r.FlaskG, r.ElixirG, r.PotionG, r.MiscG, r.Grade, r.UnflaskedPulls, r.TotalPotionsUsed, r.BossDeaths, r.NoDefDeaths, r.MissingEnchants, r.BadGearNotes));
            File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
            lblStatus.Text = "Exported " + Path.GetFileName(dlg.FileName);
        }
    }

    private void SetupTrayAndWatcher() {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Dashboard", null, (s, e) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Toggle Live Watch", null, (s, e) => ToggleLiveWatch());
        menu.Items.Add("Exit", null, (s, e) => { liveWatchEnabled = false; trayIcon.Visible = false; Application.Exit(); });
        trayIcon = new NotifyIcon { Icon = SystemIcons.Shield, Text = "WoW Forever Raid Audit", ContextMenuStrip = menu, Visible = false };
        trayIcon.DoubleClick += (s, e) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        Resize += (s, e) => { if (WindowState == FormWindowState.Minimized && liveWatchEnabled) { Hide(); trayIcon.Visible = true; } };
        FormClosing += (s, e) => { if (liveTimer != null) liveTimer.Stop(); if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); } };
        liveTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        liveTimer.Tick += async (s, e) => await LiveWatchTickAsync();
    }

    private void ToggleLiveWatch() {
        liveWatchEnabled = !liveWatchEnabled;
        btnLiveWatch.Text = liveWatchEnabled ? "Stop Live Watch" : "Start Live Watch";
        btnLiveWatch.BackColor = liveWatchEnabled ? UiTheme.EmeraldBtn : UiTheme.SurfaceAlt;
        trayIcon.Visible = liveWatchEnabled;
        liveCardPanel.Invalidate();
        if (liveWatchEnabled) { liveTrackedLog = ""; liveLastLength = 0; liveTimer.Start(); lblStatus.Text = "Live Watch active (2s poll)"; }
        else { liveTimer.Stop(); lblStatus.Text = "Live Watch stopped"; }
    }

    private async Task LiveWatchTickAsync() {
        if (!liveWatchEnabled || liveParseRunning) return;
        try {
            string root = LocalGameData.FindWowForeverRoot();
            if (string.IsNullOrEmpty(root)) return;
            string logsDir = Path.Combine(root, "Logs");
            if (!Directory.Exists(logsDir)) return;
            var newest = new DirectoryInfo(logsDir).GetFiles("WoWCombatLog-*.txt")
                .OrderByDescending(f => Math.Max(f.CreationTimeUtc.Ticks, f.LastWriteTimeUtc.Ticks)).FirstOrDefault();
            if (newest == null) return;

            long curLen = 0;
            bool switched = (newest.FullName != liveTrackedLog);
            long prevLen = switched ? 0 : liveLastLength;
            string tail = "";
            using (var fs = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                curLen = fs.Length;
                if (!switched && curLen <= prevLen) return;
                if (curLen > prevLen) {
                    int cap = (int)Math.Min(curLen - prevLen, 512 * 1024);
                    byte[] buf = new byte[cap];
                    fs.Seek(curLen - cap, SeekOrigin.Begin);
                    int got = fs.Read(buf, 0, cap);
                    tail = Encoding.UTF8.GetString(buf, 0, got);
                }
            }
            liveTrackedLog = newest.FullName;
            liveLastLength = curLen;
            if (curLen == 0) return;
            if (!switched && prevLen > 0 && tail.IndexOf("ENCOUNTER_END,", StringComparison.Ordinal) < 0 && tail.IndexOf("COMBATANT_INFO,", StringComparison.Ordinal) < 0 && (DateTime.Now - liveLastSyncTime).TotalSeconds < 20) return;

            liveParseRunning = true;
            try {
                suppressAutoRun = true;
                SelectOrAddLogPath(newest.FullName);
                suppressAutoRun = false;
                await RunAuditAsync();
                liveLastSyncTime = DateTime.Now;
            } finally { liveParseRunning = false; }
        } catch { liveParseRunning = false; }
    }

    private void InstallInGameAddon() {
        try {
            string dir = InGameAddonSync.InstallAddon(GetSelectedLogPath());
            if (lastSummary != null && lastSummary.Rows.Count > 0) InGameAddonSync.ExportLiveData(lastSummary, GetSelectedLogPath(), CurrentPricingLabel());
            MessageBox.Show(this, "Installed ForeverRaidAudit AddOn to:\n" + dir + "\n\nType /reload in WoW and /fra to view live data!", "AddOn Installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        } catch (Exception ex) { MessageBox.Show(this, ex.Message, "AddOn Error"); }
    }

    private async Task SyncDbAsync() {
        lblStatus.Text = "Syncing DB2...";
        try {
            string msg = await Task.Run(() => LocalGameData.SyncFromWagoTools(GetSelectedLogPath()));
            lblStatus.Text = msg;
            if (lastSummary != null) await RunAuditAsync();
        } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Sync Note"); }
    }

    private async Task CheckForUpdatesAsync(bool silent) {
        try {
            var info = await Task.Run(() => AppUpdater.CheckForUpdate());
            if (info.HasUpdate) {
                if (MessageBox.Show(this, "Update v" + info.LatestVersion + " available!\n\n" + info.Notes + "\n\nInstall now?", "Update Available", MessageBoxButtons.YesNo) == DialogResult.Yes) {
                    await Task.Run(() => AppUpdater.DownloadAndApplyUpdate(info));
                    Application.Exit();
                }
            } else if (!silent) MessageBox.Show(this, "You are up to date (v" + AppUpdater.AppVersion + ").", "Up to Date");
        } catch { }
    }

    [STAThread]
    public static void Main() {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
}
