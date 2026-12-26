using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace ProsperCraft.TidyInventories;

public sealed partial class TidySystem
{
    private sealed class CraftJob
    {
        public required GridRecipe Recipe;
        public required CraftCell?[] Cells;
        /// <summary>The clicked recipe first, then other recipes that make the same item (alternate ingredients).</summary>
        public required List<(GridRecipe Recipe,CraftCell?[] Cells)> Options;
        public bool Partial;
        public bool Alternate;
        public required string Name;
        public bool Max;
        public bool Ready;
        public int Crafts;
        public InventoryBase[] Chests=[];
        public int Skipped;
        public CraftStep? Pending;
        public int ExpectSource, ExpectTarget;
        public long SentAt, NextAt, WaitInventoryUntil;
        public int Moves;
        public int Reopens;
    }
    private CraftJob? craft;
    private long craftClickAt;

    /// <summary>Called by the handbook + button: open nearby storage, then fill the crafting grid for this recipe.</summary>
    internal void BeginCraft(GridRecipe recipe,bool max)
    {
        long now=Environment.TickCount64;
        craftClickAt=now; pauseUntil=0;
        if(tickId==0) return;
        if(job!=null || opening!=null || craft!=null) { Tell("Already working. Use .tidy stop to cancel first."); return; }
        var player=api.World.Player;
        if(player?.WorldData.CurrentGameMode!=EnumGameMode.Survival) { Tell("Crafting from storage works in survival mode."); return; }
        if(player.InventoryManager.MouseItemSlot?.Empty==false) { Tell("Put down the item on your cursor first."); return; }
        CraftCell?[] cells;
        try { cells=CraftPlanner.Layout(recipe); }
        catch(Exception ex) { Tell("Cannot use this recipe: "+ex.Message); return; }
        string name=recipe.Output?.ResolvedItemStack?.GetName() ?? recipe.Output?.Code?.ToShortString() ?? "item";
        var started=new CraftJob { Recipe=recipe,Cells=cells,Name=name,Max=max,Options=RecipeOptions(recipe,cells) };
        craft=started;
        try
        {
            OpenInventoryWindow();
            // The click focuses the handbook/quest book after this handler returns; bring the inventory to the front afterwards.
            api.Event.RegisterCallback(_=>{ if(ReferenceEquals(craft,started)) OpenInventoryWindow(); },100);
            if(!max && CarriedCovers(started))
            {
                started.Ready=true;
                started.WaitInventoryUntil=Environment.TickCount64+config.TimeoutMs;
                Tell($"Filling one {name} from what you carry. Keep your inventory open. Escape cancels.");
                return;
            }
            var candidates=NearbyCandidates();
            opening=new Opening { Candidates=new Queue<InventoryBase>(candidates),Then=(chests,skipped)=>{
                if(!ReferenceEquals(craft,started)) return;
                started.Chests=chests; started.Skipped=skipped; started.Ready=true;
                started.WaitInventoryUntil=Environment.TickCount64+config.TimeoutMs;
                OpenInventoryWindow();
            }};
            Tell((candidates.Length>0 ? $"Opening {candidates.Length} nearby container(s) to {(max ? "fill the most" : "fill one")} {name}" : $"No containers in reach; filling {name} from carried items")+
                ". Keep your inventory open. Escape cancels.");
        }
        catch(Exception ex) { StopCraft("Cannot craft: "+ex.Message); }
    }

    /// <summary>The clicked recipe plus every other loaded grid recipe with the same output, e.g. the copper-chisel
    /// version of a recipe shown with a bronze chisel. Each is filled only as a whole, so the grid always matches one recipe.</summary>
    private List<(GridRecipe Recipe,CraftCell?[] Cells)> RecipeOptions(GridRecipe recipe,CraftCell?[] cells)
    {
        var options=new List<(GridRecipe,CraftCell?[])> { (recipe,cells) };
        try
        {
            var output=recipe.Output?.ResolvedItemStack;
            if(output==null) return options;
            foreach(var other in api.World.GridRecipes)
            {
                if(options.Count>=32) break;
                if(ReferenceEquals(other,recipe) || other.ResolvedIngredients==null || other.Output?.ResolvedItemStack is not { } made) continue;
                if(made.StackSize!=output.StackSize || !made.Equals(api.World,output,GlobalConstants.IgnoredStackAttributes)) continue;
                try { var layout=CraftPlanner.Layout(other); if(CraftPlanner.SamePattern(cells,layout)) options.Add((other,layout)); } catch { }
            }
        }
        catch(Exception ex) { api.Logger.Warning("[Tidy Inventories] Alternate recipe lookup failed: {0}",ex.Message); }
        return options;
    }

    private GuiDialogInventory? InventoryWindow() => api.Gui.LoadedGuis.OfType<GuiDialogInventory>().FirstOrDefault();
    private void OpenInventoryWindow()
    {
        var window=InventoryWindow();
        if(window==null) return;
        if(!window.IsOpened()) window.TryOpen();
        if(window.IsOpened()) api.Gui.RequestFocus(window);
    }

    private void AdvanceCraft()
    {
        var current=craft!;
        if(!current.Ready) return;
        long now=Environment.TickCount64;
        var manager=api.World.Player.InventoryManager;
        if(manager.GetOwnInventory("craftinggrid") is not InventoryBase grid || grid.Count<CraftPlanner.GridSize) { StopCraft("Crafting stopped: no crafting grid."); return; }
        if(InventoryWindow()?.IsOpened()!=true)
        {
            if(current.Moves==0 && current.Pending==null && now<current.WaitInventoryUntil) { status="Waiting for the inventory window…"; return; }
            // Closing the window sends grid items back to the bags; reopen and replan from scratch a couple of times.
            if(current.Reopens<2)
            {
                current.Reopens++; current.Pending=null; current.Crafts=0;
                current.NextAt=now+1000; current.WaitInventoryUntil=now+config.TimeoutMs;
                api.Logger.Notification("[Tidy Inventories] Inventory window closed during crafting; reopening (attempt {0}).",current.Reopens);
                OpenInventoryWindow();
                return;
            }
            StopCraft("Crafting stopped: the inventory window kept closing while the grid filled.");
            return;
        }
        foreach(var chest in current.Chests)
            if(!manager.OpenedInventories.Contains(chest) || !IsChest(chest) || !WithinServerReach(chest))
            { StopCraft("Crafting stopped: a chest closed or went out of reach."); return; }

        if(current.Pending is CraftStep pending)
        {
            if(pending.Source.Slot.StackSize==current.ExpectSource && pending.Target.Slot.StackSize==current.ExpectTarget)
            {
                current.Pending=null; current.Moves++;
                current.NextAt=now+config.CraftIntervalMs;
                status=$"Filling crafting grid: {current.Moves} move(s) confirmed.";
            }
            else if(now-current.SentAt>=config.TimeoutMs)
                StopCraft("Crafting stopped: the server did not confirm a move. Nothing was retried; check the grid and try again.");
            return;
        }
        if(now<current.NextAt || now<pauseUntil || !SafeContext()) return;
        if(current.Moves>=96) { StopCraft("Crafting stopped after 96 moves."); return; }

        var all=current.Chests.Concat(CarriedInventories()).Distinct().ToArray();
        if(all.Any(inv=>inv.PutLocked || inv.TakeLocked || inv.InvNetworkUtil.PauseInventoryUpdates) || grid.PutLocked || grid.TakeLocked) { status="Paused for an inventory lock."; return; }
        var gridSlots=GridSlots(grid);
        var chestSlots=Capture(current.Chests);
        var carried=Capture(CarriedInventories());
        // Use carried items first (bags, then hotbar), then chests; return cleared grid items to carried storage first.
        var sources=carried.Concat(chestSlots).ToList();
        var spill=carried.Concat(chestSlots).ToList();
        if(current.Crafts==0)
        {
            var choice=CraftPlanner.Choose(current.Options.Select(o=>o.Cells).ToList(),gridSlots,sources,spill,current.Max,
                current.Options.Select(o=>(System.Func<ItemStack?[],bool>?)(st=>Accepts(o.Recipe,st))).ToList());
            if(choice.Option<0) { StopCraft("No room to clear the crafting grid. Free a carried slot."); return; }
            (current.Recipe,current.Cells)=current.Options[choice.Option];
            current.Crafts=choice.Crafts; current.Partial=choice.Partial; current.Alternate=choice.Option>0;
            if(choice.Option>0) api.Logger.Notification("[Tidy Inventories] Using alternate recipe option {0} of {1} for {2}{3}.",choice.Option+1,current.Options.Count,current.Name,choice.Partial ? " (partial)" : "");
        }
        var result=CraftPlanner.Next(current.Cells,gridSlots,sources,spill,current.Crafts,current.Partial ? null : Accepts,current.Partial);
        switch(result.Outcome)
        {
            case CraftOutcome.Done:
                craft=null;
                if(result.Missing>0)
                {
                    var names=(result.ShortCells ?? []).Select(i=>current.Cells[i]?.Label).Where(n=>n!=null).Distinct().ToArray();
                    Tell($"Filled what was available for {current.Name}. Still missing: {string.Join(", ",names)}"+
                        (current.Chests.Length==0 && current.Skipped==0 ? " (only carried items were checked)." : $" (checked {current.Chests.Length} container(s))."));
                    return;
                }
                Tell($"Crafting grid ready: {current.Crafts}× {current.Name}"+(current.Alternate ? " using alternate ingredients" : "")+
                    ". Take the result from the output slot"+(current.Max ? " (Shift-click takes them all)." : "."));
                return;
            case CraftOutcome.Impossible:
                StopCraft(result.Reason+(current.Chests.Length==0 && current.Skipped==0 ? " Only carried items were checked." : $" Checked {current.Chests.Length} container(s)."));
                return;
        }
        var step=result.Step!;
        current.ExpectSource=step.Source.Slot.StackSize-step.Quantity;
        current.ExpectTarget=step.Target.Slot.StackSize+step.Quantity;
        current.Pending=step; current.SentAt=now;
        var packet=SortPackets.Move(step.Source,step.Target,step.Quantity);
        var chestInv=IsChest(step.Source.Inventory) ? step.Source.Inventory : IsChest(step.Target.Inventory) ? step.Target.Inventory : null;
        if(config.LogEveryMove) api.Logger.Notification("[Tidy Inventories] Craft move {0}: {1} x{2}, {3}:{4} -> {5}:{6}.",current.Moves+1,step.Clearing ? "clear" : "fill",step.Quantity,
            step.Source.Inventory.ClassName,step.Source.Index,step.Target.Inventory.ClassName,step.Target.Index);
        SortPackets.Send(api.Network,packet,chestInv);
    }

    /// <summary>Ask the game itself whether the planned grid matches the recipe, including named variants and trait rules.</summary>
    private bool Accepts(ItemStack?[] stacks) => Accepts(craft!.Recipe,stacks);
    private bool Accepts(GridRecipe recipe,ItemStack?[] stacks)
    {
        var slots=stacks.Select(s=>(ItemSlot)new DummySlot(s?.Clone())).ToArray();
        try { return recipe.Matches(api.World.Player,api.World,slots,3); }
        catch(Exception ex) { api.Logger.Warning("[Tidy Inventories] Recipe check failed: {0}",ex.Message); return false; }
    }

    private static List<SlotAddress> GridSlots(InventoryBase grid) => Enumerable.Range(0,CraftPlanner.GridSize).Select(i=>new SlotAddress(grid,i,grid[i])).ToList();

    /// <summary>True when bags and hotbar alone can fill one craft of the clicked recipe, so no chests need opening.</summary>
    private bool CarriedCovers(CraftJob job)
    {
        try
        {
            var manager=api.World.Player.InventoryManager;
            if(manager.GetOwnInventory("craftinggrid") is not InventoryBase grid || grid.Count<CraftPlanner.GridSize) return false;
            var gridSlots=GridSlots(grid);
            var carried=Capture(CarriedInventories());
            // Only the clicked recipe counts here. If it falls short, the chests are opened and it gets first pick of
            // everything before any alternate ingredients are considered.
            return CraftPlanner.CanFill(job.Cells,gridSlots,carried,carried,st=>Accepts(job.Recipe,st));
        }
        catch(Exception ex) { api.Logger.Warning("[Tidy Inventories] Carried check failed: {0}",ex.Message); return false; }
    }

    /// <summary>Everything carried, hotbar last so it is used last.</summary>
    private InventoryBase[] CarriedInventories() => CarriedStorage()
        .Concat(new[] { api.World.Player.InventoryManager.GetOwnInventory("hotbar") }.OfType<InventoryBase>()).Distinct().ToArray();

    private void StopCraft(string message)
    {
        craft=null; opening=null;
        Tell(message);
    }
}
