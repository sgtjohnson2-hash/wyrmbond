using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Core.Crafting;

namespace Wyrmbond.Mod.Crafting
{
    /// <summary>
    /// The server's real recipes (vanilla plus mods), read the same way the Holy Order mod reads them, trimmed to what ork
    /// smiths do: grid crafting, knapping, clay forming, pit kiln firing, charcoal pits, casting at a firepit (pure metals
    /// and alloys) and the bloomery. Nothing is hard-coded except the planning estimates marked GUESS.
    /// </summary>
    public class OrkRecipeBook : IRecipeBook
    {
        readonly ICoreAPI api;
        readonly Func<WyrmbondConfig> cfg;
        readonly List<RecipeOption> options = new();
        public readonly Dictionary<string, GridRecipe> GridById = new();
        public readonly Dictionary<string, KnappingRecipe> KnapById = new();
        public readonly Dictionary<string, ClayFormingRecipe> ClayById = new();
        public readonly Dictionary<string, OrkWork> WorkById = new();
        /// <summary>Metal -> ore/nugget items a firepit can melt (bloomery metals excluded).</summary>
        public readonly Dictionary<string, List<string>> FirepitOres = new();
        public string Crucible;
        readonly Dictionary<string, List<RecipeOption>> waysCache = new();

        public const string Firestarter = "game:firestarter";

        public OrkRecipeBook(ICoreAPI api, Func<WyrmbondConfig> cfg)
        {
            this.api = api;
            this.cfg = cfg;
            try { Build(); }
            catch (Exception e) { api.Logger.Error("[wyrmbond] Reading recipes for ork smiths failed; forges disabled: {0}", e); }
        }

        public int Count => options.Count;
        static string K(CollectibleObject c) => c.Code.ToString();

        void Add(RecipeOption o, List<ItemStack> outputs)
        {
            if (WorkById.ContainsKey(o.Id)) return;
            WorkById[o.Id] = new OrkWork { Option = o, Outputs = outputs };
            options.Add(o);
        }

        void Build()
        {
            var world = api.World;
            var methods = new HashSet<string>(cfg().ForgeMethods);
            foreach (var r in world.GridRecipes)
            {
                if (!r.Enabled || r.Output?.ResolvedItemStack == null || r.ResolvedIngredients == null) continue;
                string id = "grid:" + (r.Name?.ToString() ?? K(r.Output.ResolvedItemStack.Collectible)) + "#" + GridById.Count;
                var inputs = r.ResolvedIngredients.Where(i => i != null)
                    .GroupBy(i => (key: i.Code.ToString(), tool: i.IsTool))
                    .Select(g => new Ingredient(g.Key.key, g.Sum(i => i.Quantity), g.Key.tool)).ToList();
                GridById[id] = r;
                Add(new RecipeOption(id, K(r.Output.ResolvedItemStack.Collectible), r.Output.ResolvedItemStack.StackSize, "grid", inputs) { LabourSeconds = 3 },
                    new() { r.Output.ResolvedItemStack });
            }
            int k = 0;
            foreach (var r in api.GetKnappingRecipes())
            {
                var outStack = r.Output?.ResolvedItemStack;
                if (!r.Enabled || outStack == null || r.Ingredient == null) continue;
                // One option per stone the recipe really allows (a wildcard with allowed variants isn't "any stone").
                foreach (var key in IngredientKeys(r.Ingredient.Code.ToString(), r.Ingredient.AllowedVariants, r.Ingredient.SkipVariants))
                {
                    string id = "knap:" + K(outStack.Collectible) + "#" + k++;
                    KnapById[id] = r;
                    Add(new RecipeOption(id, K(outStack.Collectible), outStack.StackSize, "knap", new() { new(key, 2) }) { LabourSeconds = 20 },
                        new() { outStack });
                }
            }
            foreach (var r in api.GetClayformingRecipes())
            {
                var outStack = r.Output?.ResolvedItemstack;
                if (!r.Enabled || outStack == null || r.Ingredient == null) continue;
                int voxels = 0;
                foreach (bool b in r.Voxels) if (b) voxels++;
                string id = "clay:" + K(outStack.Collectible) + ":" + r.RecipeId;
                ClayById[id] = r;
                Add(new RecipeOption(id, K(outStack.Collectible), outStack.StackSize, "clayform", new() { new(r.Ingredient.Code.ToString(), Math.Max(1, (int)Math.Ceiling(voxels / 25.0))) })
                    { LabourSeconds = voxels * 0.12 }, new() { outStack });
            }

            var all = world.Collectibles.Where(c => c?.Code != null).ToList();

            // Pit kiln fuel, from the game's own build stages.
            var kilnFuel = new List<Ingredient>();
            var pitkiln = world.Blocks.OfType<BlockPitkiln>().FirstOrDefault();
            if (pitkiln != null && pitkiln.BuildStagesByBlock.Count > 0)
            {
                var stages = pitkiln.BuildStagesByBlock.TryGetValue("*", out var st) ? st : pitkiln.BuildStagesByBlock.Values.First();
                var first = stages[0].Materials?.FirstOrDefault()?.ItemStack;
                if (first != null) kilnFuel.Add(new Ingredient(K(first.Collectible), first.StackSize));
                foreach (var g in stages.Skip(1).Select(x => x.Materials?.FirstOrDefault()?.ItemStack).Where(x => x != null).GroupBy(x => K(x.Collectible)))
                    kilnFuel.Add(new Ingredient(g.Key, g.Sum(x => x.StackSize)));
            }
            var metalSources = new Dictionary<string, List<(string Item, double Units, float MeltingPoint)>>();
            foreach (var c in all)
            {
                var cp = c.CombustibleProps;
                var outStack = cp?.SmeltedStack?.ResolvedItemstack;
                if (outStack == null) continue;
                if (cp.SmeltingType == EnumSmeltType.Fire)
                {
                    var inputs = new List<Ingredient> { new(K(c), Math.Max(1, cp.SmeltedRatio)) };
                    inputs.AddRange(kilnFuel.Select(f => f with { Quantity = Math.Max(1, (int)Math.Ceiling(f.Quantity / 4.0)) }));
                    inputs.Add(new(Firestarter, 1, IsTool: true));
                    Add(new RecipeOption("kiln:" + K(c), K(outStack.Collectible), outStack.StackSize, "kiln", inputs) { WaitHours = 20, MaxBatch = 4 }, new() { outStack });
                }
                else if (cp.SmeltingType == EnumSmeltType.Smelt && outStack.Collectible.Code.Path.StartsWith("ingot-"))
                {
                    string metal = outStack.Collectible.LastCodePart();
                    if (!metalSources.TryGetValue(metal, out var l)) metalSources[metal] = l = new();
                    l.Add((K(c), 100.0 * outStack.StackSize / Math.Max(1, cp.SmeltedRatio), cp.MeltingPoint));
                }
            }

            Crucible = all.OfType<BlockSmeltingContainer>().Select(K).FirstOrDefault(x => x.Contains("burned") || x.Contains("fired"));
            const float firepitMax = 1300; // GUESS (Holy Order's figure): a charcoal firepit melts copper-group metals, not iron
            foreach (var (metal, src) in metalSources)
            {
                var ok = src.Where(s => s.MeltingPoint <= firepitMax).Select(s => s.Item).ToList();
                if (ok.Count > 0) FirepitOres[metal] = ok;
            }
            var molds = all.OfType<Block>().Where(b => (b is BlockToolMold || b is BlockIngotMold) && (b.Code.Path.Contains("burned") || b.Code.Path.Contains("fired"))).ToList();
            foreach (var mold in molds)
            {
                int required = mold is BlockIngotMold ? 100 : mold.Attributes?["requiredUnits"].AsInt(100) ?? 100;
                JsonItemStack drop = mold is BlockIngotMold ? new JsonItemStack { Type = EnumItemClass.Item, Code = new AssetLocation("ingot-{metal}") }
                    : mold.Attributes?["drop"].Exists == true ? mold.Attributes["drop"].AsObject<JsonItemStack>(null, mold.Code.Domain) : null;
                if (drop == null || Crucible == null) continue;
                foreach (var (metal, sources) in metalSources)
                {
                    var src = sources.Where(s => s.MeltingPoint <= firepitMax).OrderBy(s => s.Item.Contains("nugget") ? 0 : 1).FirstOrDefault();
                    if (src.Item == null) continue;
                    var outStack = Resolve(drop, metal);
                    if (outStack == null) continue;
                    Add(new RecipeOption($"cast:{K(mold)}:{metal}", K(outStack.Collectible), outStack.StackSize, "foundry", new()
                    {
                        new(src.Item, (int)Math.Ceiling(required / src.Units)), new(Crucible, 1, IsTool: true), new(K(mold), 1, IsTool: true),
                        new("game:charcoal", Math.Max(4, required / 25)), new(Firestarter, 1, IsTool: true),
                    }) { LabourSeconds = 40 + required / 10.0, MaxBatch = 1 }, new() { outStack });
                }
                foreach (var alloy in api.GetMetalAlloys().Where(a => a.Enabled && a.Output?.ResolvedItemstack != null))
                {
                    string metal = alloy.Output.ResolvedItemstack.Collectible.LastCodePart();
                    var inputs = new List<Ingredient>();
                    bool good = true;
                    foreach (var part in alloy.Ingredients)
                    {
                        string pm = part.ResolvedItemstack?.Collectible.LastCodePart();
                        var src = pm != null && metalSources.TryGetValue(pm, out var l) ? l.Where(s => s.MeltingPoint <= firepitMax).OrderBy(s => s.Item.Contains("nugget") ? 0 : 1).FirstOrDefault() : default;
                        if (src.Item == null) { good = false; break; }
                        inputs.Add(new(src.Item, (int)Math.Ceiling(required * (part.MinRatio + part.MaxRatio) / 2 / src.Units)));
                    }
                    var outStack = good ? Resolve(drop, metal) : null;
                    if (outStack == null) continue;
                    inputs.Add(new(Crucible, 1, IsTool: true));
                    inputs.Add(new(K(mold), 1, IsTool: true));
                    inputs.Add(new("game:charcoal", Math.Max(4, required / 25)));
                    inputs.Add(new(Firestarter, 1, IsTool: true));
                    Add(new RecipeOption($"alloy:{K(mold)}:{metal}", K(outStack.Collectible), outStack.StackSize, "foundry", inputs) { LabourSeconds = 50 + required / 10.0, MaxBatch = 1 }, new() { outStack });
                }
            }

            var bloom = world.GetItem(new AssetLocation("ironbloom"));
            if (bloom != null && metalSources.TryGetValue("iron", out var iron))
            {
                var src = iron.OrderBy(s => s.Item.Contains("nugget") ? 0 : 1).First();
                int oreQ = (int)Math.Ceiling(100 / src.Units);
                Add(new RecipeOption("bloomery:" + src.Item, K(bloom), 1, "bloomery", new() { new(src.Item, oreQ), new("game:charcoal", Math.Clamp((oreQ + 1) / 2, 1, 6)), new(Firestarter, 1, IsTool: true) })
                    { WaitHours = 10, MaxBatch = 1, Station = "bloomery" }, new() { new ItemStack(bloom) });
            }

            var charcoal = world.GetItem(new AssetLocation("charcoal"));
            if (charcoal != null)
                // GUESS (Holy Order's figure): about 6 charcoal from a pit of 37 firewood; the game decides the real yield.
                Add(new RecipeOption("charcoal", K(charcoal), 6, "charcoal", new() { new("game:firewood", 37), new("game:drygrass", 1), new(Firestarter, 1, IsTool: true) })
                    { WaitHours = 19, MaxBatch = 1 }, new() { new ItemStack(charcoal, 6) });

            // Only methods the orks can carry out.
            options.RemoveAll(o => !methods.Contains(o.Method));
            api.Logger.Notification("[wyrmbond] Ork smiths know {0} recipes ({1}); firepit metals: {2}", options.Count,
                string.Join(", ", options.GroupBy(o => o.Method).Select(g => $"{g.Count()} {g.Key}")), string.Join(", ", FirepitOres.Keys));
        }

        ItemStack Resolve(JsonItemStack drop, string metal)
        {
            var j = drop.Clone();
            j.Code = j.Code.Clone();
            j.Code.Path = j.Code.Path.Replace("{metal}", metal);
            return j.Resolve(api.World, "wyrmbond mold drop", false) ? j.ResolvedItemstack : null;
        }

        public IEnumerable<RecipeOption> WaysToMake(string matchKey)
        {
            if (!waysCache.TryGetValue(matchKey, out var list))
                waysCache[matchKey] = list = options.Where(o => Glob.Match(matchKey, o.OutputKey)).ToList();
            return list;
        }

        /// <summary>
        /// Set per clan before planning: what it can actually pick up (its stockpile plus loose stones, flints and ores
        /// lying near camp). Null = no limit (its mine is open and may turn anything up). Keeps the planner from choosing
        /// to knap chert when only granite lies about.
        /// </summary>
        public HashSet<string> PileAvailable;

        static IEnumerable<string> IngredientKeys(string code, string[] allowed, string[] skip)
        {
            if (!code.Contains('*') || allowed == null || allowed.Length == 0) { yield return code; yield break; }
            foreach (var v in allowed)
                if (skip == null || !skip.Contains(v)) yield return code.Replace("*", v);
        }

        public string GatherKindFor(string matchKey)
        {
            string kind = null;
            foreach (var (pattern, k) in cfg().ForgeGatherItems)
                if (pattern == matchKey || Glob.Match(pattern, matchKey)) { kind = k; break; }
            if (kind == null)
                foreach (var (pattern, k) in cfg().ForgeGatherItems)
                    if (Glob.Match(matchKey, pattern)) { kind = k; break; }
            if (kind == "pile" && PileAvailable != null && !PileAvailable.Any(a => a == matchKey || Glob.Match(matchKey, a))) return null;
            return kind;
        }

        public bool Matches(string matchKey, string itemKey) => Glob.Match(matchKey, itemKey);
        public string StationItem(string station) => station == "bloomery" ? "game:bloomery-*" : null;
    }

    public class OrkWork
    {
        public RecipeOption Option;
        public List<ItemStack> Outputs = new();
    }
}
