// Adapted from the Holy Order mod's planner (same author, Bill), so orks and knights plan crafts the same way.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Wyrmbond.Core.Crafting;

/// <summary>An ingredient line from a real game recipe. MatchKey can be a wildcard ("game:stick", "game:log-*").</summary>
public sealed record Ingredient(string MatchKey, int Quantity, bool IsTool = false);

/// <summary>
/// One way to make an item, extracted by the mod from the game's own recipe registries.
/// Method tells the mod which executor runs it (grid, knapping, ...). The planner never invents recipes.
/// </summary>
public sealed record RecipeOption(string Id, string OutputKey, int OutputQuantity, string Method, List<Ingredient> Inputs)
{
    /// <summary>Workshop the process needs at home (firepit, anvil, forge, barrel, quern...), or null.</summary>
    public string Station { get; init; }
    /// <summary>Real seconds of a knight's hands-on work per craft (knapping, hammering, forming).</summary>
    public double LabourSeconds { get; init; }
    /// <summary>In-game hours the process runs unattended after setup (kiln firing, barrel sealing, charcoal burn).</summary>
    public double WaitHours { get; init; }
    /// <summary>How many crafts fit in one run (a pit kiln holds 4 pots, a crucible a limited amount of ore).</summary>
    public int MaxBatch { get; init; } = 64;
}

public interface IRecipeBook
{
    IEnumerable<RecipeOption> WaysToMake(string matchKey);
    /// <summary>Resource kind a knight can gather to obtain this item directly (e.g. "game:flint" -> "flint"), or null.</summary>
    string GatherKindFor(string matchKey);
    bool Matches(string matchKey, string itemKey);
    /// <summary>Item that has to be placed at home to have this station (e.g. "anvil" -> "game:anvil-*"). Null = a dug spot, always available.</summary>
    string StationItem(string station) => null;
    /// <summary>All options of one method, for "use what we have" planning (cook the meat in stock, tan the hides).</summary>
    IEnumerable<RecipeOption> ByMethod(string method) => Array.Empty<RecipeOption>();
}

public abstract record PlanStep;
public sealed record GatherStep(string Kind, string MatchKey, int Quantity) : PlanStep;
public sealed record CraftStep(RecipeOption Recipe, int Times) : PlanStep;

/// <summary>
/// Backward-chaining planner over real recipes: "I want a pickaxe" becomes
/// gather flint, gather sticks, knap a pickaxe head, craft pickaxe. Picks the option needing the least gathering.
/// </summary>
public sealed class RecipePlanner
{
    private readonly IRecipeBook book;
    private readonly ISet<string> supportedMethods;
    public int MaxDepth { get; set; } = 8;
    /// <summary>
    /// Most recipe nodes one Plan() may expand. With the full vanilla + modded registry (15,000 recipes, wildcard
    /// ingredients) an unbounded search froze the server for minutes; past the budget the best plan so far wins.
    /// </summary>
    public int MaxExpansions { get; set; } = 4000;
    private int budget;
    /// <summary>Stations already standing at home. A recipe at a missing station needs the station item made first.</summary>
    public ISet<string> StationsAvailable { get; set; } = new HashSet<string>();
    /// <summary>
    /// Extra cost of gathering a kind (by resource kind): what the Order knows of where to find it. A kind nobody has
    /// seen, or one a search just failed to find, makes another way to the same item (knapping basalt instead of flint) the better plan.
    /// </summary>
    public Func<string, double> GatherPenalty { get; set; }

    public RecipePlanner(IRecipeBook book, IEnumerable<string> supportedMethods)
    {
        this.book = book;
        this.supportedMethods = new HashSet<string>(supportedMethods);
    }

    /// <summary>Returns steps in execution order, or null if the item can't be obtained with known methods.</summary>
    public List<PlanStep> Plan(string matchKey, int quantity, IReadOnlyDictionary<string, int> stockpile)
    {
        var virtualStock = new Dictionary<string, int>(stockpile);
        var steps = new List<PlanStep>();
        budget = MaxExpansions;
        return Expand(matchKey, quantity, virtualStock, steps, 0, new HashSet<string>()) ? Merge(steps) : null;
    }

    /// <summary>Estimated number of gather actions to get the item. Used to compare options and to prioritise.</summary>
    public double Cost(string matchKey, int quantity, IReadOnlyDictionary<string, int> stockpile)
    {
        var plan = Plan(matchKey, quantity, stockpile);
        if (plan == null) return double.PositiveInfinity;
        return plan.Sum(s => s switch { GatherStep g => g.Quantity, CraftStep c => 0.5 * c.Times + c.Recipe.LabourSeconds * c.Times / 60.0 + c.Recipe.WaitHours / 6.0, _ => 0 });
    }

    private bool Expand(string key, int qty, Dictionary<string, int> stock, List<PlanStep> steps, int depth, HashSet<string> visiting)
    {
        int have = TakeFromStock(key, qty, stock);
        int need = qty - have;
        if (need <= 0) return true;
        if (depth > MaxDepth || visiting.Contains(key)) return false;
        if (--budget < 0) return false;

        // Option A: gather directly.
        string kind = book.GatherKindFor(key);
        double gatherCost = kind != null ? need + (GatherPenalty?.Invoke(kind) ?? 0) : double.PositiveInfinity;

        // Option B: cheapest recipe, trial-planned on a copy of the stockpile.
        List<PlanStep> bestSteps = null;
        Dictionary<string, int> bestStock = null;
        double bestCost = double.PositiveInfinity;
        visiting.Add(key);
        foreach (var r in book.WaysToMake(key).Where(r => supportedMethods.Contains(r.Method)))
        {
            int times = (int)Math.Ceiling(need / (double)Math.Max(1, r.OutputQuantity));
            var trialStock = new Dictionary<string, int>(stock);
            var trialSteps = new List<PlanStep>();
            bool ok = true;
            var inputs = r.Inputs;
            if (r.Station != null && !StationsAvailable.Contains(r.Station) && book.StationItem(r.Station) is string stationItem)
                inputs = inputs.Append(new Ingredient(stationItem, 1, IsTool: true)).ToList();
            foreach (var ing in inputs)
            {
                int ingQty = ing.IsTool ? 1 : ing.Quantity * times;
                if (!Expand(ing.MatchKey, ingQty, trialStock, trialSteps, depth + 1, visiting)) { ok = false; break; }
                if (ing.IsTool) Return(ing.MatchKey, trialStock); // tools are not consumed
                // Branch and bound: already dearer than the best option or plain gathering, stop exploring it.
                if (StepsCost(trialSteps) >= Math.Min(bestCost, gatherCost)) { ok = false; break; }
            }
            if (!ok) continue;
            trialSteps.Add(new CraftStep(r, times));
            double c = StepsCost(trialSteps);
            if (c < bestCost) { bestCost = c; bestSteps = trialSteps; bestStock = trialStock; }
        }
        visiting.Remove(key);

        if (bestSteps != null && bestCost <= gatherCost)
        {
            steps.AddRange(bestSteps);
            foreach (var kv in bestStock!) stock[kv.Key] = kv.Value;
            // surplus output (e.g. 4 arrows from one craft) goes back to virtual stock
            return true;
        }
        if (kind != null)
        {
            steps.Add(new GatherStep(kind, key, need));
            return true;
        }
        return false;
    }

    private double StepsCost(List<PlanStep> steps) => steps.Sum(s => s switch
    {
        GatherStep g => g.Quantity + (GatherPenalty?.Invoke(g.Kind) ?? 0),
        CraftStep cs => 0.5 + cs.Recipe.LabourSeconds * cs.Times / 60.0 + cs.Recipe.WaitHours / 6.0,
        _ => 0
    });

    private int TakeFromStock(string key, int qty, Dictionary<string, int> stock)
    {
        int taken = 0;
        foreach (var itemKey in stock.Keys.ToList())
        {
            if (taken >= qty) break;
            if (!book.Matches(key, itemKey)) continue;
            int t = Math.Min(stock[itemKey], qty - taken);
            stock[itemKey] -= t;
            taken += t;
        }
        return taken;
    }

    private void Return(string key, Dictionary<string, int> stock) =>
        stock[key] = (stock.TryGetValue(key, out int v) ? v : 0) + 1;

    private static List<PlanStep> Merge(List<PlanStep> steps)
    {
        // Merge duplicate gather steps of the same kind and key, keep crafting order.
        var result = new List<PlanStep>();
        foreach (var s in steps)
        {
            if (s is GatherStep g && result.OfType<GatherStep>().FirstOrDefault(x => x.Kind == g.Kind && x.MatchKey == g.MatchKey) is { } prev)
                result[result.IndexOf(prev)] = prev with { Quantity = prev.Quantity + g.Quantity };
            else result.Add(s);
        }
        // Gathering first, then crafts in dependency order.
        return result.OfType<GatherStep>().Cast<PlanStep>().Concat(result.OfType<CraftStep>()).ToList();
    }
}
