using BGOverlay.Readers;
using BGOverlay.Resources;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BGOverlay
{
    public class ResourceManager
    {
        public ResourceManager()
        {
            StringRefs         = new Dictionary<int, TLKEntry>();
            BIFEntries         = new List<BIFEntry>();
            BIFResourceEntries = new Dictionary<string, BIFResourceEntry>();
            BiffReaderCache    = new Dictionary<string, BIFFReader>();
            CREReaderCache     = new Dictionary<string, CREReader>();
            ITMReaderCache     = new Dictionary<string, ITMReader>();
            SPLReaderCache     = new Dictionary<string, SPLReader>();
            EFFReaderCache     = new Dictionary<string, EFFReader>();
            BAMReaderCache     = new Dictionary<string, BAMReader>();
        }

        public static ResourceManager Instance { get; private set; }

        public List<BIFResourceEntry> CREResourceEntries => BIFResourceEntries.Values.Where(x => x.Ext == BIFResourceEntry.Extension.CRE).ToList();
        public List<BIFResourceEntry> SPLResourceEntries => BIFResourceEntries.Values.Where(x => x.Ext == BIFResourceEntry.Extension.SPL).ToList();
        public List<BIFResourceEntry> EFFResourceEntries => BIFResourceEntries.Values.Where(x => x.Ext == BIFResourceEntry.Extension.EFF).ToList();
        public List<BIFResourceEntry> ITMResourceEntries => BIFResourceEntries.Values.Where(x => x.Ext == BIFResourceEntry.Extension.ITM).ToList();

        internal Dictionary<int, TLKEntry> StringRefs { get; private set; }
        public List<BIFEntry> BIFEntries                                = null; 
        public Dictionary<string, BIFResourceEntry> BIFResourceEntries  = null;
        public Dictionary<string, BIFFReader> BiffReaderCache           = null;
        public Dictionary<string, CREReader> CREReaderCache             = null;
        public Dictionary<string, ITMReader> ITMReaderCache             = null;
        public Dictionary<string, SPLReader> SPLReaderCache             = null;
        public Dictionary<string, EFFReader> EFFReaderCache             = null;
        public Dictionary<string, BAMReader> BAMReaderCache             = null;

        // The KEY/BIF index is built once at startup, but override/ is not in it at all - a
        // creature a mod dropped in there is perfectly spawnable and would otherwise read as
        // missing. Listed lazily and re-listed occasionally, since a folder someone is modding
        // can gain files while the game is open.
        private HashSet<string> overrideCreatures;
        private DateTime overrideCreaturesListedUtc = DateTime.MinValue;
        private static readonly TimeSpan OverrideListingTtl = TimeSpan.FromSeconds(30);
        private readonly object overrideGate = new object();

        /// <summary>
        /// Whether a creature ResRef names something this installation can actually spawn.
        ///
        /// Used to keep packs that reference creatures nobody has out of what viewers are offered
        /// and out of what a random summon can pick: a viewer spending points on an ambush that
        /// cannot happen is the one outcome worth ruling out up front.
        ///
        /// Unknown reads as "exists". Before the game is hooked there is no index to consult, and
        /// hiding every pack at that point would be far more wrong than letting one through.
        /// </summary>
        public bool CreatureExists(string resref)
        {
            if (string.IsNullOrWhiteSpace(resref))
                return false;

            var name = resref.Trim().ToUpperInvariant();

            if (BIFResourceEntries != null && BIFResourceEntries.ContainsKey(name + ".CRE"))
                return true;

            foreach (var inOverride in overrideCreatureNames())
            {
                if (inOverride == name)
                    return true;
            }

            return false;
        }

        private HashSet<string> overrideCreatureNames()
        {
            lock (overrideGate)
            {
                if (overrideCreatures != null && DateTime.UtcNow - overrideCreaturesListedUtc < OverrideListingTtl)
                    return overrideCreatures;

                var found = new HashSet<string>();
                try
                {
                    var folder = string.IsNullOrEmpty(Configuration.GameFolder)
                        ? null
                        : Path.Combine(Configuration.GameFolder, "override");

                    if (folder != null && Directory.Exists(folder))
                    {
                        foreach (var path in Directory.GetFiles(folder, "*.cre"))
                            found.Add(Path.GetFileNameWithoutExtension(path).ToUpperInvariant());
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("Could not list override creatures", ex);
                }

                overrideCreatures = found;
                overrideCreaturesListedUtc = DateTime.UtcNow;
                return overrideCreatures;
            }
        }

        public void Init()
        {
            ResourceManager.Instance = this;
            StringRefs = new TLKReader(dialogPath(Configuration.GameFolder, Configuration.Locale)).StringRefs;
            new KeyReader(this);
            loadBifs();
            indexPriestBuffs();
            indexPortraitIcons();
            indexPortraitSpellArt();
        }

        private readonly object localizedReadersGate = new object();
        private Dictionary<int, string> projectileFiles;

        internal SpellProjectile ReadSpellProjectile(int projectile)
        {
            lock (localizedReadersGate)
            {
                if (projectileFiles == null)
                {
                    projectileFiles = new Dictionary<int, string>();
                    var ids = ReadResource("PROJECTL.IDS");
                    if (ids != null)
                    {
                        foreach (var line in Encoding.ASCII.GetString(ids).Split('\n'))
                        {
                            var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                            if (fields.Length < 2) continue;
                            string token = fields[0];
                            bool hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                            if (int.TryParse(hex ? token.Substring(2) : token,
                                hex ? System.Globalization.NumberStyles.HexNumber : System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out int index) &&
                                fields[1].Length <= 8 && fields[1].IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                                projectileFiles[index] = fields[1].ToUpperInvariant() + ".PRO";
                        }
                    }
                }
                // SPL abilities use MISSILE.IDS numbering, one above PROJECTL.IDS.
                int id = projectile - 1;
                if (projectileFiles.TryGetValue(id, out string file))
                {
                    var pro = ReadResource(file);
                    if (pro != null && pro.Length >= 0x30 && Encoding.ASCII.GetString(pro, 0, 8) == "PRO V1.0")
                    {
                        bool explosion = BitConverter.ToUInt16(pro, 8) == 3 && pro.Length >= 0x21C;
                        int impact = explosion ? BitConverter.ToUInt16(pro, 0x21A) : id;
                        bool repeats = explosion && (pro[0x216] > 1 || (pro[0x201] & 3) != 0);
                        int hits = 1;
                        var member = pro;
                        while (member != null && member.Length >= 0x30 && BitConverter.ToUInt16(member, 8) == 2 &&
                            (BitConverter.ToUInt32(member, 0x2C) & 0x4400) == 0x400 && hits <= id)
                        {
                            member = projectileFiles.TryGetValue(id - hits, out string previous) ? ReadResource(previous) : null;
                            hits++;
                        }
                        return new SpellProjectile { Area = SpellArea.FromProjectile(pro), Hits = hits, Impact = impact,
                            AllegianceFlags = explosion ? pro[0x200] : 0,
                            Explosion = explosion, IgnoreCenter = (pro[0xC] & 16) != 0, Repeats = repeats };
                    }
                }
                // Hardcoded Magic_Missiles_1 through Magic_Missiles_11 in MISSILE.IDS.
                return new SpellProjectile { Impact = id, Hits = projectile >= 68 && projectile <= 78 ? projectile - 67 : 1 };
            }
        }

        private readonly Dictionary<uint, (int NameRef, string Bam)> portraitIcons =
            new Dictionary<uint, (int, string)>();
        private readonly Dictionary<uint, List<(int SpellName, string Art, bool Explicit)>> portraitSpells =
            new Dictionary<uint, List<(int, string, bool)>>();
        private readonly Dictionary<uint, Bitmap> resolvedPortraitArt = new Dictionary<uint, Bitmap>();

        private void indexPortraitIcons()
        {
            portraitIcons.Clear();
            var table = ReadResource("STATDESC.2DA");
            if (table == null) return;
            foreach (var line in Encoding.ASCII.GetString(table).Split('\n'))
            {
                var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 2 && uint.TryParse(fields[0], out var id)
                    && int.TryParse(fields[1], out var nameRef) && nameRef >= 0)
                    portraitIcons[id] = (nameRef, fields.Length > 2 ? fields[2] : null);
            }
        }

        internal (string Key, string Name, Bitmap Icon, uint Expires)? ReadPortraitBuff(uint id, uint expires)
        {
            if (!portraitIcons.TryGetValue(id, out var entry)) return null;
            lock (localizedReadersGate)
            {
                var name = BGEntity.DisplayName(GetStrRefText(entry.NameRef));
                if (name == null) return null;
                if (!resolvedPortraitArt.TryGetValue(id, out var icon))
                    resolvedPortraitArt[id] = icon = resolvePortraitArt(id, name, entry.Bam);
                return ("name:" + name, name, icon, expires);
            }
        }

        private void indexPortraitSpellArt()
        {
            portraitSpells.Clear();
            resolvedPortraitArt.Clear();
            var artBySpell = new Dictionary<string, (int Name, string Art)>(StringComparer.OrdinalIgnoreCase);
            var parents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var links = new List<(string Spell, uint Id, bool Explicit)>();
            string overrides = Path.Combine(Configuration.GameFolder, "override");
            var overrideBams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(overrides))
                overrideBams.UnionWith(Directory.EnumerateFiles(overrides, "*.bam").Select(Path.GetFileName));
            bool HasArt(string resref)
            {
                if (string.IsNullOrWhiteSpace(resref)) return false;
                string bam = resref.ToUpperInvariant() + ".BAM";
                return BIFResourceEntries.ContainsKey(bam) || overrideBams.Contains(bam);
            }
            foreach (var file in InstalledSpellFiles())
            {
                var spell = ReadResource(file.ToUpperInvariant());
                if (spell == null || spell.Length < 0x72) continue;
                string resref = Path.GetFileNameWithoutExtension(file);
                var art = SPLReader.HeaderIcon(spell);
                if (!HasArt(art)) art = SPLReader.ReadAbilityIcon(spell);
                if (HasArt(art))
                    artBySpell[resref] = (BitConverter.ToInt32(spell, 8), art);
                foreach (var helper in SPLReader.CalledSpells(spell, true).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!parents.TryGetValue(helper, out var callers))
                        parents[helper] = callers = new List<string>();
                    callers.Add(resref);
                }
                foreach (var status in SPLReader.PortraitIcons(spell).Distinct())
                    if (portraitIcons.ContainsKey(status.Id)) links.Add((resref, status.Id, status.Explicit));
            }

            foreach (var link in links)
            {
                if (!portraitSpells.TryGetValue(link.Id, out var spells))
                    portraitSpells[link.Id] = spells = new List<(int, string, bool)>();
                // Helpers without artwork inherit it only through a real cast-spell link.
                var pending = new Stack<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                pending.Push(link.Spell);
                while (pending.Count > 0)
                {
                    var resref = pending.Pop();
                    if (!seen.Add(resref)) continue;
                    if (artBySpell.TryGetValue(resref, out var source))
                        spells.Add((source.Name, source.Art, link.Explicit));
                    else if (parents.TryGetValue(resref, out var callers))
                        foreach (var caller in callers) pending.Push(caller);
                }
            }
        }

        private Bitmap resolvePortraitArt(uint id, string name, string portraitBam)
        {
            Bitmap icon = null;
            if (portraitBam == null || portraitBam == "****")
            {
                // STATES is a symbol font. Its first portrait glyph is at character 'A'.
                GetBAMReader("STATES")?.CycleIcons.TryGetValue((int)id + 'A', out icon);
            }
            else icon = GetBAMReader(portraitBam)?.Image;

            if (!portraitSpells.TryGetValue(id, out var spells)) return icon;
            // Many unrelated spells inflict conditions such as blindness. Prefer the
            // namesake, or use the art when all spells applying this icon agree on it.
            var namesakes = spells.Where(s => string.Equals(name, GetStrRefText(s.SpellName),
                StringComparison.OrdinalIgnoreCase)).ToList();
            IEnumerable<(int SpellName, string Art, bool Explicit)> candidates = spells;
            if (namesakes.Count > 0) candidates = namesakes;
            else if (spells.Any(s => s.Explicit)) candidates = spells.Where(s => s.Explicit);
            var refs = candidates.Select(s => s.Art).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
            if (namesakes.Count == 0 && refs.Length > 1) return icon;

            void Consider(string bam)
            {
                var candidate = GetBAMReader(bam)?.Image;
                if (candidate != null && (icon == null || candidate.Width * candidate.Height > icon.Width * icon.Height))
                    icon = candidate;
            }
            foreach (var art in refs)
            {
                Consider(art);
                if (art.EndsWith("B", StringComparison.OrdinalIgnoreCase))
                    Consider(art.Substring(0, art.Length - 1) + "C");
            }
            return icon;
        }

        public async Task<bool> ReloadGameStringsAsync(string locale)
        {
            var gameFolder = Configuration.GameFolder;
            var path = dialogPath(gameFolder, locale);
            var strings = await Task.Run(() => new TLKReader(path).StringRefs);
            if (Instance != this || Configuration.GameFolder != gameFolder)
                return false;

            // Readers cache resolved display strings, including spell names nested in items
            // and item names and localized flags nested in creatures.
            lock (localizedReadersGate)
            {
                StringRefs = strings;
                CREReaderCache.Clear();
                ITMReaderCache.Clear();
                SPLReaderCache.Clear();
                immunityIconsByName = null;
                resolvedPortraitArt.Clear();
                effectSourceItems.Clear();
            }
            return true;
        }

        private static string dialogPath(string gameFolder, string locale) =>
            Path.Combine(gameFolder, "lang", locale, "dialog.tlk");

        private readonly Dictionary<string, string> priestBuffParents =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Spell slots and helper resrefs vary between IWDEE and BG installations with IWD spells.
        // Resolve the installed SPL via SPELL.IDS, then follow its actual cast-spell effects.
        private void indexPriestBuffs()
        {
            priestBuffParents.Clear();
            var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "CLERIC_CHANT", "CLERIC_PRAYER", "CLERIC_RECITATION", "CLERIC_RIGHTEOUS_WRATH_OF_THE_FAITHFUL"
            };
            var ids = ReadResource("SPELL.IDS");
            if (ids == null) return;
            foreach (var line in Encoding.ASCII.GetString(ids).Split('\n'))
            {
                var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || !symbols.Contains(fields[1]) ||
                    !int.TryParse(fields[0], out int slot) || slot < 1000 || slot >= 2000) continue;

                string parent = $"SPPR{slot - 1000:D3}.SPL";
                foreach (var helper in SPLReader.CalledSpells(ReadResource(parent)))
                    priestBuffParents[helper] = parent;
            }
        }

        internal string BuffSpellFilename(string source)
        {
            return priestBuffParents.TryGetValue(source, out var parent) ? parent : source + ".SPL";
        }

        private readonly Dictionary<string, ITMReader> effectSourceItems =
            new Dictionary<string, ITMReader>(StringComparer.OrdinalIgnoreCase);

        internal ITMReader GetEffectSourceItem(string filename)
        {
            lock (localizedReadersGate)
            {
                if (!effectSourceItems.TryGetValue(filename, out var item))
                {
                    // Inventory lookups can match a shortened resref by suffix. An effect
                    // already carries the full resref, so require an exact resource here.
                    if (BIFResourceEntries.ContainsKey(filename.ToUpperInvariant()) ||
                        File.Exists(Path.Combine(Configuration.GameFolder, "override", filename)))
                    {
                        item = GetITMReader(filename);
                    }
                    effectSourceItems[filename] = item;
                }
                return item;
            }
        }

        internal string[][] ReadTable(string file)
        {
            var bytes = ReadResource(file);
            return bytes == null ? Array.Empty<string[]>() : Encoding.ASCII.GetString(bytes)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(new[] { "//" }, StringSplitOptions.None)[0].Trim())
                .Where(line => line.Length > 0)
                .Select(line => line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).ToArray();
        }

        private string[][] spellProtectionRules;
        private string[][] kits;
        private readonly Dictionary<string, int?> firstSlotLevels = new Dictionary<string, int?>();

        public int ResolveKitMask(int kit)
        {
            if ((kit & 0x4000) == 0 || kit == 0x4000) return kit;
            lock (localizedReadersGate)
            {
                if (kits == null) kits = ReadTable("KITLIST.2DA");
                int column = kits.Length > 2 ? Array.FindIndex(kits[2], x =>
                    string.Equals(x, "UNUSABLE", StringComparison.OrdinalIgnoreCase)) + 1 : 0;
                int row = kit & ~0x4000;
                if (column <= 0 || row < 0 || row >= kits.Length - 3 || kits[row + 3].Length <= column) return 0;
                var value = kits[row + 3][column];
                return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && int.TryParse(value.Substring(2),
                    System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int mask)
                    ? mask : 0;
            }
        }

        public int? FirstPriestSlotLevel(CREReader.CLASS cls)
        {
            string file = cls == CREReader.CLASS.PALADIN ? "MXSPLPAL.2DA" : "MXSPLRAN.2DA";
            lock (localizedReadersGate)
            {
                if (!firstSlotLevels.TryGetValue(file, out var first))
                {
                    var table = ReadTable(file);
                    int column = table.Length > 2 ? Array.IndexOf(table[2], "1") + 1 : 0;
                    if (column > 0)
                        foreach (var row in table.Skip(3))
                            if (row.Length > column && int.TryParse(row[0], out int level) && level > 0 &&
                                int.TryParse(row[column], out int slots) && slots > 0 && (!first.HasValue || level < first))
                                first = level;
                    firstSlotLevels[file] = first;
                }
                return first;
            }
        }

        private readonly Dictionary<string, SpellAbility[]> itemUseAbilities = new Dictionary<string, SpellAbility[]>(StringComparer.OrdinalIgnoreCase);

        public SpellAbility ItemUseAbility(string resref, int index)
        {
            if (index < 0) return null;
            lock (localizedReadersGate)
            {
                if (!itemUseAbilities.TryGetValue(resref, out var abilities))
                    itemUseAbilities[resref] = abilities = SpellAbility.Read(this, resref.ToUpperInvariant(), true);
                return index < abilities.Length ? abilities[index] : null;
            }
        }

        internal string[] SpellProtectionRule(int index)
        {
            lock (localizedReadersGate)
            {
                if (spellProtectionRules == null) spellProtectionRules = ReadTable("SPLPROT.2DA");
                return index >= 0 && index < spellProtectionRules.Length - 3 ? spellProtectionRules[index + 3] : null;
            }
        }

        internal byte[] ReadResource(string filename)
        {
            var path = Path.Combine(Configuration.GameFolder, "override", filename);
            try
            {
                if (File.Exists(path)) return File.ReadAllBytes(path);
                if (!BIFResourceEntries.TryGetValue(filename, out var entry)) return null;
                var archive = entry.BiffEntry.BIFFilePath;
                var bif = GetBIFFReader(Path.GetFileName(archive));
                if (bif == null || !bif.BIFFV1FileEntries.TryGetValue(entry.ResourceLocator & 0xfffff, out var file)) return null;
                using (var reader = new BinaryReader(File.OpenRead(archive)))
                {
                    reader.BaseStream.Position = file.Offset;
                    return reader.ReadBytes(file.Size);
                }
            }
            catch (IOException ex)
            {
                Logger.Error($"Could not read {filename}", ex);
                return null;
            }
        }

        private void loadBifs()
        {
            var allBifs = new DirectoryInfo($"{Configuration.GameFolder}\\data").GetFiles().Select(x => x.Name);
            foreach (var bifFile in allBifs)
            {
                GetBIFFReader(bifFile);
            }
        }

        public string GetStrRefText(int strRef)
        {
            if (strRef == -1)
            {
                return "-1";
            }
            TLKEntry result;
            if (!StringRefs.TryGetValue(strRef, out result)) {
                return "<NO IDEA>";
            }
            return result.Text;
        }

        public SPLReader GetSPLReader(string splFilename)
        {
            splFilename = splFilename.ToUpperInvariant();
            SPLReader reader = null;
            try
            {
                // The UI resolves active casts while the scanner can resolve effects.
                lock (localizedReadersGate)
                {
                    if (!SPLReaderCache.TryGetValue(splFilename, out reader))
                    {
                        reader = new SPLReader(this, splFilename);
                        SPLReaderCache[splFilename] = reader;
                        Logger.Info($"SPLReader created: {splFilename}");
                    }
                }
            } catch (Exception ex)
            {
                Logger.Error($"Could not create an SPLReader: {splFilename}", ex);
            }
            
            return reader;
        }

        public EFFReader GetEFFReader(string effFilename)
        {
            effFilename = effFilename.ToUpperInvariant();
            EFFReader reader = null;
            try
            {
                if (!EFFReaderCache.TryGetValue(effFilename, out reader))
                {
                    reader = new EFFReader(this, effFilename);
                    EFFReaderCache[effFilename] = reader;
                    Logger.Info($"EFFReader created: {effFilename}");
                }
            } catch (Exception ex)
            {
                Logger.Error($"Could not create an EFFReader: {effFilename}", ex);
            }
            return reader;
        }

        public BIFFReader GetBIFFReader(string bifFilename)
        {
            bifFilename = bifFilename.ToUpperInvariant();
            BIFFReader reader = null;
            try
            {
                lock (BiffReaderCache)
                {
                    if (!BiffReaderCache.TryGetValue(bifFilename, out reader))
                    {
                        reader = new BIFFReader(bifFilename);
                        BiffReaderCache[bifFilename] = reader;
                        Logger.Info($"BIFFReader created: {bifFilename}");
                    }
                }
            } catch (Exception ex)
            {
                Logger.Error($"Could not create an BIFReader: {bifFilename}", ex);
            }
            return reader;
        }

        public CREReader GetCREReader(string creFilename)
        {
            lock (localizedReadersGate)
            {
                creFilename = creFilename.ToUpperInvariant();
                CREReader reader;
                // Cache entries are always stored under this exact normalized filename (see
                // BIFResourceEntry.LoadCREFiles), so try the O(1) lookup first and only fall
                // back to the O(n) suffix scan when that misses.
                if (!CREReaderCache.TryGetValue(creFilename, out reader))
                {
                    var key = CREReaderCache.Keys.FirstOrDefault(x => x.EndsWith(creFilename));
                    if (key != null)
                    {
                        reader = CREReaderCache[key];
                        return reader;
                    }

                    if (creFilename == "<ERROR>.CRE")
                    {
                        return null;
                    }
                    try
                    {
                        reader = new CREReader(this, creFilename);
                        if (reader.Version == null)
                        {
                            key = CREReaderCache.Keys.FirstOrDefault(x => x.EndsWith(creFilename)) ?? creFilename;
                            reader = CREReaderCache[key];
                            Logger.Info($"CREReader created: {creFilename}");
                        }
                        else
                        {
                            CREReaderCache[creFilename] = reader;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Could not create a CREReader: {creFilename}", ex);
                        reader = null;
                    }

                }

                return reader;
            }
        }

        public ITMReader GetITMReader(string itmFilename)
        {
            lock (localizedReadersGate)
            {
                itmFilename = itmFilename.ToUpperInvariant();
                ITMReader reader;
                if (!ITMReaderCache.TryGetValue(itmFilename, out reader))
                {
                    if (itmFilename == "<ERROR>.ITM")
                    {
                        return null;
                    }
                    try
                    {
                        reader = new ITMReader(this, itmFilename);
                        if (reader.Version == null)
                        {
                            var key = ITMReaderCache.Keys.FirstOrDefault(x => x.EndsWith(itmFilename));
                            reader = ITMReaderCache[key];
                            Logger.Info($"ITMReader created: {itmFilename}");
                        }
                        else
                        {
                            ITMReaderCache[itmFilename] = reader;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Could not create an ITMReader: {itmFilename}", ex);
                        reader = null;
                    }

                }

                return reader;
            }
        }

        private Dictionary<string, Lazy<Bitmap>> immunityIconsByName;

        internal Bitmap GetSpellImmunityIcon(SPLReader spell)
        {
            if (spell == null) return null;
            lock (localizedReadersGate)
            {
                if (HasSpellName(spell))
                {
                    if (immunityIconsByName == null) immunityIconsByName = IndexImmunityIcons();
                    if (immunityIconsByName.TryGetValue(spell.Name1, out var icon)) return icon.Value;
                }
                return ReadImmunityIcon(spell);
            }
        }

        private static bool HasSpellName(SPLReader spell) =>
            !string.IsNullOrWhiteSpace(spell?.Name1) && spell.Name1 != "-1" &&
            spell.Name1 != "<NO TEXT>" && spell.Name1 != "<NO IDEA>";

        private IEnumerable<string> InstalledSpellFiles()
        {
            var files = SPLResourceEntries.Select(entry => entry.FullName);
            var overrides = Path.Combine(Configuration.GameFolder, "override");
            if (Directory.Exists(overrides))
                files = files.Concat(Directory.EnumerateFiles(overrides, "*.spl").Select(Path.GetFileName));
            return files.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private Dictionary<string, Lazy<Bitmap>> IndexImmunityIcons()
        {
            // Immunities are displayed once per name. Prefer the spell that owns its
            // spellbook art, then other spellbook art, with a stable tie-break for aliases.
            var variants = InstalledSpellFiles()
                .Select(file => new { ResRef = Path.GetFileNameWithoutExtension(file), Spell = GetSPLReader(file) })
                .Where(v => HasSpellName(v.Spell))
                .OrderByDescending(v => string.Equals(v.Spell.IconBAM, v.ResRef + "C", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(v => v.Spell.IconBAM.EndsWith("C", StringComparison.OrdinalIgnoreCase))
                .ThenBy(v => v.ResRef, StringComparer.OrdinalIgnoreCase);
            return variants.GroupBy(v => v.Spell.Name1).ToDictionary(group => group.Key,
                group => new Lazy<Bitmap>(() => group.Select(v => ReadImmunityIcon(v.Spell)).FirstOrDefault(icon => icon != null)));
        }

        private Bitmap ReadImmunityIcon(SPLReader spell)
        {
            var iconBam = spell.IconBAM;
            // Some variants (e.g. IWD's Cloudkill trap) reference the action-button
            // artwork. Use its spellbook counterpart on the card when available.
            if (iconBam?.EndsWith("B", StringComparison.OrdinalIgnoreCase) == true)
            {
                var spellbook = GetBAMReader(iconBam.Substring(0, iconBam.Length - 1) + "C")?.Image;
                if (spellbook != null) return spellbook;
            }
            return spell.CastingIcon;
        }

        public BAMReader GetBAMReader(string bamFilename)
        {
            if (string.IsNullOrWhiteSpace(bamFilename?.Trim('\0')))
                return null;
            bamFilename = bamFilename.ToUpperInvariant();
            BAMReader reader = null;
            try
            {
                lock (BAMReaderCache)
                {
                    if (!BAMReaderCache.TryGetValue(bamFilename, out reader))
                    {
                        reader = new BAMReader(this, bamFilename);
                        BAMReaderCache[bamFilename] = reader;
                        Logger.Info($"BAMReader created: {bamFilename}");
                    }
                }
            } catch (Exception ex)
            {
                Logger.Error($"Could not create a BAMReader: {bamFilename}", ex);
            }
            
            return reader;
        }

    }
}
