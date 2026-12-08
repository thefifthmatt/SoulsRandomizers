using SoulsFormats;
using SoulsIds;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using static Org.BouncyCastle.Asn1.Cmp.Challenge;
using static RandomizerCommon.AnnotationData;
using static RandomizerCommon.ExternalItemPreset;
using static RandomizerCommon.LocationData;
using static RandomizerCommon.Messages;
using static RandomizerCommon.Util;

namespace RandomizerCommon
{
    public class HintMarker
    {
        private static readonly Regex phraseRe = new Regex(@"\s*;\s*");
        private static readonly Regex miniRe = new Regex(@"^m3[0-2]|^m18");

        private readonly GameData game;
        private readonly LocationData data;
        private readonly AnnotationData ann;
        private readonly Messages messages;
        private readonly Events events;
        private readonly EldenCoordinator coord;
        private readonly ExternalItemPreset externalPreset;
        private readonly ExternalLocationData externalData;

        public HintMarker(
            GameData game,
            LocationData data,
            AnnotationData ann,
            Messages messages,
            Events events,
            EldenCoordinator coord,
            ExternalItemPreset externalPreset,
            ExternalLocationData externalData)
        {
            this.game = game;
            this.data = data;
            this.ann = ann;
            this.messages = messages;
            this.events = events;
            this.coord = coord;
            this.externalPreset = externalPreset;
            this.externalData = externalData;
        }

        public class HintMarkerConfig
        {
            public List<string> DebugInfo { get; set; }
            // Used to enable the hints system in-game
            public int EnableFlag { get; set; }
            public List<HintArea> Areas { get; set; }
            public List<HintItem> Items { get; set; }
            public List<HintUpgradeItem> UpgradeItems { get; set; }
        }

        public class HintArea
        {
            // Game areas, space-delimited. This should completely partition all logical areas.
            public string Includes { get; set; }
            // The bonfire name which hints this area overall
            public string MainBonfire { get; set; }
            // All bonfire in this area, semicolon-delimited. Visiting any of these is counted for visiting the area.
            // Subcategories can be used to mean every bonfire in that subcategory. !Bonfire is used to exclude a bonfire.
            public string Bonfires { get; set; }
            // Inherits Bonfires field from parent area
            public string Parent { get; set; }
            // The name to show on the marker instead of the first of Bonfires (if defined) or MainBonfire (if defined).
            // Currently this must exist in PlaceName FMG already.
            public string DisplayName { get; set; }
            // Event name for the area boss, or entity id otherwise.
            // This should match the one in itemlocations.txt and it should be associated with a boss or altboss event.
            public string Boss { get; set; }
            // Defeat flag. Normally filled in from itemlocations.txt, but should be specified otherwise (usually needed for overworld bosses)
            public uint BossFlag { get; set; }
            // The bonfire name used for the boss location. We can just use the entity id for now?
            // public string BossBonfire { get; set; }
            public string Comment { get; set; }
            [YamlIgnore]
            public List<int> BonfireIds = new List<int>();
            [YamlIgnore]
            public int MainBonfireId { get; set; }
            [YamlIgnore]
            public Entity BossId { get; set; }
            [YamlIgnore]
            public uint BossMarker { get; set; }
            [YamlIgnore]
            public bool Unused { get; set; }
        }

        public class HintItem
        {
            // An item with check handling, or a space-delimited list of several
            public string Name { get; set; }
            // First name of multiple, if it can optionally be a multi-item
            public string MultiName { get; set; }
            // Better name for more complicated items
            public string DisplayName { get; set; }
            // Excuses
            public string Comment { get; set; }
            // A way to check the item's area has actually been explored. Not used
            public string UnexploredCheck { get; set; }
            // Alternate ways to check for item hint necessity or dependency satisfaction.
            // Conditional checks are ignored if the condition is not met.
            // If this is null, it is assumed to be a single req with CheckItem = self.
            // If it is empty, the item is assumed to be always available.
            // If there are multiple eligible checks/alts, all of them will be required (AND condition).
            public List<HintReq> Reqs { get; set; }
            // The same list but with conditions evaluated
            [YamlIgnore]
            public List<HintReq> FilterReqs { get; set; }
        }

        public class HintUpgradeItem
        {
            // Keep it simple for now. ItemAnnotation could be used in the future if needed.
            // An item with check handling, or a space-delimited list of several
            public string Name { get; set; }
            // An ordered progression of names
            public List<string> Names { get; set; }
            // While it's a simple listing, the items in order
            [YamlIgnore]
            public List<ItemKey> Keys { get; set; }
        }

        public class HintReq
        {
            // An area which must be required (or not) for this check to be considered. This is ignored on the second pass.
            public string AreaCondition { get; set; }
            public string NotAreaCondition { get; set; }
            // An option which must be enabled (or not) for this check to be considered. This is ignored on the second pass.
            public string OptionCondition { get; set; }
            public string NotOptionCondition { get; set; }
            // Which pass to check it in, first or second
            public string PassCondition { get; set; }
            // The item to use a flag for direct hinting, and item possession for dependencies.
            // Either "self" or null, currently
            public string CheckItem { get; set; }
            // A flag being on, which should be checked instead of checking item possession/flags.
            // 182 for initial Great Runes, individual gate activation for Imbued Sword Keys.
            public int CheckFlag { get; set; }
            // A flag being on, which should be checked as a redundant alternative to getting the item,
            // either when hinting it directly or using it as a dependency.
            // Like Altus flag for Dectus, gate flag for Rusty Key.
            // But - don't account for skips not part of logic, like the one down to Snowfield.
            public int AltFlag { get; set; }
            // An item in one's possession, which should be checked as a redundant alternative to getting this time.
            // Like Academy Glintstone Key for Drawing Room Key (assuming a NotAreaCondition of the drawing room)
            public string AltItem { get; set; }
        }

        public record MarkerKey(string Item = null, ItemLocKey Key = null)
        {
            public static MarkerKey FromItem(string item) => new MarkerKey(Item: item);
            public static MarkerKey FromLoc(ItemLocKey key) => new MarkerKey(Key: key);
        }

        public enum MarkerType
        {
            Other = 0,
            Church = 3,
            Catacombs = 4,
            Ruins = 5,
            Shack = 6,
            Tower = 8,
            Evergaol = 9,
            Gate = 10,
            Bridge_Of_Sacrifice = 11,
            Cave = 13,
            Tunnel = 14,
            Well = 15,
            Grave = 16,
            Rise = 17,
            Fort = 18,
            Pasture = 19,
            Cathedral = 20,
            Lift = 21,
            Divine_Tower = 23,
            Castle_Morne = 25,
            Caria_Manor = 26,
            Shaded_Castle = 27,
            Redmane_Castle = 28,
            Castle_Sol = 29,
            Erdtree = 30,
            Lake_Town = 32,
            Sellia = 33,
            Ordina = 34,
            Frenzied_Flame_Village = 35,
            Windmill_Village = 36,
            Ailing_Village = 37,
            Jarburg = 38,
            Albinaurics_Village = 39,
            Hermit_Village = 40,
            Mohgwyn_Mausoleum = 45,
            Underground = 46,
            Underground_Ruins = 47,
            Stormveil_Castle = 50,
            Raya_Lucaria = 51,
            Four_Belfries = 52,
            Precipice = 53,
            Bestial_Sanctum = 54,
            Haligtree = 55,
            Haligtree_Brace = 56,
            Forge = 57,
            Volcano_Manor = 58,
            Farum_Azula = 59,
            Leyndell = 60,
            Subterranean = 61,
            Carian_Study_Hall = 66,
            NPC = 80,
            Grace_Arrow = 83,
            Roots_Guide_Arrow = 84,
            Roots_Guide = 85,
            Red_Mark = 87,
            Rold_Route = 88,
        }

        private string formatMap(IEnumerable<byte> bytes) => "m" + string.Join("_", bytes.Select(b => b == 0xFF ? "XX" : $"{b:d2}"));
        private List<byte> parseMap(string map) => map.TrimStart('m').Split('_').Select(p => byte.Parse(p)).ToList();

        [Localize]
        private static readonly Text hintPurchase =
            new Text("Purchase a required item marker", "GameMenu_hintPurchase");
        [Localize]
        private static readonly Text hintRequirementFailed =
            new Text("Get to the Altus Plateau first!", "GameMenu_hintRequirementFailed");
        [Localize]
        private static readonly Text hintRequirementFailedBoss =
            new Text("Exact location hints in an area are only\n" +
                     "available after defeating the area's main boss.", "GameMenu_hintRequirementFailedBoss");
        [Localize]
        private static readonly Text hintRequirementFailedOption =
            new Text("The randomizer option for exact location hints was not enabled.", "GameMenu_hintRequirementFailedOption");
        [Localize]
        private static readonly Text hintMarkArea =
            new Text("Mark a required item's overall area", "GameMenu_hintMarkArea");
        [Localize]
        private static readonly Text hintMarkItem =
            new Text("Mark a required item's exact location (more expensive)", "GameMenu_hintMarkItem");
        [Localize]
        private static readonly Text hintNoItems =
            new Text("No key items left!", "GameMenu_hintNoItems");
        [Localize]
        private static readonly Text hintLabelArea =
            new Text("Somewhere in {0}", "GameMenu_hintLabelArea");
        [Localize]
        private static readonly Text hintMarkedArea =
            new Text("A mark was made in {0}", "GameMenu_hintMarkedArea");

        [Localize]
        private static readonly Text hintRequiredItem =
            new Text("Required item", "GameMenu_hintRequiredItem");

        [Localize]
        private static readonly Text hintUpgradePurchase =
            new Text("Purchase an upgrade item marker", "GameMenu_hintUpgradePurchase");
        [Localize]
        private static readonly Text hintNoUpgradeItems =
            new Text("No upgrade items left!", "GameMenu_hintNoUpgradeItems");

        // TODO: Make hidden tear available before Mountaintops (maybe even Leyndell)
        [Localize]
        private static readonly Text hintItemLabel =
            new Text("{0} in {1}", "GameMenu_hintItemLabel");
        [Localize]
        private static readonly Text hintItemLabelArea =
            new Text("{0} somewhere in {1}", "GameMenu_hintItemLabelArea");

        // Non-localized Text just for FMGArg usage. Maybe find a way to auto-fill this in configs instead.
        private static readonly Text identity = new Text("{0}", "identity");

        public void Write(RandomizerOptions opt, Permutation perm, PermutationWriter.Result permResult)
        {
            // Get some bonfire names
            FMGX placeFmg = game.ItemFMGs["PlaceName"];
            FMGX warpFmg = game.MenuFMGs["GR_MenuText"];
            Dictionary<string, int> revNameIds = new Dictionary<string, int>();
            foreach (FMG.Entry entry in placeFmg.Entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Text))
                {
                    revNameIds[entry.Text] = entry.ID;
                }
            }
            Dictionary<int, string> cats = new Dictionary<int, string>();
            foreach (PARAM.Row row in game.Params["BonfireWarpSubCategoryParam"].Rows)
            {
                if (!game.BonfireCats.TryGetValue(row.ID, out string name))
                {
                    int nameId = (int)row["textId"].Value;
                    name = warpFmg[nameId];
                }
                if (string.IsNullOrWhiteSpace(name)) continue;
                int tab = (ushort)row["tabId"].Value;
                cats[row.ID] = name;
            }

            // Category/bonfire name to row ID
            Dictionary<string, List<int>> bonfiresByCats = new Dictionary<string, List<int>>();
            Dictionary<string, List<int>> bonfiresByNames = new Dictionary<string, List<int>>();
            foreach (PARAM.Row row in game.Params["BonfireWarpParam"].Rows)
            {
                if (!game.BonfireNames.TryGetValue(row.ID, out string name))
                {
                    int nameId = (int)row["textId1"].Value;
                    name = placeFmg[nameId];
                }
                if (string.IsNullOrWhiteSpace(name)) continue;
                int cat = (int)row["bonfireSubCategoryId"].Value;
                if (cats.TryGetValue(cat, out string subName))
                {
                    AddMulti(bonfiresByCats, subName, row.ID);
                }
                AddMulti(bonfiresByNames, name, row.ID);
            }

            if (opt["markbonfires"])
            {
                // Test for global position mapping (not needed for any other markers, at least)
                foreach (PARAM.Row row in game.Params["BonfireWarpParam"].Rows)
                {
                    string name = placeFmg[(int)row["textId1"].Value];
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    int cat = (int)row["bonfireSubCategoryId"].Value;
                    List<byte> mapParts = game.GetMapParts(row);
                    string mapId = formatMap(mapParts);
                    Vector3 mapPos = new Vector3((float)row["posX"].Value, (float)row["posY"].Value, (float)row["posZ"].Value);
                    (Vector3 pos, EldenCoordinator.Tile tile) = coord.ToGlobalCoords(mapParts, mapPos);
                    List<byte> toMap = new List<byte> { (byte)tile.Type, (byte)tile.X, (byte)tile.Z, 0 };
                    Vector3 mapPos2 = coord.ToLocalCoords(toMap, pos);
                    AddConditionalMark((int)row["textId1"].Value, formatMap(toMap), mapPos2, 6001, 6001);
                }
            }

            IDeserializer deserializer = new DeserializerBuilder().Build();
            string path = $@"{game.Dir}\Base\hintmarks.txt";
            HintMarkerConfig config;
            using (var reader = File.OpenText(path))
            {
                config = deserializer.Deserialize<HintMarkerConfig>(reader);
            }

            // Process config first
            Dictionary<string, HintItem> items = new Dictionary<string, HintItem>();
            foreach (HintItem item in config.Items)
            {
                if (item.Reqs == null)
                {
                    item.Reqs = new List<HintReq> { new HintReq { CheckItem = "self" } };
                }
                foreach (HintReq req in item.Reqs)
                {
                    if (req.AreaCondition != null && !ann.Areas.ContainsKey(req.AreaCondition)) throw new Exception(req.AreaCondition);
                    if (req.NotAreaCondition != null && !ann.Areas.ContainsKey(req.NotAreaCondition)) throw new Exception(req.NotAreaCondition);
                }
                IEnumerable<string> getLogicItems(string itemName)
                {
                    if (ann.Items.ContainsKey(itemName))
                    {
                        return new[] { itemName };
                    }
                    // MultiName is used to given items multinames explicitly, but this can be done for most key items now, so try to infer it
                    else if (ann.Items.TryGetValue(itemName + "1", out ItemKey multiKey)
                        && ann.MultiItems.TryGetValue(multiKey, out MultiItem multiItem))
                    {
                        return multiItem.Names;
                    }
                    else throw new Exception($"Internal error: missing {itemName}");
                }
                foreach (string itemName in item.Name.Split(' ').SelectMany(getLogicItems))
                {
                    items[itemName] = item;
                }
            }
            HashSet<ItemKey> hintItemKeys = new HashSet<ItemKey>(items.Select(e => ann.Items[e.Key]));
            HashSet<ItemKey> excludedItems = new();
            if (!(opt["dlc"] && ann.KeyItemSilo == AreaSiloType.None))
            {
                // Only hint DLC items if base game key item chains can end up there.
                // Otherwise, may need a way to silo requested hints.
                excludedItems.UnionWith(hintItemKeys.Where(i => game.IsEldenDlcItem(i)));
                hintItemKeys.RemoveWhere(i => game.IsEldenDlcItem(i));
            }
            if (ann.NewItems.Count > 0)
            {
                excludedItems.UnionWith(ann.NewItems.Values.Where(e => e.Enabled).Select(e => e.Key));
            }
            List<ItemKey> missingItems = ann.ItemGroups["keyitems"].Where(i => !hintItemKeys.Contains(i) && !excludedItems.Contains(i)).ToList();
            if (missingItems.Count > 0)
            {
                throw new Exception($"Internal error: missing key items {string.Join(", ", missingItems.Select(i => game.DisplayName(i)))}");
            }
            if (!perm.IncludedItems.TryGetValue(opt["runereq"] ? "erdtree" : "leyndell2_throne", out HashSet<string> erdtree))
            {
                throw new Exception($"Can't add hints, no required items found (internal error?)");
            }
            List<string> requiredItems = erdtree.Where(t => ann.Items.ContainsKey(t)).ToList();
            List<string> requiredAreas = erdtree.Where(t => ann.Areas.ContainsKey(t)).ToList();
            foreach (HintItem item in items.Values)
            {
                if (item.FilterReqs == null)
                {
                    item.FilterReqs = item.Reqs.ToList();
                    item.FilterReqs.RemoveAll(req =>
                    {
                        if (req.AreaCondition != null && !requiredAreas.Contains(req.AreaCondition)) return true;
                        if (req.NotAreaCondition != null && requiredAreas.Contains(req.NotAreaCondition)) return true;
                        if (req.OptionCondition != null && !opt[req.OptionCondition]) return true;
                        if (req.NotOptionCondition != null && opt[req.NotOptionCondition]) return true;
                        // In first pass, filters the checks to only required items
                        if (req.PassCondition == "second") return true;
                        return false;
                    });
                    item.Reqs.RemoveAll(req =>
                    {
                        // In second pass, use full reqs list
                        if (req.PassCondition == "first") return true;
                        return false;
                    });
                }
            }

            Dictionary<string, HintArea> areas = new();
            HashSet<string> unusedAreas = new();
            Dictionary<uint, Entity> bossIds = new();
            Dictionary<string, Entity> bossEvents = new();
            foreach (HintArea area in config.Areas)
            {
                if (string.IsNullOrWhiteSpace(area.Includes)) throw new Exception("Malformed hint marker entry");
                List<string> includes = area.Includes.Split(' ').ToList();
                bool present = false;
                foreach (string include in includes)
                {
                    if (!ann.Areas.TryGetValue(include, out AreaAnnotation areaAnn))
                    {
                        // This is fine for now, as hint configs don't have _stable versions, and unstable versions can add areas.
                        // Full area coverage is checked below too.
                        continue;
                    }
                    // Special condition to avoid missing ItemLocs for bosses by id
                    if (opt["dlc"] || !areaAnn.HasTag("dlc"))
                    {
                        present = true;
                    }
                    else
                    {
                        unusedAreas.Add(include);
                    }
                }
                if (!present)
                {
                    area.Unused = true;
                    continue;
                }
                if (area.Bonfires != null)
                {
                    foreach (string bonfire in phraseRe.Split(area.Bonfires))
                    {
                        if (area.DisplayName == null)
                        {
                            area.DisplayName = bonfire;
                        }
                        if (bonfiresByCats.TryGetValue(bonfire, out List<int> bonfires))
                        {
                            area.BonfireIds.AddRange(bonfires);
                        }
                        else if (bonfiresByNames.TryGetValue(bonfire, out bonfires))
                        {
                            if (bonfires.Count > 1) throw new Exception($"[{area.Includes}]: ambiguous hint bonfire {area.MainBonfire}");
                            area.BonfireIds.AddRange(bonfires);
                        }
                        else if (bonfire.StartsWith("!") && bonfiresByNames.TryGetValue(bonfire.Substring(1), out bonfires))
                        {
                            area.BonfireIds.RemoveAll(x => bonfires.Contains(x));
                        }
                        else throw new Exception($"[{area.Includes}]: unknown hint bonfire {bonfire}");
                    }
                }
                if (area.MainBonfire != null)
                {
                    if (area.DisplayName == null)
                    {
                        area.DisplayName = area.MainBonfire;
                    }
                    // Defined for almost all areas except isolates
                    if (!bonfiresByNames.TryGetValue(area.MainBonfire, out List<int> bonfires))
                    {
                        throw new Exception($"[{area.Includes}]: unknown bonfire [{area.MainBonfire}]");
                    }
                    if (bonfires.Count > 1) throw new Exception($"[{area.Includes}]: ambiguous hint bonfire {area.MainBonfire}");
                    area.MainBonfireId = bonfires[0];
                }
                if (area.Boss != null)
                {
                    if (uint.TryParse(area.Boss, out uint bossId))
                    {
                        bossIds[bossId] = null;
                    }
                    else
                    {
                        bossEvents[area.Boss] = null;
                    }
                }
                if (area.DisplayName == null) throw new Exception($"[{area.Includes}]: no display name");
                if (!revNameIds.ContainsKey(area.DisplayName)) throw new Exception($"[{area.Includes}]: unknown name [{area.DisplayName}]");

                foreach (string include in includes)
                {
                    areas[include] = area;
                }
            }
            foreach (HintArea area in config.Areas)
            {
                if (area.Parent == null || area.Unused) continue;
                if (!areas.TryGetValue(area.Parent, out HintArea parentArea)) throw new Exception($"Parent {area.Parent} not found");
                if (parentArea.Parent != null) throw new Exception($"Parent {area.Parent} is nested");
                area.BonfireIds.AddRange(parentArea.BonfireIds);
            }
            // TODO: DLC filtering for hint areas. !ann.Areas[a].HasTag("dlc")
            List<string> missingAreas = ann.Areas.Keys.Where(a => !areas.ContainsKey(a) && !unusedAreas.Contains(a)).ToList();
            if (missingAreas.Count > 0)
            {
                throw new Exception($"Internal error: missing areas {string.Join(", ", missingAreas)}");
            }

            // Infer some boss locations and flags
            foreach ((LocationScope locScope, SlotAnnotation slotAnn) in ann.Slots)
            {
                if (!slotAnn.HasTag("boss") && !slotAnn.HasTag("altboss")) continue;
                foreach (ItemLocKey key in data.GetBaseItemLocs(locScope))
                {
                    ItemLocation itemLoc = data.GetItemLoc(key);
                    foreach (Location loc in itemLoc.Locs)
                    {
                        foreach (Entity id in loc.Entities)
                        {
                            if (id.EntityID <= 0) continue;
                            if (slotAnn.Event != null && bossEvents.ContainsKey(slotAnn.Event))
                            {
                                bossEvents[slotAnn.Event] = id;
                            }
                            else if (bossIds.ContainsKey(id.EntityID))
                            {
                                bossIds[id.EntityID] = id;
                            }
                        }
                    }
                }
            }
            // One more iteration for filling in boss entities and flags
            foreach (HintArea area in config.Areas)
            {
                if (area.Boss == null || area.Unused) continue;
                Entity id = uint.TryParse(area.Boss, out uint bossId) ? bossIds[bossId] : bossEvents[area.Boss];
                if (id == null) throw new Exception($"[{area.Includes}]: entity {area.Boss} not found");
                area.BossId = id;
                if (area.BossFlag <= 0)
                {
                    if (!data.BossFlags.TryGetValue(id.EntityID, out uint bossFlag))
                    {
                        throw new Exception($"[{area.Includes}]: no boss flag found for {id.EntityID}");
                    }
                    area.BossFlag = bossFlag;
                }
            }

            // Finally, upgrade items. At least just validate they exist.
            Dictionary<string, ItemKey> upgradeItems = new Dictionary<string, ItemKey>();
            foreach (HintUpgradeItem item in config.UpgradeItems)
            {
                if (item.Name != null)
                {
                    ItemKey key = game.ItemForName(item.Name);
                    upgradeItems[item.Name] = key;
                    item.Keys = new List<ItemKey> { key };
                }
                else if (item.Names != null && item.Names.Count > 0)
                {
                    item.Keys = new List<ItemKey>();
                    foreach (string name in item.Names)
                    {
                        ItemKey key = game.ItemForName(name);
                        upgradeItems[name] = key;
                        item.Keys.Add(key);
                    }
                }
            }

            if (perm == null) return;

            // Add all of the markers.
            Dictionary<ItemKey, List<ItemLocKey>> itemSlots = new Dictionary<ItemKey, List<ItemLocKey>>();
            Dictionary<ItemLocKey, string> logOrder = new Dictionary<ItemLocKey, string>(); 
            Dictionary<ItemLocKey, string> slotAreas = new Dictionary<ItemLocKey, string>();
            Dictionary<ItemLocKey, Entity> slotLocations = new Dictionary<ItemLocKey, Entity>();

            foreach (KeyValuePair<ItemLocKey, List<ItemLocKey>> entry in perm.GetMapping(Permutation.RandomSilo.Finite))
            {
                ItemLocKey target = entry.Key;
                foreach (ItemLocKey source in entry.Value)
                {
                    if (!hintItemKeys.Contains(source.Item) && !permResult.SlotEventFlags.ContainsKey(source)) continue;
                    ItemLocation itemLoc = data.GetItemLoc(target);
                    if (!ann.Slots.TryGetValue(itemLoc.LocScope, out SlotAnnotation slotAnn)) continue;
                    if (!ann.Areas.TryGetValue(slotAnn.Area, out AreaAnnotation areaAnn)) continue;
                    AddMulti(itemSlots, source.Item, source);
                    slotAreas[source] = slotAnn.Area;
                    logOrder[source] = perm.GetLogOrder(target);

                    if (areaAnn.Maps == null) continue;
                    List<string> eligibleMaps = areaAnn.Maps.Split(' ').ToList();
                    // Console.WriteLine($"{game.Name(source.Item)} = {entry.Key}");
                    foreach (Entity id in itemLoc.Locs.SelectMany(loc => loc.Entities))
                    {
                        if (!string.IsNullOrEmpty(id.MapName) && eligibleMaps.Contains(id.MapName))
                        {
                            slotLocations[source] = id;
                            break;
                        }
                    }
                }
            }
            foreach (KeyValuePair<ItemKey, List<ItemLocKey>> entry in itemSlots)
            {
                entry.Value.Sort((a, b) => logOrder[a].CompareTo(logOrder[b]));
            }

            // After the main marker flag range, these appear to be unused
            uint startMarkerFlag = 78700;
            uint markerFlag = startMarkerFlag;
            // Map from marker flag to the range of flags it is exclusive with. The range is [start, end)
            Dictionary<uint, (uint, uint)> markerFlagClearRange = new Dictionary<uint, (uint, uint)>();

            int newPlaceBase = 9404000;
            int newEventTalkBase = 89090000;

            Dictionary<string, int> vagueNameIds = new Dictionary<string, int>();
            int getVagueNameId(string text)
            {
                if (!revNameIds.TryGetValue(text, out int oldId))
                {
                    throw new Exception($"Internal error: unknown game location: {text}");
                }
                if (vagueNameIds.TryGetValue(text, out int newId))
                {
                    return newId;
                }
                vagueNameIds[text] = newId = newPlaceBase++;
                game.WriteFMGs = true;
                FMGArg oldName = new FMGArg { Category = FMGCategory.Item, Name = "PlaceName", ID = oldId, BaseText = text };
                messages.SetFMGEntry(game, FMGCategory.Item, "PlaceName", newId, hintLabelArea, oldName);
                return newId;
            }
            Dictionary<ItemType, string> itemFmgName = new Dictionary<ItemType, string>
            {
                [ItemType.Weapon] = "WeaponName",
                [ItemType.Protector] = "ProtectorName",
                [ItemType.Accessory] = "AccessoryName",
                [ItemType.Goods] = "GoodsName",
                [ItemType.Gem] = "GemName",
            };
            int getItemInAreaId(ItemKey item, string text, bool vague)
            {
                if (!revNameIds.TryGetValue(text, out int areaId))
                {
                    throw new Exception($"Internal error: unknown game location: {text}");
                }
                int newId = newPlaceBase++;
                game.WriteFMGs = true;
                FMGArg itemName = new FMGArg { Category = FMGCategory.Item, Name = itemFmgName[item.Type], ID = item.ID, BaseText = game.Name(item) };
                FMGArg areaName = new FMGArg { Category = FMGCategory.Item, Name = "PlaceName", ID = areaId, BaseText = text };
                // Previously used hintItemLabelArea if vague, but it's just way too long
                messages.SetFMGEntry(game, FMGCategory.Item, "PlaceName", newId, hintItemLabel, itemName, areaName);
                return newId;
            }
            Dictionary<ItemKey, int> menuItemIds = new Dictionary<ItemKey, int>();
            int getMenuItemId(ItemKey item)
            {
                if (menuItemIds.TryGetValue(item, out int newId))
                {
                    return newId;
                }
                menuItemIds[item] = newId = newEventTalkBase++;
                game.WriteFMGs = true;
                FMGArg itemName = new FMGArg { Category = FMGCategory.Item, Name = itemFmgName[item.Type], ID = item.ID, BaseText = game.Name(item) };
                messages.SetFMGEntry(game, FMGCategory.Menu, "EventTextForTalk", newId, identity, itemName);
                return newId;
            }

            Dictionary<int, int> bonfireUsageCount = new Dictionary<int, int>();
            Dictionary<(int, string), int> bonfireSlots = new Dictionary<(int, string), int>();
            void placeBonfireMarker(HintArea area, int placeNameId, uint appearFlag, uint disappearFlag, bool ignore, string slotName)
            {
                PARAM.Row row = game.Params["BonfireWarpParam"][area.MainBonfireId];
                List<byte> mapParts = game.GetMapParts(row);
                string mapId = formatMap(mapParts);
                Vector3 mapPos = new Vector3((float)row["posX"].Value, (float)row["posY"].Value, (float)row["posZ"].Value);
                int slot = 1;
                if (slotName != null)
                {
                    // To avoid giving away key item presence location, don't try to usurp the main slot for alternate items.
                    // But reuse it if it's the same slot name.
                    // The minimum slot here is 2.
                    if (bonfireSlots.TryGetValue((area.MainBonfireId, slotName), out int existSlot))
                    {
                        slot = existSlot;
                    }
                    else
                    {
                        if (!bonfireUsageCount.TryGetValue(area.MainBonfireId, out int prevSlot))
                        {
                            prevSlot = 1;
                        }
                        slot = prevSlot + 1;
                        bonfireUsageCount[area.MainBonfireId] = slot;
                        bonfireSlots[(area.MainBonfireId, slotName)] = slot;
                    }
                }
                AddConditionalMark(
                    placeNameId, mapId, mapPos + new Vector3(20, 0, -20 * slot),
                    appearFlag, disappearFlag, ignore);
            }

            bool itemBossFlags = true;
            // Boss markers by area name, with the boss EntityId and boss flag
            // These can probably be shared per DisplayName, but do this to be safer
            foreach (HintArea area in areas.Values)
            {
                if (itemBossFlags) break;
                if (area.BossMarker > 0 || area.BossId?.Position == null || area.BossFlag <= 0) continue;
                string mapName = area.BossId.MapName;
                int vagueNameId = getVagueNameId(area.DisplayName);
                if (area.MainBonfireId > 0 && miniRe.IsMatch(mapName))
                {
                    placeBonfireMarker(area, vagueNameId, markerFlag, area.BossFlag, false, null);
                }
                else
                {
                    AddConditionalMark(
                        vagueNameId, area.BossId.MapName, (Vector3)area.BossId.Position,
                        markerFlag, area.BossFlag, false);
                }
                area.BossMarker = markerFlag++;
            }

            // TODO DLC: Do the config
            bool ignoreMissing = false;

            // Item marker flags by item, with the item EntityId and item get flag
            Dictionary<MarkerKey, uint> itemMarkers = new();
            // Area marker flags by item, with the item's area's bonfire and item get flag
            Dictionary<MarkerKey, uint> itemAreaMarkers = new();
            // Like boss markers but with the item disappear flag
            Dictionary<MarkerKey, uint> itemAreaBossMarkers = new();
            // Place names for later reference in menus
            Dictionary<MarkerKey, int> markerPlaceNameIds = new();

            foreach (KeyValuePair<string, HintItem> entry in items)
            {
                string item = entry.Key;
                MarkerKey markerKey = MarkerKey.FromItem(item);
                ItemKey key = ann.Items[item];
                if (!itemSlots.TryGetValue(key, out List<ItemLocKey> slots)) continue;
                if (!slotAreas.TryGetValue(slots[0], out string place)) continue;
                if (!permResult.ItemEventFlags.TryGetValue(key, out int signedItemFlag)) continue;
                // PermutationWriter (and much of LocationData, except BossFlags) doesn't use unsigned flags currently
                uint itemFlag = (uint)signedItemFlag;
                if (ignoreMissing && !areas.ContainsKey(place)) continue;
                HintArea area = areas[place];
                if (revNameIds.TryGetValue(area.DisplayName, out int placeNameId))
                {
                    markerPlaceNameIds[markerKey] = placeNameId;
                }
                if (area.MainBonfireId > 0)
                {
                    int vagueNameId = getVagueNameId(area.DisplayName);
                    placeBonfireMarker(area, vagueNameId, markerFlag, itemFlag, false, null);
                    itemAreaMarkers[markerKey] = markerFlag++;
                }
                if (itemBossFlags && area.BossId?.Position != null && area.BossFlag > 0)
                {
                    string mapName = area.BossId.MapName;
                    int vagueNameId = getVagueNameId(area.DisplayName);
                    if (area.MainBonfireId > 0 && miniRe.IsMatch(mapName))
                    {
                        placeBonfireMarker(area, vagueNameId, markerFlag, itemFlag, false, null);
                    }
                    else
                    {
                        AddConditionalMark(
                            vagueNameId, area.BossId.MapName, (Vector3)area.BossId.Position,
                            markerFlag, itemFlag, false);
                    }
                    itemAreaBossMarkers[markerKey] = markerFlag++;
                }
                if (slotLocations.TryGetValue(slots[0], out Entity id) && id.Position is Vector3 pos)
                {
                    AddConditionalMark(
                        revNameIds[area.DisplayName], id.MapName, pos,
                        markerFlag, itemFlag, false);
                    itemMarkers[markerKey] = markerFlag++;
                }
            }
            for (uint i = startMarkerFlag; i < markerFlag; i++)
            {
                markerFlagClearRange[i] = (startMarkerFlag, markerFlag);
            }

            // Very similar, but for multiple items in slots
            foreach (KeyValuePair<string, ItemKey> entry in upgradeItems)
            {
                string itemName = entry.Key;
                ItemKey key = entry.Value;
                getMenuItemId(key);
                if (!itemSlots.TryGetValue(key, out List<ItemLocKey> slots)) continue;
                uint slotMarkerFlag = markerFlag;
                foreach (ItemLocKey slot in slots)
                {
                    MarkerKey markerKey = MarkerKey.FromLoc(slot);
                    if (!slotAreas.TryGetValue(slot, out string place)) continue;
                    if (!permResult.SlotEventFlags.TryGetValue(slot, out int signedItemFlag)) continue;
                    uint itemFlag = (uint)signedItemFlag;
                    if (ignoreMissing && !areas.ContainsKey(place)) continue;
                    HintArea area = areas[place];
                    if (revNameIds.TryGetValue(area.DisplayName, out int placeNameId))
                    {
                        markerPlaceNameIds[markerKey] = placeNameId;
                    }
                    if (area.MainBonfireId > 0)
                    {
                        int nameId = getItemInAreaId(key, area.DisplayName, true);
                        placeBonfireMarker(area, nameId, markerFlag, itemFlag, false, itemName);
                        itemAreaMarkers[markerKey] = markerFlag++;
                    }
                    if (slotLocations.TryGetValue(slot, out Entity id) && id.Position is Vector3 pos)
                    {
                        int nameId = getItemInAreaId(key, area.DisplayName, false);
                        AddConditionalMark(
                            nameId, id.MapName, pos,
                            markerFlag, itemFlag, false);
                        itemMarkers[markerKey] = markerFlag++;
                    }
                }
                for (uint i = slotMarkerFlag; i < markerFlag; i++)
                {
                    markerFlagClearRange[i] = (slotMarkerFlag, markerFlag);
                }
            }

            // 23331000 Donate <?evntAcquittalPrice?> runes
            int donateAmtMsg = 23331000;
            // 23331001 Don't donate runes
            int donateNoMsg = 23331001;
            // 23331003 Not enough runes to donate
            int donateLackMsg = 23331003;
            // 23241004 A red mark was made on the map
            int redMarkMsg = 23241004;

            int kaleBaseNewMsg = 28000080;
            int addMsg(Text text)
            {
                int msgId = kaleBaseNewMsg++;
                game.WriteFMGs = true;
                messages.SetFMGEntry(game, FMGCategory.Menu, "EventTextForTalk", msgId, text);
                return msgId;
            }
            Dictionary<int, int> placeNameMarkMsgIds = new();
            int addMarkMsg(int placeNameId)
            {
                if (placeNameId <= 0)
                {
                    return redMarkMsg;
                }
                if (placeNameMarkMsgIds.TryGetValue(placeNameId, out int msgId))
                {
                    return msgId;
                }
                msgId = kaleBaseNewMsg++;
                game.WriteFMGs = true;
                FMGArg name = new FMGArg { Category = FMGCategory.Item, Name = "PlaceName", ID = placeNameId, BaseText = "a location" };
                messages.SetFMGEntry(game, FMGCategory.Menu, "EventTextForTalk", msgId, hintMarkedArea, name);
                placeNameMarkMsgIds[placeNameId] = msgId;
                return msgId;
            }
            int talkListMsg = addMsg(hintPurchase);
            int markNoMsg = addMsg(hintRequirementFailed);
            int markAreaMsg = addMsg(hintMarkArea);
            int markItemMsg = addMsg(hintMarkItem);
            int noItemsMsg = addMsg(hintNoItems);
            int markNoBossMsg = addMsg(hintRequirementFailedBoss);
            int markNoOptionMsg = addMsg(hintRequirementFailedOption);
            int talkListUpgradeMsg = addMsg(hintUpgradePurchase);

            Dictionary<string, List<string>> includedItems = new Dictionary<string, List<string>>();
            HashSet<string> flaggedItems = new HashSet<string>(ann.Items
                .Where(e => permResult.ItemEventFlags.TryGetValue(e.Value, out int flag) && flag > 0)
                .Select(e => e.Key));
            foreach (KeyValuePair<string, HashSet<string>> entry in perm.IncludedItems)
            {
                string item = entry.Key;
                if (items.ContainsKey(item) && flaggedItems.Contains(item))
                {
                    includedItems[item] = entry.Value.Where(t => t != item && items.ContainsKey(t) && flaggedItems.Contains(t)).ToList();
                    // Console.WriteLine($"{(requiredItems.Contains(item) ? "*" : "")}dep {item}: {string.Join(", ", includedItems[item])}");
                }
            }

            int getPriority(string item, int deps)
            {
                // Try to order from broad and early to specific and later
                if (!itemSlots.TryGetValue(ann.Items[item], out List<ItemLocKey> slots)
                    || !slotLocations.TryGetValue(slots[0], out Entity id)
                    || string.IsNullOrEmpty(id.MapName)) return 80 + deps;
                if (miniRe.IsMatch(id.MapName) || id.MapName.StartsWith("m34")) return 60 + deps;
                if (id.MapName.StartsWith("m6")) return 40 + deps;
                return 40 + deps;
            }
            List<string> itemOrder = includedItems.OrderBy(e => getPriority(e.Key, e.Value.Count)).Select(e => e.Key).ToList();
            AST.Expr chainExprs(string op, List<AST.Expr> parts)
            {
                AST.Expr ret = null;
                foreach (AST.Expr part in parts)
                {
                    if (part == null)
                    {
                        continue;
                    }
                    if (ret == null)
                    {
                        ret = part;
                    }
                    else
                    {
                        ret = new AST.BinaryExpr { Op = op, Lhs = ret, Rhs = part };
                    }
                }
                return ret;
            }
            // TODO: Handle multi-items properly, looking at ReqCount
            string itemFromConfigEntry(string item) => ann.Items.ContainsKey(item) ? item : item + "1";
            AST.Expr eventFlag(int flag) => AST.MakeFunction("f15", flag);
            AST.Expr getItemCheck(string item, List<HintReq> reqs, bool alwaysCheckSelf)
            {
                item = itemFromConfigEntry(item);
                int calcFlag(int flag, string dep) => flag > 0 ? flag : permResult.ItemEventFlags[ann.Items[dep == "self" ? item : itemFromConfigEntry(dep)]];
                ItemKey key = ann.Items[item];
                List<AST.Expr> alts = new List<AST.Expr>();
                if (alwaysCheckSelf)
                {
                    alts.Add(eventFlag(calcFlag(0, "self")));
                }
                List<HintReq> checkReqs = reqs.Where(r => r.CheckFlag > 0 || (!alwaysCheckSelf && r.CheckItem != null)).ToList();
                List<HintReq> altReqs = reqs.Where(r => r.AltFlag > 0 || r.AltItem != null).ToList();
                if (checkReqs.Count > 0)
                {
                    List<AST.Expr> checkExprs = checkReqs.Select(r => eventFlag(calcFlag(r.CheckFlag, r.CheckItem))).ToList();
                    alts.Add(chainExprs("&&", checkExprs));
                }
                if (altReqs.Count > 0)
                {
                    List<AST.Expr> altExprs = altReqs.Select(r => eventFlag(calcFlag(r.AltFlag, r.AltItem))).ToList();
                    alts.Add(chainExprs("&&", altExprs));
                }
                return chainExprs("||", alts);
            }
            // Returns check expression and machine args for purchasing the marker variants.
            // The args are (item marker, area marker, boss marker, boss flag, start clear flag, clear flag count, marker msg id)
            (AST.Expr, object[]) checkItemHint(string item, bool onlyRequired)
            {
                ItemKey key = ann.Items[item];
                if (!itemSlots.TryGetValue(key, out List<ItemLocKey> slots))
                {
                    return (null, null);
                }
                // TODO: Can MarkerKey just be ItemLocKey?
                slotAreas.TryGetValue(slots[0], out string area);
                MarkerKey markerKey = MarkerKey.FromItem(item);
                itemMarkers.TryGetValue(markerKey, out uint itemMarker);
                itemAreaMarkers.TryGetValue(markerKey, out uint itemAreaMarker);
                markerPlaceNameIds.TryGetValue(markerKey, out int markId);
                markId = addMarkMsg(markId);
                if (area == null || (itemMarker == 0 && itemAreaMarker == 0))
                {
                    return (null, null);
                }
                HintItem hintItem = items[item];
                HintArea hintArea = areas[area];
                // In the check-all pass, ignore filters for the direct item check (still use them for dependencies)
                List<HintReq> reqs = hintItem.Reqs;
                if (onlyRequired)
                {
                    reqs = hintItem.FilterReqs;
                    if (reqs.Count == 0 || !requiredItems.Contains(item))
                    {
                        return (null, null);
                    }
                }
                // Show hint if NOT (check self OR all other checks OR all alts)) AND all dependency conditions
                // Dependency conditions are (all checks OR all alts)
                // Don't care about bonfires for now
                List<AST.Expr> checks = new List<AST.Expr>();
                AST.Expr mainCheck = getItemCheck(item, reqs, true);
                if (mainCheck == null) throw new Exception($"Assertion error: {item} has no self-check???");
                checks.Add(AST.NegateCond(mainCheck));
                foreach (string dep in includedItems[item])
                {
                    checks.Add(getItemCheck(dep, items[dep].FilterReqs, false));
                }
                // (item marker, area marker, boss marker, boss flag, start clear flag, clear flag count)
                uint mainMarker = itemMarker == 0 ? itemAreaMarker : itemMarker;
                (uint startClearFlag, uint endClearFlag) = markerFlagClearRange[mainMarker];
                if (itemMarker == 0) itemMarker = itemAreaMarker;
                if (itemAreaMarker == 0) itemAreaMarker = itemMarker;
                uint bossMarker = hintArea.BossMarker;
                uint bossFlag = hintArea.BossFlag;
                if (itemAreaBossMarkers.TryGetValue(MarkerKey.FromItem(item), out uint itemBossMarker))
                {
                    bossMarker = itemBossMarker;
                }
                object[] machineArgs = new uint[]
                {
                    itemMarker, itemAreaMarker, bossMarker, bossFlag, startClearFlag, endClearFlag - startClearFlag, (uint)markId,
                }.Select(i => (object)(int)i).ToArray();
                return (chainExprs("&&", checks), machineArgs);
            }

            string kaleTalkId = "t800006000";
            ESD kale = null;
            foreach (KeyValuePair<string, Dictionary<string, ESD>> entry in game.Talk)
            {
                if (entry.Value.TryGetValue(kaleTalkId, out kale))
                {
                    game.WriteESDs.Add(entry.Key);
                    break;
                }
            }
            if (kale == null || !kale.StateGroups.TryGetValue(AST.MachineForIndex(51), out Dictionary<long, ESD.State> sellMachine))
            {
                throw new Exception($"Couldn't locate Kale's ESD for adding hints");
            }

            List<ESD.State> OpenOptionMenu(Dictionary<long, ESD.State> states, ESD.State state, List<int> msgs, ref long optId)
            {
                // c1_20 ClearTalkListData()
                state.EntryCommands.Add(AST.MakeCommand(1, 20));
                // c1_110 MainMenuFlag()
                state.EntryCommands.Add(AST.MakeCommand(1, 110));
                List<AST.Expr> condExprs = new List<AST.Expr>();
                for (int i = 0; i < msgs.Count; i++)
                {
                    // c1_19 AddTalkListData(id, msg, -1)
                    state.EntryCommands.Add(AST.MakeCommand(1, 19, i + 1, msgs[i], -1));
                    // f23 GetTalkListEntryResult()
                    condExprs.Add(new AST.BinaryExpr { Op = "==", Lhs = AST.MakeFunction("f23"), Rhs = AST.MakeVal(i + 1) });
                }
                condExprs.Add(AST.Pass);
                // c1_76 OpenConversationChoicesMenu(0)
                state.EntryCommands.Add(AST.MakeCommand(1, 76, 0));
                // f59 f58 assert CheckSpecificPersonMenuIsOpen(12, 0) == 0 or CheckSpecificPersonGenericDialogIsOpen(0)
                AST.Expr waitExpr = new AST.BinaryExpr
                {
                    Op = "||",
                    Lhs = AST.NegateCond(AST.MakeFunction("f59", 12, 0)),
                    Rhs = AST.MakeFunction("f58", 0),
                };
                (long selectStateId, ESD.State selectState) = AST.AllocateState(states, ref optId);
                state.Conditions.Add(new ESD.Condition(selectStateId, AST.AssembleExpression(waitExpr)));
                return AST.AllocateBranch(states, selectState, condExprs, ref optId);
            }

            void ShowExprDialog(ESD.State state, long nextId, AST.Expr msg)
            {
                // c1_17 OpenGenericDialog
                state.EntryCommands.Add(AST.MakeCommand(1, 17, 7, msg, 1, 0, 1));
                // f58 CheckSpecificPersonGenericDialogIsOpen
                AST.Expr noDialogExpr = new AST.BinaryExpr { Op = "==", Lhs = AST.MakeFunction("f58", 0), Rhs = AST.MakeVal(0) };
                state.Conditions.Add(new ESD.Condition(nextId, AST.AssembleExpression(noDialogExpr)));
            }
            void ShowDialog(ESD.State state, long nextId, int msg) => ShowExprDialog(state, nextId, AST.MakeVal(msg));

            // Just hardcode this one for now
            bool freehints = false;
#if DEBUG
            freehints = opt["freehints"];
#endif
            int reqFlag = freehints ? 6001 : 3063;
            long baseId = 50;
            {
                // Edit Kale's talk list data to add an option. Include an if/else for reaching Altus
                // Try to make this edit future-proof, by basing it on the structure of "About Kale" option in x51.
                // State 2: ClearTalkListData c1_20
                // State 3: AddTalkListData c1_19
                // State 5: GetTalkListEntryResult == 3 condition, go to 8 - f23
                // State 8,25: Call x55, go back to 2
                long kaleLoopId = -1;
                long kaleEntryId = -1;
                long kaleCheckId = -1;
                foreach (KeyValuePair<long, ESD.State> stateEntry in sellMachine)
                {
                    ESD.State state = stateEntry.Value;
                    if (state.EntryCommands.Any(c => c.CommandBank == 1 && c.CommandID == 20)) kaleLoopId = stateEntry.Key;
                    if (state.EntryCommands.Any(c => c.CommandBank == 1 && c.CommandID == 19)) kaleEntryId = stateEntry.Key;
                    foreach (ESD.Condition cond in state.Conditions)
                    {
                        bool found = false;
                        AST.AstVisitor talkListEntryVisitor = AST.AstVisitor.PostAct(expr =>
                        {
                            found |= expr is AST.FunctionCall call && call.Name == "f23";
                        });
                        AST.DisassembleExpression(cond.Evaluator).Visit(talkListEntryVisitor);
                        if (found)
                        {
                            kaleCheckId = stateEntry.Key;
                            break;
                        }
                    }
                }
                if (kaleLoopId == -1 || kaleEntryId == -1 || kaleCheckId == -1)
                {
                    throw new Exception($"Couldn't locate Kale's ESD states for adding hints ({kaleLoopId} {kaleEntryId} {kaleCheckId})");
                }
                void addKaleEntry(int entryId, int entryMsgId, int flag, int machine)
                {
                    // Add talk list entry
                    ESD.CommandCall buyHintEntry = AST.MakeCommand(1, 19, entryId, entryMsgId, -1);
                    sellMachine[kaleEntryId].EntryCommands.Insert(1, buyHintEntry);
                    // Make state with check for Altus and call to 120 (for main one)
                    (long buyHintId, ESD.State buyHintState) = AST.AllocateState(sellMachine, ref baseId);
                    List<AST.Expr> buyHintExprs = new List<AST.Expr> { AST.MakeFunction("f15", flag), AST.Pass };
                    List<ESD.State> buyHintAlts = AST.AllocateBranch(sellMachine, buyHintState, buyHintExprs, ref baseId);
                    AST.CallMachine(buyHintAlts[0], kaleLoopId, machine);
                    // (long buyHintCantId, ESD.State buyHintCantState) = AST.AllocateState(sellMachine, ref baseId);
                    ShowDialog(buyHintAlts[1], kaleLoopId, markNoMsg);
                    // f58 CheckSpecificPersonGenericDialogIsOpen
                    // AST.Expr noDialogExpr = new AST.BinaryExpr { Op = "==", Lhs = AST.MakeFunction("f58", 0), Rhs = AST.MakeVal(0) };
                    // buyHintCantState.Conditions.Add(new ESD.Condition(kaleLoopId, AST.AssembleExpression(noDialogExpr)));
                    // Add talk condition for state
                    AST.Expr buyHintCond = new AST.BinaryExpr { Op = "==", Lhs = AST.MakeFunction("f23"), Rhs = AST.MakeVal(entryId) };
                    sellMachine[kaleCheckId].Conditions.Insert(0, new ESD.Condition(buyHintId, AST.AssembleExpression(buyHintCond)));
                }
                // In reverse order, as it's inserted at index 1
                addKaleEntry(51, talkListUpgradeMsg, 6001, 130);
                addKaleEntry(50, talkListMsg, reqFlag, 120);
            }

            (Dictionary<long, ESD.State>, ESD.State) AddMachine(int id)
            {
                baseId = 0;
                Dictionary<long, ESD.State> machine = new Dictionary<long, ESD.State>();
                kale.StateGroups[AST.MachineForIndex(id)] = machine;
                ESD.State startState = machine[0] = new ESD.State();
                return (machine, startState);
            }

            // Make a singleton machine which iterates through all items until it finds one it can hint
            {
                (Dictionary<long, ESD.State> checkMachine, ESD.State checkStartState) = AddMachine(120);
                (long checkReturnId, ESD.State checkReturnState) = AST.AllocateState(checkMachine, ref baseId);
                AST.CallReturn(checkReturnState, 0);
                List<AST.Expr> condExprs = new List<AST.Expr>();
                List<object[]> machineArgs = new List<object[]>();
                foreach (bool onlyRequired in new[] { true, false })
                {
                    foreach (string item in itemOrder)
                    {
                        (AST.Expr condExpr, object[] machineArg) = checkItemHint(item, onlyRequired);
                        if (condExpr != null)
                        {
                            condExprs.Add(condExpr);
                            machineArgs.Add(machineArg);
                        }
                    }
                }
                condExprs.Add(AST.Pass);
                List<ESD.State> states = AST.AllocateBranch(checkMachine, checkStartState, condExprs, ref baseId);
                for (int i = 0; i < states.Count; i++)
                {
                    if (i < machineArgs.Count)
                    {
                        AST.CallMachine(states[i], checkReturnId, 121, machineArgs[i]);
                    }
                    else
                    {
                        ShowDialog(states[i], checkReturnId, noItemsMsg);
                    }
                }
            }

            // Same but for upgrade hints
            // This has an extra level of nesting to show the menu
            {
                (Dictionary<long, ESD.State> checkMachine, ESD.State checkStartState) = AddMachine(130);
                (long checkReturnId, ESD.State checkReturnState) = AST.AllocateState(checkMachine, ref baseId);
                AST.CallReturn(checkReturnState, 0);
                ESD.State nextCheckState = checkStartState;
                // Modified version of OpenOptionMenu
                // There's also ClearTalkActionState, can probably be ignored? Also try without c1_110 for now, it's already been used.
                // c1_20 ClearTalkListData()
                nextCheckState.EntryCommands.Add(AST.MakeCommand(1, 20));
                // c1_110 MainMenuFlag()
                // nextCheckState.EntryCommands.Add(AST.MakeCommand(1, 110));

                // Every item has several talk list entries with (expr, branch id), and each branch has a set of items.
                // AddTalkListDataIf could also be used, but the conditions make it simpler to nest it exclusively.
                List<object[]> checkMachineArgs = new List<object[]>();
                List<AST.Expr> talkListConds = new List<AST.Expr>();
                // List<List<(SlotKey, int)>> branchSlots = new List<List<(SlotKey, int)>>();
                foreach (HintUpgradeItem upgrade in config.UpgradeItems)
                {
                    if (upgrade.Keys == null) continue;
                    List<(ItemLocKey, int)> keys = upgrade.Keys
                        .SelectMany(key => itemSlots.TryGetValue(key, out List<ItemLocKey> keys) ? keys : new List<ItemLocKey>())
                        .Where(slot => itemMarkers.ContainsKey(MarkerKey.FromLoc(slot)) || itemAreaMarkers.ContainsKey(MarkerKey.FromLoc(slot)))
                        .Select(slot => (slot, permResult.SlotEventFlags.TryGetValue(slot, out int itemFlag) ? itemFlag : 0))
                        .Where(e => e.Item2 > 0)
                        .ToList();
                    if (keys.Count == 0) continue;

                    // If all the items are the same, could use AddTalkListDataIf, but again handle all cases the same.
                    List<AST.Expr> itemGetConds = new List<AST.Expr>();
                    List<ESD.CommandCall> talkListCmds = new List<ESD.CommandCall>();
                    foreach ((ItemLocKey key, int itemFlag) in keys)
                    {
                        ItemKey item = key.Item;
                        int msgId = getMenuItemId(item);
                        itemGetConds.Add(AST.NegateCond(eventFlag(itemFlag)));
                        int talkListId = checkMachineArgs.Count + 1;
                        // f23 GetTalkListEntryResult()
                        talkListConds.Add(new AST.BinaryExpr { Op = "==", Lhs = AST.MakeFunction("f23"), Rhs = AST.MakeVal(talkListId) });
                        // c1_19 AddTalkListData(id, msg, -1)
                        talkListCmds.Add(AST.MakeCommand(1, 19, talkListId, msgId, -1));
                        // When the talk list entry is selected
                        // TODO: Now that MarkerKey has been added, there's duplication with regular items
                        // (item marker, area marker, boss marker, boss flag, start clear flag, clear flag count, marker msg id)
                        MarkerKey markerKey = MarkerKey.FromLoc(key);
                        itemMarkers.TryGetValue(markerKey, out uint itemMarker);
                        itemAreaMarkers.TryGetValue(markerKey, out uint itemAreaMarker);
                        markerPlaceNameIds.TryGetValue(markerKey, out int markId);
                        markId = addMarkMsg(markId);
                        uint mainMarker = itemMarker == 0 ? itemAreaMarker : itemMarker;
                        (uint startClearFlag, uint endClearFlag) = markerFlagClearRange[mainMarker];
                        if (itemMarker == 0) itemMarker = itemAreaMarker;
                        if (itemAreaMarker == 0) itemAreaMarker = itemMarker;
                        object[] machineArgs = new uint[]
                        {
                            itemMarker, itemAreaMarker, 0, 0, startClearFlag, endClearFlag - startClearFlag, (uint)markId,
                        }.Select(i => (object)(int)i).ToArray();
                        checkMachineArgs.Add(machineArgs);
                    }
                    itemGetConds.Add(AST.Pass);
                    // Add talk list entries
                    List<ESD.State> slotAlts = AST.AllocateBranch(checkMachine, nextCheckState, itemGetConds, ref baseId);
                    (long continueId, ESD.State continueState) = AST.AllocateState(checkMachine, ref baseId);
                    for (int i = 0; i < slotAlts.Count; i++)
                    {
                        ESD.State slotAlt = slotAlts[i];
                        if (i < talkListCmds.Count)
                        {
                            slotAlt.EntryCommands.Add(talkListCmds[i]);
                        }
                        AST.CallState(slotAlt, continueId);
                    }
                    nextCheckState = continueState;
                }
                talkListConds.Add(AST.Pass);

                // Return to talk list entries and connect everything together
                // c1_10 ShowShopMessage(1)
                nextCheckState.EntryCommands.Add(AST.MakeCommand(1, 10, 1));
                // assert not (CheckSpecificPersonMenuIsOpen(1, 0) == 1 and not CheckSpecificPersonGenericDialogIsOpen(0)) ->
                // f59 f58 assert CheckSpecificPersonMenuIsOpen(1, 0) == 0 or CheckSpecificPersonGenericDialogIsOpen(0)
                AST.Expr waitExpr = new AST.BinaryExpr
                {
                    Op = "||",
                    Lhs = AST.NegateCond(AST.MakeFunction("f59", 1, 0)),
                    Rhs = AST.MakeFunction("f58", 0),
                };
                (long selectStateId, ESD.State selectState) = AST.AllocateState(checkMachine, ref baseId);
                nextCheckState.Conditions.Add(new ESD.Condition(selectStateId, AST.AssembleExpression(waitExpr)));
                List<ESD.State> checkAlts = AST.AllocateBranch(checkMachine, selectState, talkListConds, ref baseId);
                for (int i = 0; i < checkAlts.Count; i++)
                {
                    ESD.State checkAlt = checkAlts[i];
                    if (i < checkMachineArgs.Count)
                    {
                        AST.CallMachine(checkAlt, checkReturnId, 121, checkMachineArgs[i]);
                    }
                    else
                    {
                        AST.CallState(checkAlt, checkReturnId);
                    }
                }
            }

            // Make a machine that offers a hint for an item location (item marker, area marker, boss marker, boss flag, start clear flag, clear flag count, mark msg id)
            // More boring (but reliable) procedural ESD writing
            {
                /*
                if no boss or boss defeated:
                    give choice of area (cheap) or item marker (expensive)
                else:
                    mark boss (cheap)
                */
                (Dictionary<long, ESD.State> markMachine, ESD.State markStartState) = AddMachine(121);
                AST.Expr itemMarkerArg = AST.MakeArg(0);
                AST.Expr areaMarkerArg = AST.MakeArg(1);
                AST.Expr bossMarkerArg = AST.MakeArg(2);
                AST.Expr bossFlagArg = AST.MakeArg(3);
                AST.Expr startClearFlagArg = AST.MakeArg(4);
                AST.Expr flagCountArg = AST.MakeArg(5);
                AST.Expr msgArg = AST.MakeArg(6);
                (long markReturnId, ESD.State markReturnState) = AST.AllocateState(markMachine, ref baseId);
                AST.CallReturn(markReturnState, 0);
                int cheap = freehints ? 2 : 200;
                int expensive = freehints ? 5 : 500;
                if (opt["markitems"])
                {
                    AST.Expr bossDefeatedExpr = new AST.BinaryExpr
                    {
                        Op = "||",
                        Lhs = new AST.BinaryExpr { Op = "==", Lhs = bossMarkerArg, Rhs = AST.MakeVal(0) },
                        Rhs = AST.MakeFunction("f15", bossFlagArg),
                    };
                    List<ESD.State> markAlts = AST.AllocateBranch(
                        markMachine, markStartState, new List<AST.Expr> { bossDefeatedExpr, AST.Pass }, ref baseId);
                    // Call them
                    // Choose between item and area
                    List<ESD.State> itemAlts = OpenOptionMenu(
                        markMachine, markAlts[0], new List<int> { markAreaMsg, markItemMsg, donateNoMsg }, ref baseId);
                    AST.CallMachine(itemAlts[0], markReturnId, 122, areaMarkerArg, cheap, startClearFlagArg, flagCountArg, msgArg);
                    AST.CallMachine(itemAlts[1], markReturnId, 122, itemMarkerArg, expensive, startClearFlagArg, flagCountArg, msgArg);
                    AST.CallState(itemAlts[2], markReturnId);
                    AST.CallState(itemAlts[3], markReturnId);
                    // Show boss location
                    // Except for now, for UI simplicity, just show it as a limited option.
                    List<ESD.State> bossAlts = OpenOptionMenu(
                        markMachine, markAlts[1], new List<int> { markAreaMsg, markItemMsg, donateNoMsg }, ref baseId);
                    AST.CallMachine(bossAlts[0], markReturnId, 122, bossMarkerArg, cheap, startClearFlagArg, flagCountArg, msgArg);
                    ShowDialog(bossAlts[1], markReturnId, markNoBossMsg);
                    AST.CallState(bossAlts[2], markReturnId);
                    AST.CallState(bossAlts[3], markReturnId);
                }
                else
                {
                    List<ESD.State> areaAlts = OpenOptionMenu(
                        markMachine, markStartState, new List<int> { markAreaMsg, markItemMsg, donateNoMsg }, ref baseId);
                    AST.CallMachine(areaAlts[0], markReturnId, 122, areaMarkerArg, cheap, startClearFlagArg, flagCountArg, msgArg);
                    ShowDialog(areaAlts[1], markReturnId, markNoOptionMsg);
                    AST.CallState(areaAlts[2], markReturnId);
                    AST.CallState(areaAlts[3], markReturnId);
                }
            }

            // Finally, a machine to pay some amount of runes for a marker (marker flag, rune amount multiplier, start clear flag, clear flag count, mark msg id)
            // Basically ripped off from Thops, but with significantly more math
            {
                (Dictionary<long, ESD.State> payMachine, ESD.State payStartState) = AddMachine(122);
                AST.Expr markerFlagArg = AST.MakeArg(0);
                AST.Expr costMultArg = AST.MakeArg(1);
                AST.Expr startClearFlagArg = AST.MakeArg(2);
                AST.Expr flagCountArg = AST.MakeArg(3);
                AST.Expr markMsgIdArg = AST.MakeArg(4);
                (long payReturnId, ESD.State payReturnState) = AST.AllocateState(payMachine, ref baseId);
                AST.CallReturn(payReturnState, 0);
                (long payPromptId, ESD.State payPromptState) = AST.AllocateState(payMachine, ref baseId);
                // c1_100 SetWorkValue(id, value)
                payStartState.EntryCommands.Add(AST.MakeCommand(1, 100, 1, 0));
                // f104 GetPlayerStats(33 = SoulLvl)
                AST.Expr soulLevel = AST.MakeFunction("f104", 33);
                int minimumLevel = 50;
                AST.Expr soulLevelMin = new AST.BinaryExpr { Op = "#<", Lhs = soulLevel, Rhs = AST.MakeVal(minimumLevel) };
                // 200, 500 mult
                List<ESD.State> payCostAlts = AST.AllocateBranch(
                    payMachine, payStartState, new List<AST.Expr> { soulLevelMin, AST.Pass }, ref baseId);
                // c1_100 SetWorkValue(id, value)
                payCostAlts[0].EntryCommands.Add(AST.MakeCommand(1, 100, 0, minimumLevel));
                payCostAlts[1].EntryCommands.Add(AST.MakeCommand(1, 100, 0, soulLevel));
                AST.CallState(payCostAlts[0], payPromptId);
                AST.CallState(payCostAlts[1], payPromptId);
                // f100 GetWorkValue(id)
                AST.Expr costExpr = new AST.BinaryExpr { Op = "*", Lhs = AST.MakeFunction("f100", 0), Rhs = costMultArg };
                // c1_102 SetMessageTagValue(0, costExpr)
                payPromptState.EntryCommands.Add(AST.MakeCommand(1, 102, 0, costExpr));
                // action:23331000:"Donate <?evntAcquittalPrice?> runes"
                // action:23331001:"Don't donate runes"
                List<ESD.State> menuAlts = OpenOptionMenu(payMachine, payPromptState, new List<int> { donateAmtMsg, donateNoMsg }, ref baseId);
                // f45 ComparePlayerStat(8, 4, amount)
                AST.Expr enoughMoney = AST.MakeFunction("f45", 8, 4, costExpr);
                List<ESD.State> payAlts = AST.AllocateBranch(payMachine, menuAlts[0], new List<AST.Expr> { enoughMoney, AST.Pass }, ref baseId);
                // c1_33 SetEventFlagRange... this does not seem to work. Oh well.
                (long loopStateId, ESD.State loopState) = AST.AllocateState(payMachine, ref baseId);
                AST.CallState(payAlts[0], loopStateId);
                ShowDialog(payAlts[1], payReturnId, donateLackMsg);
                AST.Expr inRange = new AST.BinaryExpr { Op = "#<", Lhs = AST.MakeFunction("f100", 1), Rhs = flagCountArg };
                List<ESD.State> flagCountAlts = AST.AllocateBranch(payMachine, loopState, new List<AST.Expr> { inRange, AST.Pass }, ref baseId);
                // c1_11 SetEventFlag
                AST.Expr clearFlagExpr = new AST.BinaryExpr { Op = "+", Lhs = AST.MakeFunction("f100", 1), Rhs = startClearFlagArg };
                flagCountAlts[0].EntryCommands.Add(AST.MakeCommand(1, 11, clearFlagExpr, 0));
                // c1_100 SetWorkValue(id, value)
                AST.Expr incrementExpr = new AST.BinaryExpr { Op = "+", Lhs = AST.MakeFunction("f100", 1), Rhs = AST.MakeVal(1) };
                flagCountAlts[0].EntryCommands.Add(AST.MakeCommand(1, 100, 1, incrementExpr));
                AST.CallState(flagCountAlts[0], loopStateId);
                // c1_47 ChangePlayerStat(8, 1, amount)
                flagCountAlts[1].EntryCommands.Add(AST.MakeCommand(1, 47, 8, 1, costExpr));
                // c1_11 SetEventFlag
                flagCountAlts[1].EntryCommands.Add(AST.MakeCommand(1, 11, markerFlagArg, 1));
                ShowExprDialog(flagCountAlts[1], payReturnId, markMsgIdArg);
                AST.CallState(menuAlts[1], payReturnId);
                AST.CallState(menuAlts[2], payReturnId);
            }

            /*
            use a topological sort of items, so that a hint for any will imply all of the previous are held.

            the first pass, only do required items.
            the second pass, do all other items and assume all checkflag conditions apply.

            foreach item in key items:
                if item not acquired and all prerequisite items are met (or excluded, if they're technically optional):
                    if no boss or boss defeated:
                        give choice of area (cheap) or item marker (expensive)
                    else:
                        mark boss (cheap)

            possible marking strategy:
                go through every single location in the area which is eligible with the current settings and mark the first one
            possible item exploration pass:
                foreach item in key items:
                    if item acquired and all post-item area prerequisites met and no bonfires in post-item area (if any defined):
                        suggest area
            */

            if (allMarkerFlags.Count > 0)
            {
                string kaleMap = "m60_42_36_00";
                EMEVD emevd = game.Emevds[kaleMap];
                game.WriteEmevds.Add(kaleMap);
                foreach (KeyValuePair<int, uint> entry in allMarkerFlags)
                {
                    // Just in case someone isn't unlocking all maps... 
                    // InitializeCommonEvent(0, 90005775, <marker>, <flag>, <distance>)
                    emevd.Events[0].Instructions.Add(new EMEVD.Instruction(2000, 6, new List<object> { 0, 90005775, entry.Key, entry.Value, -1f }));
                }
            }
        }

        internal void DumpMinidungeonMarkers()
        {
            List<HintArea> areas = new List<HintArea>();
            Dictionary<string, SortedSet<uint>> mapBosses = new();
            foreach (KeyValuePair<LocationScope, List<ItemLocKey>> entry in data.Locations)
            {
                if (!ann.Slots.TryGetValue(entry.Key, out SlotAnnotation slotAnn)) continue;
                if (slotAnn.HasTag("altboss") && slotAnn.HasTag("minidungeon"))
                {
                    foreach (ItemLocKey key in entry.Value)
                    {
                        ItemLocation itemLoc = data.GetItemLoc(key);
                        foreach (Location loc in itemLoc.Locs)
                        {
                            foreach (Entity id in loc.Entities)
                            {
                                if (id.Type == "event enemy" && id.EntityID > 0)
                                {
                                    AddMulti(mapBosses, id.MapName, id.EntityID);
                                }
                            }
                        }
                    }
                }
            }
            foreach (AreaAnnotation annArea in ann.Areas.Values)
            {
                if (annArea.Tags == null || !annArea.Tags.Contains("minidungeon")) continue;
                string area = annArea.Name;
                string req = area == "snowfield_hiddenpath" ? "snowfield" : annArea.Req.Split(' ')[0];
                string bonfire = annArea.Text.Split('-').Last().Trim();
                HintArea mark = new HintArea
                {
                    Includes = annArea.Name,
                    MainBonfire = bonfire,
                    Parent = req,
                    Boss = mapBosses.TryGetValue(annArea.Maps, out SortedSet<uint> ids) ? string.Join(" ", ids) : "?????",
                };
                areas.Add(mark);
            }
            Console.WriteLine(GameData.Serializer.Serialize(areas));
        }

        // Use Melina's red mark as a basis
        private PARAM.Row rold;
        private int rowStart = 85606000;
        private Dictionary<int, uint> allMarkerFlags = new();
        private void AddConditionalMark(int placeNameId, string mapId, Vector3 pos, uint appearFlag, uint disappearFlag, bool ignoreFlags = false, int iconId = -1, List<int> otherPlaceNameIds = null)
        {
            rold ??= game.Params["WorldMapPointParam"][85495300];
            PARAM.Row row = game.AddRow("WorldMapPointParam", rowStart++);
            GameEditor.CopyRow(rold, row);
            // eventFlagId=11109687, iconId=87, dispMask00=1,
            // textId3=placename, textEnableFlagId3=11109687, textDisableFlagId3=62528
            bool ignoreDisappear = false;
            if (ignoreFlags)
            {
                appearFlag = 6001u;
                if (ignoreDisappear)
                {
                    disappearFlag = 0u;
                }
            }
            row["eventFlagId"].Value = appearFlag;
            row["textId3"].Value = placeNameId;
            row["textEnableFlagId3"].Value = appearFlag;
            row["textDisableFlagId3"].Value = disappearFlag;
            if (otherPlaceNameIds != null)
            {
                for (int i = 0; i < otherPlaceNameIds.Count; i++)
                {
                    int slot = 4 + i;
                    if (slot > 8) break;
                    row[$"textId{slot}"].Value = otherPlaceNameIds[i];
                    row[$"textEnableFlagId{slot}"].Value = appearFlag;
                    row[$"textDisableFlagId{slot}"].Value = disappearFlag;
                }
            }
            if (appearFlag != 6001)
            {
                allMarkerFlags[row.ID] = appearFlag;
            }
            // Aboveground, underground
            bool dlc = game.IsEldenDlcMap(mapId);
            bool underground = mapId.StartsWith("m12");
            row["dispMask00"].Value = (byte)(!dlc && !underground ? 1 : 0);
            row["dispMask01"].Value = (byte)(!dlc && underground ? 1 : 0);
            row["dispMask02"].Value = (byte)(dlc ? 1 : 0);
            if (iconId > 0)
            {
                row["iconId"].Value = (ushort)iconId;
            }
            List<byte> mapParts = parseMap(mapId);
            row["areaNo"].Value = mapParts[0];
            row["gridXNo"].Value = mapParts[1];
            row["gridZNo"].Value = mapParts[2];
            row["posX"].Value = pos.X;
            row["posY"].Value = pos.Y;
            row["posZ"].Value = pos.Z;
        }

        private record CheckLocation(string Area, int IconId, bool Shop, uint Flag, string Desc, List<string> DescTags);

        public void AddCheckMarks(PermutationWriter.Result permResult)
        {
            // Utilities
            int newPlaceBase = 9504000;
            int getPlaceNameId(string text)
            {
                int newId = newPlaceBase++;
                messages.SetFMGEntry(game, FMGCategory.Item, "PlaceName", newId, IdentityMessage, text);
                return newId;
            }
            int getListPlaceNameId(List<Text> texts)
            {
                int newId = newPlaceBase++;
                foreach ((string lang, FMGDictionary fmgs) in game.AllItemFMGs)
                {
                    // Shoddy localization, maybe also contain bad sorting. It is plural rather than singular
                    fmgs["PlaceName"][newId] = "Location group: " + string.Join(", ", texts.Select(t => messages.Get(lang, t)).OrderBy(x => x));
                }
                return newId;
            }
            uint markFlagBase = 1032490000;
            uint markFlagMax = 1032492000;
            int markEventBase = 1932490000;
            Dictionary<uint, List<uint>> customMerchantFlags = new()
            {
                // Gostoc: bell bearing, talk after dark room, talk after Godrick
                [10000700] = new() { 400051, 10009353, 10009399 },
                // Patches: bell bearing, boss flag set on kill or spare
                [31000703] = new() { 400189, 31000800 },
            };
            uint getProximityFlag(Entity entity)
            {
                // Shops: Bernahl, Patches, Pidia, Moore, Ymir, spell shops, etc
                // This does not work for entities with multiple ids like Mistwood merchant, but those are handled with gift flags
                // The flags are also not stable at all across runs, but should require changing fundamental settings to change
                string map = game.GetEventMap(entity.MapName, entity.Name);
                uint flag = markFlagBase++;
                if (flag >= markFlagMax) throw new Exception("Ran out of flags for hint markers for important locations");
                List<string> commands = new()
                {
                    $"EndIfEventFlag(EventEndType.End, ON, TargetEventFlagType.EventFlag, {flag})",
                };
                if (customMerchantFlags.TryGetValue(entity.EntityID, out List<uint> accessFlags))
                {
                    foreach (uint accessFlag in accessFlags)
                    {
                        commands.Add($"IfEventFlag(OR_01, ON, TargetEventFlagType.EventFlag, {accessFlag})");
                    }
                    commands.Add("IfConditionGroup(MAIN, PASS, OR_01)");
                }
                else
                {
                    // Non-standard action button for Iji. There is also 1034490711 but radius check still works
                    float radius = entity.EntityID == 1034490700 ? 6 : 2.5f;
                    commands.Add($"IfEntityInoutsideRadiusOfEntity(MAIN, InsideOutsideState.Inside, 10000, {entity.EntityID}, {radius.ToString(CultureInfo.InvariantCulture)}, 1)");
                }
                commands.Add($"SetEventFlag(TargetEventFlagType.EventFlag, {flag}, ON)");
                events.AddSimpleEvent(game.Emevds[map], markEventBase++, commands);
                return flag;
            }
            SortedDictionary<Entity, List<CheckLocation>> priorityByEntity = new();
            void addLocationHint(LocationScope locScope, string locDesc, List<string> descTags = null)
            {
                Entity entity = GetLocationEntity(locScope);
                if (entity == null)
                {
                    Warn($"No entity found for priority location {locScope} - {locDesc}");
                    return;
                }
                if (entity.MapName == "m11_10_00_00") return;
                SlotAnnotation slotAnn = ann.Slots[locScope];
                AreaAnnotation areaAnn = ann.Areas[slotAnn.Area];
                bool shop = locScope.OnlyShops;
                int iconId = 280;
                if (slotAnn.HasTag("scarab"))
                {
                    iconId = 284;
                }
                else if (slotAnn.HasTag("chest"))
                {
                    iconId = 281;
                }
                else if (slotAnn.HasTag("boss") || slotAnn.HasTag("altboss") || slotAnn.HasTag("enemy"))
                {
                    iconId = 282;
                }
                else if (shop)
                {
                    iconId = 283;
                }
                uint flag = 0;
                if (shop)
                {
                    if (permResult.MerchantGiftFlags.TryGetValue(entity.NameID, out int giftFlag))
                    {
                        flag = (uint)giftFlag;
                    }
                    else if (entity.EntityID <= 0)
                    {
                        Warn($"No entity id for shop at {locScope} - {locDesc}");
                        return;
                    }
                }
                else if (locScope.Type == ScopeType.Event)
                {
                    int locFlag = locScope.UniqueID;
                    if (permResult.RewrittenFlags.TryGetValue(locFlag, out int newFlag))
                    {
                        locFlag = newFlag;
                    }
                    flag = (uint)locFlag;
                }
                else
                {
                    Warn($"No flag to add marker for priority location {locScope} - {locDesc}");
                    return;
                }
                AddMulti(priorityByEntity, entity, new CheckLocation(areaAnn.Text, iconId, shop, flag, locDesc, descTags));
            }
            if (externalPreset == null)
            {
                if (ann.KeyTags.Count == 0) return;
                // Hardcoding for how gaol keys are handled
                List<ItemKey> excludeNorandomChecks = new() { new ItemKey(ItemType.Goods, 2008005), new ItemKey(ItemType.Goods, 2008006) };
                // Similar filter as GetUniqueCounts
                foreach ((LocationScope locScope, List<ItemLocKey> locKeys) in data.Locations)
                {
                    if (!ann.Slots.TryGetValue(locScope, out SlotAnnotation slotAnn) || locScope.Type == ScopeType.Model || locScope.UniqueID <= 0)
                    {
                        continue;
                    }
                    if (slotAnn.HasAnyTags(ann.NoKeyTags) || !slotAnn.HasAnyTags(ann.KeyTags)) continue;
                    ItemLocKey excludeLoc = locKeys.Find(k => excludeNorandomChecks.Contains(k.Item));
                    if (excludeLoc != null && ann.NorandomItems.Contains(excludeLoc.Item)) continue;
                    string desc = slotAnn.Text.Contains("aaaa") ? null : slotAnn.Text;
                    List<string> knownTags = slotAnn.TagList.Intersect(ann.KeyTags).Intersect(ItemPreset.RequirableTags).ToList();
                    addLocationHint(locScope, desc, knownTags);
                }
            }
            else
            {
                Regex apDescRe = new Regex(@"^([^:]*): (.*?) - (.*)");
                string deitem(string desc)
                {
                    Match match = apDescRe.Match(desc);
                    if (!match.Success)
                    {
                        Warn($"Unrecognized AP item description: {desc}");
                    }
                    string area = match.Groups[1].Value;
                    string item = match.Groups[2].Value;
                    string text = match.Groups[3].Value;
                    string prefix = "";
                    // Hardcode for some hard-to-read locations, TODO standardize those locations
                    if (item != null && item.StartsWith("Map:") && !text.Contains("map"))
                    {
                        prefix = "map pillar ";
                    }
                    return $"{area}: {prefix}{text}";
                }
                foreach ((long id, LocalLocation loc) in externalPreset.LocalLocations)
                {
                    if (loc.Key == null) continue;
                    if (!loc.Priority) continue;
                    LocationScope locScope = loc.Key.Scope;
                    addLocationHint(locScope, deitem(loc.Desc));
                }
            }
            if (priorityByEntity.Count == 0)
            {
                return;
            }
            // Make markers for all of them
            foreach ((Entity entity, List<CheckLocation> locs) in priorityByEntity)
            {
#if DEBUG
                if (locs.Select(l => $"{l.Desc} {l.Area} {l.IconId} {l.Shop}").Distinct().Count() > 1)
                {
                    // TODO: Correct these
                    Console.WriteLine($"Ambiguous marker entity: {game.EntityName(entity, mapName: true)}");
                    foreach (CheckLocation dloc in locs) Console.WriteLine($"- {dloc}");
                }
#endif
                CheckLocation loc = locs.Last();
                string desc = loc.Desc;
                List<int> locNameIds = null;
                if (loc.Desc != null)
                {
                    // TODO: Auto line break, to 3+ lines? This cuts off many descriptions, especially non-AP ones.
                    locNameIds = SplitMarkerLines(loc.Desc).Select(getPlaceNameId).ToList();
                }
                else if (loc.DescTags != null)
                {
                    List<Text> descMsgs = loc.DescTags.Select(t => ItemPreset.LocationGroupNames.GetValueOrDefault(t)).Where(t => t != null).ToList();
                    if (descMsgs.Count > 0)
                    {
                        // This could also be one per line. Not very common in any case
                        locNameIds = new() { getListPlaceNameId(descMsgs) };
                    }
                }
                int areaNameId = getPlaceNameId(loc.Area);
                uint checkFlag = loc.Flag;
                if (checkFlag == 0 && loc.Shop && entity.EntityID > 0)
                {
                    checkFlag = getProximityFlag(entity);
                }
                if (checkFlag == 0)
                {
                    Warn($"No item acquisition flag found for marker {entity} - {loc.Desc}");
                }
                AddConditionalMark(areaNameId, entity.MapName, (Vector3)entity.Position, 6001, checkFlag, iconId: loc.IconId, otherPlaceNameIds: locNameIds);
            }
            game.Params["WorldMapPointParam"].Rows = game.Params["WorldMapPointParam"].Rows.OrderBy(r => r.ID / 1000 == 85606 ? 0 : 1).ToList();
        }

        private Entity GetLocationEntity(LocationScope locScope)
        {
            // Pile of heuristics for finding map locations. This can be standardized or baked in if needed.
            if (!ann.Slots.TryGetValue(locScope, out SlotAnnotation slotAnn)
                || !ann.Areas.TryGetValue(slotAnn.Area, out AreaAnnotation areaAnn)
                || !data.Locations.TryGetValue(locScope, out List<ItemLocKey> locKeys))
            {
                return null;
            }
            if (areaAnn.Maps == null)
            {
                Warn($"No maps for {slotAnn.Key} {slotAnn.Area}");
                return null;
            }
            List<string> eligibleMaps = areaAnn.Maps.Split(' ').ToList();
            List<Entity> allEntities = locKeys.Select(data.GetItemLoc)
                .SelectMany(itemLoc => itemLoc.Locs)
                .SelectMany(loc => loc.Entities)
                .Where(e => e.Type != null && (e.Type.Contains("asset") || e.Type.Contains("enemy")))
                .Distinct().ToList();
            List<Entity> mapEntities = allEntities.Where(id => eligibleMaps.Contains(id.MapName)).ToList();
            Entity uniqueEntity = null;
            // Default to unique entity
            if (mapEntities.Count == 1)
            {
                uniqueEntity = mapEntities[0];
            }
            else if (mapEntities.Count == 0 && allEntities.Count == 1)
            {
                uniqueEntity = allEntities[0];
            }
            if (slotAnn.Location != null)
            {
                if (uint.TryParse(slotAnn.Location, out uint locId))
                {
                    uniqueEntity = mapEntities.Find(id => id.EntityID == locId);
                }
                else
                {
                    string[] parts = slotAnn.Location.Split(' ');
                    string mapName = parts[0];
                    string partName = parts[1];
                    uniqueEntity = mapEntities.Find(id => id.MapName == mapName && id.Name == partName);
                    if (uniqueEntity == null)
                    {
                        // Entity id is new locations only currently
                        MSBE.Part part = uint.TryParse(partName, out locId)
                            ? game.EldenMaps[mapName].Parts.GetEntries().Find(e => e.EntityID == locId)
                            : game.EldenMaps[mapName].Parts.GetEntries().Find(e => e.Name == partName);
                        if (part != null)
                        {
                            uniqueEntity = new Entity(mapName, part.Name, part.EntityID, Type: part.GetType().Name.ToLowerInvariant());
                            uniqueEntity.Position = part.Position;
                        }
                    }
                }
                if (uniqueEntity == null)
                {
                    Warn($"Unknown location {slotAnn.Location} for {slotAnn.Key}");
                    return null;
                }
            }
            if (uniqueEntity == null && mapEntities.Count > 1)
            {
                Entity first = mapEntities.FirstOrDefault();
                static string dedupeMap(string map) => map.Length > 8 ? map.Substring(0, map.Length - 3) : map;
                if (first.Position is Vector3 firstPos
                    && mapEntities.Skip(1).All(id =>
                        dedupeMap(id.MapName) == dedupeMap(first.MapName)
                        && id.Position is Vector3 secondPos
                        && Vector3.DistanceSquared(firstPos, secondPos) < 100))
                {
                    // With 5 meter distance, this excludes Dung-Eater, Pidia, Varre in Mohgwyn. It's fine
                    // If all close, go for one with lowest non-zero entity id. This also prefers characters to shiny items
                    uniqueEntity = mapEntities.Where(id => id.EntityID > 0).OrderBy(m => m.EntityID).FirstOrDefault() ?? first;
                }
            }
            return uniqueEntity?.Position is null ? null : uniqueEntity;
        }

        // Similar logic as CharacterWriter, but straight split instead of nested. MeasureText should live somewhere else?
        public static List<string> SplitMarkerLines(string text)
        {
            int sizeLimit = 250;
            if (CharacterWriter.MeasureText == null)
            {
                throw new Exception("Replace winforms :'(");
            }
            Font f = new Font("Times New Roman", 12);
            List<string> cand = new() { "" };
            foreach (string token in text.Split(' ').Select((s, i) => (i == 0 ? "" : " ") + s))
            {
                string lastLine = cand[cand.Count - 1];
                string addedLine = (lastLine + token).Trim(' ');
                if (CharacterWriter.MeasureText(addedLine, f) < sizeLimit)
                {
                    cand[cand.Count - 1] = addedLine;
                }
                else
                {
                    cand.Add(token.Trim(' '));
                }
            }
            return cand;
        }

        internal void AnalyzeMapPoints()
        {
            // Some attempts to understand fields in WorldMapPointParam.
            // Update this with cell row names if it'll ever be useful again.
            FMGX placeFmg = game.ItemFMGs["PlaceName"];
            FMGX npcFmg = game.ItemFMGs["NpcName"];
            Dictionary<string, object> ignoreCells =
                game.Params["WorldMapPointParam"].Rows[0].Cells.ToDictionary(c => c.Def.InternalName, c => c.Value);
            foreach (PARAM.Row row in game.Params["WorldMapPointParam"].Rows)
            {
                foreach (KeyValuePair<string, object> cell in ignoreCells.ToList())
                {
                    if (cell.Value == null) continue;
                    if (!row[cell.Key].Equals(cell.Value))
                    {
                        ignoreCells[cell.Key] = null;
                    }
                }
            }
            Dictionary<int, string> descs = new Dictionary<int, string>();
            SortedDictionary<string, List<int>> valueGroups = new SortedDictionary<string, List<int>>();
            string groupBy = "IconType";
            foreach (PARAM.Row row in game.Params["WorldMapPointParam"].Rows)
            {
                string formatCell(PARAM.Cell cell)
                {
                    string key = cell.Def.InternalName;
                    if (ignoreCells[key] != null) return null;
                    object val = cell.Value;
                    string disp = val.ToString();
                    if (key == "MapX" || key == "MapY" || key == "MapZ") return null;
                    if (val is int x && x <= 0) return null;
                    if (val is uint y && y == 0) return null;
                    if (key.StartsWith("MapId"))
                    {
                        if (key != "MapId1") return null;
                        List<byte> mapParts = Enumerable.Range(1, 4).Select(i => (byte)row[$"MapId{i}"].Value).ToList();
                        disp = game.MapLocationName(formatMap(mapParts));
                    }
                    else if (key.Contains("NameId") && val is int nameId && nameId > 0)
                    {
                        string place = placeFmg[nameId];
                        disp = place != null ? $"place:{place}" : $"name:{npcFmg[nameId]}";
                    }
                    else if (key == "IconType")
                    {
                        disp = ((MarkerType)(short)val).ToString().Replace("_", "");
                        if (!int.TryParse(disp, out _))
                        {
                            disp = $"{val}:{disp}";
                        }
                    }
                    return $"{key}={disp}";
                }
                descs[row.ID] = string.Join(", ", row.Cells.Select(formatCell).Where(t => t != null));
                if (groupBy != null)
                {
                    object by = row[groupBy].Value;
                    // string byStr = $"{(short)by:d2}";
                    string byStr = by.ToString();
                    AddMulti(valueGroups, byStr, row.ID);
                }
            }
            foreach (KeyValuePair<string, List<int>> entry in valueGroups)
            {
                Console.WriteLine($"------- {groupBy} = {entry.Key}");
                foreach (int val in entry.Value) Console.WriteLine($"> {val}: {descs[val]}");
            }
        }
    }
}
