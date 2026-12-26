using Vintagestory.API.Common;
using Func = System.Func<Vintagestory.API.Common.ItemStack,bool>;

namespace ProsperCraft.TidyInventories;

/// <summary>One crafting-grid cell requirement, in the 3x3 grid's row-major order.</summary>
public sealed class CraftCell
{
    public required Func Accepts;
    public int Quantity = 1;
    /// <summary>Tools are not consumed, so a tool cell always needs exactly one item regardless of craft count.</summary>
    public bool Tool;
    /// <summary>Named wildcard group: every cell sharing it must hold the same collectible, as the recipe requires.</summary>
    public string? Group;
    /// <summary>Readable name for messages about missing ingredients.</summary>
    public string Label="ingredient";
    public int Needed(int crafts) => Tool ? 1 : Quantity*crafts;
}

public sealed record CraftStep(SlotAddress Source,SlotAddress Target,int Quantity,bool Clearing);

public enum CraftOutcome { Done, Step, Impossible }

/// <param name="Missing">Items still short after a partial fill (0 for a complete grid).</param>
/// <param name="ShortCells">Grid cells that could not be completely filled in a partial fill.</param>
public sealed record CraftResult(CraftOutcome Outcome,CraftStep? Step,string Reason,int Steps,int Missing=0,IReadOnlyList<int>? ShortCells=null)
{
    public static CraftResult Fail(string reason) => new(CraftOutcome.Impossible,null,reason,0);
}

/// <summary>Which recipe option to fill, how many crafts, and whether the fill is partial.</summary>
public sealed record CraftChoice(int Option,int Crafts,bool Partial,int Missing);

/// <summary>
/// Plans ordinary slot-to-slot moves that leave the crafting grid holding a recipe's ingredients.
/// Works on cloned stacks only; real inventories are changed by the server in response to the moves.
/// </summary>
public static class CraftPlanner
{
    public const int GridSize = 9;

    /// <summary>Lays a recipe into the 3x3 grid: shaped recipes at the top-left, shapeless ones in order.</summary>
    public static CraftCell?[] Layout(GridRecipe recipe)
    {
        var ingredients=recipe.ResolvedIngredients ?? throw new InvalidOperationException("Recipe ingredients are not resolved.");
        var cells=new CraftCell?[GridSize];
        if(recipe.Shapeless)
        {
            int next=0;
            foreach(var ingredient in ingredients)
            {
                if(ingredient==null) continue;
                if(next>=GridSize) throw new InvalidOperationException("Recipe needs more than nine cells.");
                cells[next++]=Cell(ingredient);
            }
            return cells;
        }
        if(recipe.Width<1 || recipe.Height<1 || recipe.Width>3 || recipe.Height>3) throw new InvalidOperationException("Recipe does not fit a 3x3 grid.");
        for(int row=0;row<recipe.Height;row++) for(int col=0;col<recipe.Width;col++)
        {
            int index=row*recipe.Width+col;
            if(index<ingredients.Length && ingredients[index] is { } ingredient) cells[row*3+col]=Cell(ingredient);
        }
        return cells;
    }

    private static CraftCell Cell(CraftingRecipeIngredient ingredient) => new() {
        Accepts=stack=>ingredient.SatisfiesAsIngredient(stack,false),
        Label=LabelOf(ingredient),
        Quantity=Math.Max(1,ingredient.Quantity), Tool=ingredient.IsTool,
        Group=ingredient.MatchingType==EnumRecipeMatchType.NamedWildcard && !string.IsNullOrEmpty(ingredient.Name) ? ingredient.Name : null
    };

    private static string LabelOf(CraftingRecipeIngredient ingredient)
    {
        try
        {
            bool wildcard=ingredient.Code==null || ingredient.Code.Path.Contains('*');
            if(!wildcard && ingredient.ResolvedItemStack?.GetName() is { Length:>0 } name) return name;
            if(ingredient.Code==null || ingredient.Code.Path=="*") return ingredient.IsTool ? "a suitable tool" : "a matching ingredient";
            if(wildcard) return "any "+ingredient.Code.Path.Replace("-*","").Replace("*","").Replace('-',' ').Trim();
            return ingredient.Code.ToShortString();
        }
        catch { return ingredient.Code?.ToShortString() ?? "ingredient"; }
    }

    /// <summary>True when both layouts use exactly the same grid cells. Alternates must match the clicked recipe's
    /// pattern, so a conversion recipe for the same item (e.g. ceiling hook to hook) is never offered as an alternate.</summary>
    public static bool SamePattern(CraftCell?[] a,CraftCell?[] b) => a.Length==b.Length && Enumerable.Range(0,a.Length).All(i=>(a[i]==null)==(b[i]==null));

    /// <summary>
    /// Picks what to fill. Options are recipes that make the same item, the clicked one first. The first option that
    /// can be completely filled wins (Shift: as many crafts as it allows). If none can, the option that leaves the
    /// fewest items missing is filled as far as possible. Option -1 means nothing can be done (for example no room).
    /// </summary>
    public static CraftChoice Choose(IReadOnlyList<CraftCell?[]> options,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,
        bool max,IReadOnlyList<System.Func<ItemStack?[],bool>?>? validators=null,bool allowPartial=true)
    {
        System.Func<ItemStack?[],bool>? V(int i) => validators!=null && i<validators.Count ? validators[i] : null;
        for(int i=0;i<options.Count;i++)
        {
            if(Next(options[i],grid,sources,spill,1,V(i)).Outcome==CraftOutcome.Impossible) continue;
            int crafts=1;
            if(max)
            {
                crafts=MaxCrafts(options[i],grid,sources,spill);
                while(crafts>1 && Next(options[i],grid,sources,spill,crafts,V(i)).Outcome==CraftOutcome.Impossible) crafts--;
                crafts=Math.Max(1,crafts);
            }
            return new(i,crafts,false,0);
        }
        if(!allowPartial) return new(-1,0,false,0);
        int best=-1,bestMissing=int.MaxValue;
        for(int i=0;i<options.Count;i++)
        {
            var result=Next(options[i],grid,sources,spill,1,null,partial:true);
            if(result.Outcome==CraftOutcome.Impossible || result.Missing>=bestMissing) continue;
            best=i; bestMissing=result.Missing;
        }
        return best<0 ? new(-1,0,false,0) : new(best,1,true,bestMissing);
    }

    /// <summary>True when these sources can completely fill one craft of this recipe.</summary>
    public static bool CanFill(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,
        System.Func<ItemStack?[],bool>? validate=null) => Next(cells,grid,sources,spill,1,validate).Outcome!=CraftOutcome.Impossible;

    /// <summary>Largest craft count, up to cap, that the available items and stack sizes allow.</summary>
    public static int MaxCrafts(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,int cap=64)
    {
        for(int crafts=cap;crafts>=1;crafts--)
            if(Simulate(cells,grid,sources,spill,crafts,null).Outcome!=CraftOutcome.Impossible) return crafts;
        return 0;
    }

    /// <summary>Plans from the current state and returns the first move, or Done when the grid already holds the recipe.</summary>
    /// <param name="partial">When an ingredient is short, still move every ingredient that is available and report what is missing.</param>
    public static CraftResult Next(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,int crafts,
        System.Func<ItemStack?[],bool>? validate=null,bool partial=false)
    {
        var full=Simulate(cells,grid,sources,spill,crafts,validate,false,out var banned,out bool shortfall);
        if(!partial || full.Outcome!=CraftOutcome.Impossible || !shortfall) return full;
        // An incomplete grid cannot match the recipe, so the game check only applies to complete fills.
        return SimulateOnce(cells,grid,sources,spill,crafts,null,banned,true,out _,out _);
    }

    private static CraftResult Simulate(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,int crafts,
        System.Func<ItemStack?[],bool>? validate) => Simulate(cells,grid,sources,spill,crafts,validate,false,out _,out _);

    private static CraftResult Simulate(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,int crafts,
        System.Func<ItemStack?[],bool>? validate,bool partial,out HashSet<(string,AssetLocation)> banned,out bool shortfall)
    {
        if(cells.Length!=GridSize || grid.Count!=GridSize) throw new ArgumentException("A 3x3 grid is required.");
        banned=new HashSet<(string,AssetLocation)>(); shortfall=false;
        if(crafts<1) return CraftResult.Fail("Nothing to craft.");
        // A named-wildcard group commits to the first variant found; if that variant runs short, rule it out and replan.
        CraftResult result=CraftResult.Fail("No plan.");
        var tried=new HashSet<(string,AssetLocation)>();
        for(int attempt=0;attempt<32;attempt++)
        {
            result=SimulateOnce(cells,grid,sources,spill,crafts,validate,tried,partial,out var shortGroup,out shortfall);
            if(result.Outcome!=CraftOutcome.Impossible || shortGroup==null || !tried.Add(shortGroup.Value)) break;
        }
        // Variants ruled out while looking for a complete fill would also fall short in a partial fill; drop that
        // knowledge so a partial fill can still use the variant with the most items available.
        return result;
    }

    private static CraftResult SimulateOnce(CraftCell?[] cells,IReadOnlyList<SlotAddress> grid,IReadOnlyList<SlotAddress> sources,IReadOnlyList<SlotAddress> spill,int crafts,
        System.Func<ItemStack?[],bool>? validate,HashSet<(string,AssetLocation)> banned,bool partial,out (string,AssetLocation)? shortGroup,out bool shortfall)
    {
        shortGroup=null; shortfall=false;
        int missing=0; var shortCells=new List<int>();
        var sim=new Dictionary<ItemSlot,ItemStack?>(ReferenceEqualityComparer.Instance);
        ItemStack? Get(SlotAddress a) => sim.TryGetValue(a.Slot,out var s) ? s : a.Slot.Itemstack;
        void Set(SlotAddress a,ItemStack? s) => sim[a.Slot]=s is { StackSize:>0 } ? s : null;
        var steps=new List<CraftStep>();
        var groups=new Dictionary<string,AssetLocation>();

        bool Move(SlotAddress from,SlotAddress to,int quantity,bool clearing)
        {
            var source=Get(from); if(source==null || quantity<=0 || quantity>source.StackSize) return false;
            var target=Get(to);
            if(target==null)
            {
                var placed=source.Clone(); placed.StackSize=quantity; Set(to,placed);
            }
            else
            {
                if(Mergeable(target,source)<quantity) return false;
                var merged=target.Clone(); merged.StackSize+=quantity; Set(to,merged);
            }
            var rest=source.Clone(); rest.StackSize-=quantity; Set(from,rest);
            steps.Add(new(from,to,quantity,clearing));
            return true;
        }

        // Keep grid stacks that already serve their cell; note named-wildcard choices they imply.
        for(int i=0;i<GridSize;i++)
            if(Get(grid[i]) is { } held && cells[i] is { } cell && cell.Accepts(held) && GroupAllows(cell,held,groups,banned))
                Remember(cell,held,groups);

        // Clear anything the recipe cannot use, plus any excess above the requested amount.
        for(int i=0;i<GridSize;i++)
        {
            var held=Get(grid[i]); if(held==null) continue;
            var cell=cells[i];
            bool fits=cell!=null && cell.Accepts(held) && GroupAllows(cell,held,groups,banned);
            int excess=fits ? held.StackSize-cell!.Needed(crafts) : held.StackSize;
            if(excess<=0) continue;
            if(!Spill(grid[i],excess)) return CraftResult.Fail("No room to clear the crafting grid. Free a carried slot.");
        }

        bool Spill(SlotAddress from,int quantity)
        {
            while(quantity>0)
            {
                var stack=Get(from)!;
                SlotAddress? best=null; int amount=0;
                foreach(var target in spill)
                {
                    if(ReferenceEquals(target.Slot,from.Slot)) continue;
                    var held=Get(target);
                    int room=held==null ? (target.Slot.CanHold(from.Slot) || from.Slot.Itemstack==null ? stack.Collectible.MaxStackSize : 0) : Mergeable(held,stack);
                    if(room<=0) continue;
                    // Prefer topping up an existing stack over spending an empty slot.
                    if(best==null || (held!=null && Get(best)==null)) { best=target; amount=Math.Min(room,quantity); if(held!=null) break; }
                }
                if(best==null || !Move(from,best,amount,true)) return false;
                quantity-=amount;
            }
            return true;
        }

        // Fill each cell from the sources in priority order.
        for(int i=0;i<GridSize;i++)
        {
            if(cells[i] is not { } cell) continue;
            int need=cell.Needed(crafts);
            var held=Get(grid[i]);
            int have=held!=null && cell.Accepts(held) ? held.StackSize : 0;
            if(held!=null && have==0) return CraftResult.Fail("Crafting grid could not be cleared.");
            int cap=held?.Collectible.MaxStackSize ?? int.MaxValue;
            if(need>cap) return CraftResult.Fail("That many crafts exceed a stack size.");
            foreach(var source in sources)
            {
                if(have>=need) break;
                var stack=Get(source);
                if(stack==null || !source.Slot.CanTake() || !cell.Accepts(stack) || !GroupAllows(cell,stack,groups,banned)) continue;
                var target=Get(grid[i]);
                if(target==null && need>stack.Collectible.MaxStackSize) continue;
                int room=target==null ? need : Mergeable(target,stack);
                int amount=Math.Min(Math.Min(need-have,stack.StackSize),room);
                if(amount<=0) continue;
                if(!Move(source,grid[i],amount,false)) continue;
                Remember(cell,stack,groups);
                have+=amount;
            }
            if(have<need)
            {
                if(partial) { missing+=need-have; shortCells.Add(i); continue; }
                if(cell.Group!=null && groups.TryGetValue(cell.Group,out var chosen)) shortGroup=(cell.Group,chosen);
                shortfall=true;
                return CraftResult.Fail($"Not enough ingredients nearby for {crafts} craft(s).");
            }
        }

        if(missing==0 && validate!=null && !validate(grid.Select(Get).ToArray())) return CraftResult.Fail("The game would not accept that arrangement for this recipe.");
        string reason=missing==0 ? "Grid ready." : "Partly filled.";
        return steps.Count==0 ? new(CraftOutcome.Done,null,reason,0,missing,shortCells) : new(CraftOutcome.Step,steps[0],reason,steps.Count,missing,shortCells);
    }

    private static int Mergeable(ItemStack sink,ItemStack source)
    {
        int room=sink.Collectible.MaxStackSize-sink.StackSize;
        if(room<=0) return 0;
        return Math.Min(room,sink.Collectible.GetMergableQuantity(sink,source,EnumMergePriority.AutoMerge));
    }
    private static bool GroupAllows(CraftCell cell,ItemStack stack,Dictionary<string,AssetLocation> groups,HashSet<(string,AssetLocation)> banned) =>
        cell.Group==null || (!banned.Contains((cell.Group,stack.Collectible.Code)) && (!groups.TryGetValue(cell.Group,out var code) || code.Equals(stack.Collectible.Code)));
    private static void Remember(CraftCell cell,ItemStack stack,Dictionary<string,AssetLocation> groups)
    {
        if(cell.Group!=null && !groups.ContainsKey(cell.Group)) groups[cell.Group]=stack.Collectible.Code;
    }
}
