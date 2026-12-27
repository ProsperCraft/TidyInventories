using System.Diagnostics;
using Vintagestory.API.Common;

namespace ProsperCraft.TidyInventories;

// Freeze category homes before moving anything; ties follow the clicked-first slot order.
public sealed class ChestPlanner : ISortPlanner
{
    private readonly Dictionary<string,InventoryBase> homes = new(StringComparer.Ordinal);
    private readonly HashSet<InventoryBase> treeHomes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<InventoryBase>? destinations;
    private readonly SortPlanner consolidate = new(true,true), tidy = new(true,false,true);
    private int stage, pass, source, target;
    public bool Complete => stage==2 && tidy.Complete;
    public static bool IsTreeSeed(ItemStack stack) => stack.Collectible.Code.Path.Split('-')[0] is "treeseed" or "trees" || stack.Collectible.GetType().Name=="ItemTreeSeed";
    public static string Category(ItemStack stack)
    {
        var code=stack.Collectible.Code;
        string family=code.Path.Split('-')[0];
        if(IsTreeSeed(stack)) return "shared:seeds";
        if(family is "seed" or "seeds" || stack.Collectible.GetType().Name=="ItemPlantableSeed") return "shared:seeds";
        // Rock material matters more than shape: sandstone must not compete with granite.
        // Limit this to stone resources/building blocks; ore keeps its own category.
        if(family is "rock" or "stone" or "cobblestone" or "stonebricks" or "polishedrock" or "crackedrock" or "rockslab" or "rockstairs" or "cobblestoneslab" or "cobblestonestairs" or "stonebrickslab" or "stonebrickstairs")
        {
            string? material=stack.Collectible.Variant?["rock"];
            if(string.IsNullOrEmpty(material)) material=code.Path.Split('-').Skip(1).FirstOrDefault();
            if(!string.IsNullOrEmpty(material)) return "shared:stone:"+material;
        }
        return $"{(int)stack.Class}:{code.Domain}:{family}";
    }
    public string Remaining(IReadOnlyList<SlotAddress> slots)
    {
        var remaining=slots.Where(s=>!s.Slot.Empty && !ReferenceEquals(s.Inventory,Home(s.Slot))).ToArray();
        if(remaining.Length==0) return "All items are in their category destinations.";
        return $"{remaining.Length} stack(s) remain outside their category destinations (space, stacking or slot restrictions): "+
            string.Join(", ",remaining.GroupBy(s=>s.Slot.Itemstack!.Collectible.Code.ToString()).Take(8).Select(g=>$"{g.Key} x{g.Sum(s=>(long)s.Slot.StackSize)}"))+".";
    }
    public ChestPlanner(IReadOnlyList<SlotAddress> slots,IEnumerable<InventoryBase>? destinationInventories=null)
    {
        destinations=destinationInventories?.ToHashSet();
        var storage=slots.Where(s=>destinations==null || destinations.Contains(s.Inventory)).ToArray();
        if(storage.Length==0) throw new InvalidOperationException("No destination slots available.");
        foreach(var group in storage.Where(s=>!s.Slot.Empty).GroupBy(s=>s.Inventory))
        {
            var treeStacks=group.Where(s=>IsTreeSeed(s.Slot.Itemstack!)).ToArray();
            var otherSeeds=group.Where(s=>!IsTreeSeed(s.Slot.Itemstack!) && Category(s.Slot.Itemstack!).Equals("shared:seeds",StringComparison.Ordinal)).Sum(s=>(long)s.Slot.StackSize);
            // A dedicated chest with at least one complete tree-seed stack is an intentional tree-seed home.
            if(treeStacks.Length>0 && otherSeeds==0 && treeStacks.Sum(s=>(long)s.Slot.StackSize)>=treeStacks.Max(s=>s.Slot.Itemstack!.Collectible.MaxStackSize)) this.treeHomes.Add(group.Key);
        }
        var counts=new Dictionary<string,Dictionary<InventoryBase,long>>(StringComparer.Ordinal);
        foreach(var slot in storage)
        {
            if(slot.Slot.Empty) continue;
            string category=CategoryFor(slot);
            if(!counts.TryGetValue(category,out var byChest)) counts[category]=byChest=new();
            byChest[slot.Inventory]=byChest.GetValueOrDefault(slot.Inventory)+slot.Slot.StackSize;
        }
        foreach(var pair in counts) homes[pair.Key]=pair.Value.OrderByDescending(p=>p.Value).First().Key;
        var free=storage.GroupBy(s=>s.Inventory).ToDictionary(g=>g.Key,g=>g.Count(s=>s.Slot.Empty));
        foreach(var group in slots.Where(s=>!s.Slot.Empty).GroupBy(CategoryFor))
        {
            if(homes.ContainsKey(group.Key)) continue;
            var destination=free.OrderByDescending(pair=>pair.Value).First().Key;
            homes[group.Key]=destination;
            // Reserve room when several new categories arrive together, rather than assigning all to one empty chest.
            free[destination]-=group.Count();
        }
        string CategoryFor(SlotAddress slot)
        {
            if(IsTreeSeed(slot.Slot.Itemstack!) && treeHomes.Count>0) return "shared:treeseeds";
            return Category(slot.Slot.Itemstack!);
        }
    }
    private readonly Dictionary<CollectibleObject,InventoryBase> homeCache = new(ReferenceEqualityComparer.Instance);
    // Category depends only on the collectible, so cache it instead of re-deriving strings for every comparison.
    private InventoryBase Home(ItemSlot slot)
    {
        var stack=slot.Itemstack!;
        if(homeCache.TryGetValue(stack.Collectible,out var home)) return home;
        home=homes[IsTreeSeed(stack) && treeHomes.Count>0 ? "shared:treeseeds" : Category(stack)];
        homeCache[stack.Collectible]=home;
        return home;
    }
    private IReadOnlyList<SlotAddress>? indexedFor;
    private readonly Dictionary<InventoryBase,int[]> slotsByInventory = new(ReferenceEqualityComparer.Instance);
    /// <summary>Slot indices of each inventory, rebuilt when the captured slot list changes.</summary>
    private int[] SlotsOf(IReadOnlyList<SlotAddress> slots,InventoryBase inventory)
    {
        if(!ReferenceEquals(indexedFor,slots))
        {
            slotsByInventory.Clear();
            foreach(var group in Enumerable.Range(0,slots.Count).GroupBy(i=>slots[i].Inventory,ReferenceEqualityComparer.Instance))
                slotsByInventory[(InventoryBase)group.Key!]=group.ToArray();
            indexedFor=slots;
        }
        return slotsByInventory.TryGetValue(inventory,out var indices) ? indices : [];
    }
    public void MoveCompleted(SortMove move)
    {
        if(stage==0) consolidate.MoveCompleted(move);
        else if(stage==2) tidy.MoveCompleted(move);
        else { pass=source=target=0; }
    }
    public void MoveRejected(SortMove move)
    {
        if(stage==0) consolidate.MoveRejected(move);
        else if(stage==2) tidy.MoveRejected(move);
        // Routing already advanced its target index before yielding the candidate.
    }
    public SortMove? Step(IReadOnlyList<SlotAddress> slots,StackState[] states,int checkBudget=8192)
    {
        if(stage==0)
        {
            var move=consolidate.Step(slots,states,checkBudget);
            if(consolidate.Complete) stage=1;
            return move;
        }
        if(stage==2) return tidy.Step(slots,states,checkBudget);
        var watch=Stopwatch.StartNew();
        int checks=0;
        // Prefer merges, then empty space, then swaps that never evict correctly housed items.
        while(checks++<checkBudget && watch.ElapsedMilliseconds<3)
        {
            if(pass==3) { stage=2; return null; }
            if(source==slots.Count) { pass++; source=target=0; continue; }
            if(slots[source].Slot.Empty) { source++; target=0; continue; }
            // Only slots in the source item's home chest can be destinations; visit just those, in slot order.
            var homeSlots=SlotsOf(slots,Home(slots[source].Slot));
            if(target>=homeSlots.Length) { source++; target=0; continue; }
            int from=source, to=homeSlots[target++];
            var src=slots[from]; var dst=slots[to];
            if(from==to) continue;
            // Leave a correctly housed source alone. Misplaced items in a category home must be evacuated.
            if(ReferenceEquals(src.Inventory,Home(src.Slot)) && (pass!=0 || from<to)) continue;
            if(!src.Slot.CanTake() || !dst.Slot.CanHold(src.Slot)) continue;
            if(pass==0)
            {
                if(dst.Slot.Empty || states[from].Identity!=states[to].Identity || states[from].MergeState!=states[to].MergeState || !dst.Slot.CanTakeFrom(src.Slot)) continue;
                int quantity=Math.Min(src.Slot.StackSize,Math.Min(dst.Slot.GetRemainingSlotSpace(src.Slot.Itemstack),dst.Slot.Itemstack.Collectible.GetMergableQuantity(dst.Slot.Itemstack,src.Slot.Itemstack,EnumMergePriority.AutoMerge)));
                if(quantity>0) return new(from,to,quantity,false);
            }
            else if(pass==1)
            {
                if(!dst.Slot.Empty || !dst.Slot.CanTakeFrom(src.Slot)) continue;
                int quantity=Math.Min(src.Slot.StackSize,dst.Slot.GetRemainingSlotSpace(src.Slot.Itemstack));
                if(quantity>0) return new(from,to,quantity,false);
            }
            else
            {
                // Exchange two misplaced stacks that occupy each other's category homes.
                if(destinations!=null && !destinations.Contains(src.Inventory)) continue;
                if(dst.Slot.Empty || ReferenceEquals(dst.Inventory,Home(dst.Slot)) ||
                    !src.Slot.CanTake() || !dst.Slot.CanTake() || !src.Slot.CanHold(dst.Slot)) continue;
                if(src.Slot.StackSize>dst.Slot.MaxSlotStackSize || dst.Slot.StackSize>src.Slot.MaxSlotStackSize) continue;
                return new(from,to,src.Slot.StackSize,true);
            }
        }
        return null;
    }
}
