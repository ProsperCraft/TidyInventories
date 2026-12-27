using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace ProsperCraft.TidyInventories;

public sealed partial class TidySystem : ModSystem
{
    private const string HarmonyId = "com.prospercraft.tidyinventories";
    private const string ConfigFile = "prospertidyinventories.json";
    public static TidySystem? Active { get; private set; }
    private ICoreClientAPI api = null!;
    private Harmony? harmony;
    private SortConfig config = new();
    private readonly TransferPacer pacer = new();
    private long tickId;
    private Job? job;
    private long pauseUntil;
    private int skippedSlots;
    private string status = "Idle. Middle-click a backpack, hotbar, or chest slot to sort.";
    private static readonly System.Reflection.FieldInfo ComposerElements = AccessTools.Field(typeof(GuiComposer),"interactiveElements");

    private sealed class Job
    {
        public required InventoryBase[] Inventories;
        public GuiDialog? Dialog;
        public required string[] Keys;
        public required StackState[] Baseline;
        public bool Chests;
        public InventoryBase[] Containers=[];
        public InventoryBase[]? Destinations;
        /// <summary>Give each chest one theme instead of following where most of each item already is.</summary>
        public bool Themed;
        public bool Announced;
        public int Recoveries;
        public ISortPlanner Planner = new SortPlanner();
        public SortMove? Pending;
        public StackState[]? Expected;
        public int Completed;
        public TransferReplies? Replies;
        public readonly HashSet<string> RefusedMoves=[];
        public int Refused;
    }
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;
    public override void StartClientSide(ICoreClientAPI api)
    {
        this.api = api;
        api.Logger.Notification("[Tidy Inventories] {0} loaded.",Mod.Info.Version);
        try { config = api.LoadModConfig<SortConfig>(ConfigFile) ?? new(); }
        catch (Exception ex) { api.Logger.Warning("[Tidy Inventories] Using default settings: {0}",ex.Message); }
        config.Normalize(); api.StoreModConfig(config,ConfigFile);
        Active = this;
        harmony = new Harmony(HarmonyId);
        harmony.Patch(AccessTools.Method(typeof(GuiElementItemSlotGridBase),"OnMouseDownOnElement"),
            prefix:new HarmonyMethod(typeof(TidySystem),nameof(GridMouseDown)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(GuiElementItemSlotGridBase),"OnMouseWheel"),
            prefix:new HarmonyMethod(typeof(TidySystem),nameof(GridMouseWheel)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(InventoryNetworkUtil),"UpdateFromPacket",[typeof(IWorldAccessor),typeof(Packet_InventoryContents)]),
            postfix:new HarmonyMethod(typeof(TidySystem),nameof(ContentsReceived)));
        HandbookPlusButton.Install(harmony,api);
        api.Event.LevelFinalize += Open;
        api.Event.LeaveWorld += Close;
        api.Event.MouseDown += MouseDown;
        api.Event.KeyDown += KeyDown;
        var command = api.ChatCommands.Create("tidy").WithDescription("Tidy Inventories")
            .HandleWith(_=>TextCommandResult.Success("Handbook +: open nearby storage and fill the crafting grid for that recipe (Shift: as many as possible). Middle-click backpack: deposit into open nearby storage; hotbar: main ten slots; chest: group all open chests by category. .tidy nearby: open the chests in reach, give each one a theme (tools, stone, wood and so on), merge part stacks and put your backpack items away. Empty cursor required. Escape or middle-click again stops; other input pauses. Also: .tidy status, .tidy stop, .tidy rate MILLISECONDS, .tidy walls on/off (include chests you cannot see; off by default)."));
        command.BeginSubCommand("status").WithDescription("Sorter status").HandleWith(_=>TextCommandResult.Success(status)).EndSubCommand()
            .BeginSubCommand("nearby").WithDescription("Open the chests in reach, give each one a theme and put backpack items away").HandleWith(_=>BeginNearby()).EndSubCommand()
            .BeginSubCommand("stop").WithDescription("Stop sorting").HandleWith(_=>{ Stop("Stopped."); return TextCommandResult.Success(status); }).EndSubCommand()
            .BeginSubCommand("rate").WithDescription("Minimum pause after a confirmed transfer, 250–5000 milliseconds")
            .WithArgs(api.ChatCommands.Parsers.Int("milliseconds"))
            .HandleWith(args=>{
                int value=(int)args[0];
                if (value<250 || value>5000) return TextCommandResult.Error("Choose 250–5000 ms; 750 ms is the default.");
                Stop("Rate changed."); config.IntervalMs=value; api.StoreModConfig(config,ConfigFile);
                return TextCommandResult.Success($"Minimum quiet interval: {value} ms. Transfers also wait for server state; no catch-up bursts.");
            }).EndSubCommand()
            .BeginSubCommand("walls").WithDescription("Include containers in reach that you cannot see")
            .WithArgs(api.ChatCommands.Parsers.OptionalBool("on"))
            .HandleWith(args=>{
                if(!args.Parsers[0].IsMissing) { config.OpenChestsBehindWalls=(bool)args[0]; api.StoreModConfig(config,ConfigFile); }
                return TextCommandResult.Success(config.OpenChestsBehindWalls ? "Opening every chest in reach, even ones you cannot see. Some servers may not allow this." : "Opening only chests you can see.");
            }).EndSubCommand();
    }
    public static void ContentsReceived(Packet_InventoryContents packet)
    {
        var system=Active;
        if(system?.job?.Replies is { } replies && packet.ClientId==system.api.World.Player.ClientId)
            replies.Received(packet.InventoryId);
    }
    private static string MoveKey(SortMove move,List<SlotAddress> slots,StackState[] before) =>
        System.Text.Json.JsonSerializer.Serialize(new { Source=slots[move.Source].Key,Target=slots[move.Target].Key,
            move.Quantity,move.Swap,BeforeSource=before[move.Source],BeforeTarget=before[move.Target] });
    public static bool GridMouseDown(GuiElementItemSlotGridBase __instance,IInventory ___inventory,ICoreClientAPI api,MouseEvent args)
    {
        if (args.Button != EnumMouseButton.Middle || Active == null || args.Handled) return true;
        // Outside survival the game uses middle-click itself (creative copies the stack), so leave it alone.
        if (Active.api.World?.Player?.WorldData?.CurrentGameMode != EnumGameMode.Survival) return true;
        if (!__instance.Bounds.ParentBounds.PointInside(args.X,args.Y)) return true;
        for(int i=0;i<Math.Min(__instance.SlotBounds.Length,__instance.renderedSlots.Count);i++)
        {
            if (!__instance.SlotBounds[i].PointInside(args.X,args.Y)) continue;
            if (__instance.CanClickSlot?.Invoke(i)==false) return true;
            // Only consume middle-click in a recognized inventory; no global mouse remapping.
            try
            {
                if (___inventory is not InventoryBase inventory || !Active.Recognized(inventory)) return true;
                args.Handled = true;
                Active.Start(inventory,__instance);
            }
            catch(Exception ex) { Active.Stop("Cannot sort: "+ex.Message); Active.api.Logger.Warning("[Tidy Inventories] {0}",ex.ToString()); }
            return false;
        }
        return true;
    }
    private bool Recognized(InventoryBase inv) => inv is InventoryPlayerBackpacks or InventoryPlayerHotbar || inv.ClassName=="xskillshotbar" || IsChest(inv);
    private bool IsChest(InventoryBase inv)
    {
        if (inv is InventoryBasePlayer || inv.GetType().GetInterfaces().Any(t=>t.Name=="ITabbedInventory") || inv.Pos == null) return false;
        if (api.World.BlockAccessor.GetBlockEntity(inv.Pos) is BlockEntityGenericTypedContainer chest)
            return ReferenceEquals(chest.Inventory,inv);
        return false;
    }
    private GuiDialog? FindDialog(GuiElementItemSlotGridBase grid) => api.Gui.OpenedGuis.FirstOrDefault(dialog=>dialog.IsOpened() &&
        dialog.Composers.Values.Any(composer => ComposerElements.GetValue(composer) is Dictionary<string,GuiElement> elements && elements.Values.Any(e=>ReferenceEquals(e,grid))));
    private void Start(InventoryBase clicked,GuiElementItemSlotGridBase grid)
    {
        if (job != null || opening!=null || craft!=null) { Stop("Stopped by middle-click."); return; }
        if (tickId==0 || !SafeContext()) throw new InvalidOperationException("Sort in a focused survival inventory window with an empty cursor.");
        var manager=api.World.Player.InventoryManager;
        var dialog=FindDialog(grid) ?? throw new InvalidOperationException("Inventory window is not available.");
        bool chests=IsChest(clicked);
        bool backpackToChests=clicked is InventoryPlayerBackpacks || clicked.ClassName=="xskillshotbar";
        InventoryBase[] nearby=Array.Empty<InventoryBase>();
        InventoryBase[] selected;
        if(chests)
        {
            selected=manager.OpenedInventories.OfType<InventoryBase>().Where(IsChest)
                .OrderBy(inv=>ReferenceEquals(inv,clicked)?0:1).ThenBy(inv=>inv.InventoryID,StringComparer.Ordinal).ToArray();
            if (!selected.Contains(clicked)) throw new InvalidOperationException("That chest is no longer open.");
        }
        else if(clicked is InventoryPlayerHotbar) selected=[clicked];
        else
        {
            nearby=backpackToChests ? manager.OpenedInventories.OfType<InventoryBase>().Where(IsChest)
                .Where(WithinServerReach)
                .OrderBy(inv=>inv.InventoryID,StringComparer.Ordinal).ToArray() : Array.Empty<InventoryBase>();
            // Put chests first so equal category totals prefer nearby chest storage over carried storage.
            selected=nearby.Concat(CarriedStorage()).Distinct().ToArray();
            chests=nearby.Length>0;
        }
        if(selected.Length==0) throw new InvalidOperationException("No storage inventories selected.");
        var slots=Capture(selected);
        if(slots.Count<2) throw new InvalidOperationException("At least two usable storage slots are needed.");
        CreateJob(selected,dialog,chests,backpackToChests && nearby.Length>0 ? nearby : null);
        Tell($"Sorting {(backpackToChests && nearby.Length>0 ? "backpack into nearby open chest storage, grouped by category" : chests ? selected.Length+" open chest(s), grouping by category majority" : clicked is InventoryPlayerHotbar ? "main hotbar" : "carried storage")}; minimum {config.IntervalMs} ms pause after each confirmed transfer. Middle-click again or Escape to stop; other input pauses briefly.");
    }
    private void CreateJob(InventoryBase[] inventories,GuiDialog? dialog,bool chests,InventoryBase[]? destinations,bool themed=false)
    {
        if(inventories.Length==0) throw new InvalidOperationException("No inventories selected.");
        var slots=Capture(inventories);
        if(slots.Count<2) throw new InvalidOperationException("At least two usable storage slots are needed.");
        job=new Job { Inventories=inventories,Dialog=dialog,Chests=chests,Containers=inventories.Where(IsChest).ToArray(),
            Destinations=destinations,Themed=themed,Keys=slots.Select(s=>s.Key).ToArray(),Baseline=Read(slots),
            Planner=themed ? new ThemePlanner(slots,destinations!) : chests ? new ChestPlanner(slots,destinations) : new SortPlanner() };
    }
    private void Replan(Job current,List<SlotAddress> slots,string reason)
    {
        current.Keys=slots.Select(s=>s.Key).ToArray(); current.Baseline=Read(slots);
        current.Planner=current.Themed ? new ThemePlanner(slots,current.Destinations!,(current.Planner as ThemePlanner)?.Roles) : current.Chests ? new ChestPlanner(slots,current.Destinations) : new SortPlanner();
        pauseUntil=Environment.TickCount64+Math.Max(1000,config.IntervalMs);
        status=reason+"; continuing after a quiet interval.";
        api.Logger.Notification("[Tidy Inventories] {0}",status);
    }
    private List<SlotAddress> Capture(InventoryBase[] inventories,bool observePending=false)
    {
        skippedSlots=0;
        var result=new List<SlotAddress>();
        var unique=new HashSet<ItemSlot>(ReferenceEqualityComparer.Instance);
        foreach(var inv in inventories)
        {
            if (!observePending && (inv.PutLocked || inv.TakeLocked || inv.InvNetworkUtil.PauseInventoryUpdates)) throw new InvalidOperationException("An inventory is locked or being dragged.");
            int begin=0, count=inv.Count;
            if(inv is InventoryPlayerBackpacks bags)
            {
                // Never enumerate the patched Count's phantom extra slots. Extra storage uses its own canonical inventory ID.
                begin=bags.bagSlots.Length;
                count=begin+bags.bagInv.Count;
            }
            if(inv is InventoryPlayerHotbar) count=Math.Min(count,10); // Leave skill/offhand slots alone.
            for(int index=begin;index<count;index++)
            {
                var slot=inv[index];
                if (slot==null || !ReferenceEquals(slot.Inventory,inv) || !unique.Add(slot)) { skippedSlots++; continue; }
                if (slot is ItemSlotBackpack || slot is ItemSlotOutput || slot is ItemSlotCreative) continue;
                result.Add(new(inv,index,slot));
            }
        }
        return result;
    }
    public static int TransferGuard(int slots) => 1024+8*slots;
    /// <summary>Bags plus XSkills' extra storage, when present. The hotbar is separate.</summary>
    private InventoryBase[] CarriedStorage()
    {
        var manager=api.World.Player.InventoryManager;
        return new[] { manager.GetOwnInventory("backpack") as InventoryBase,manager.GetOwnInventory("xskillshotbar") as InventoryBase }
            .OfType<InventoryBase>().Distinct().ToArray();
    }
    private static StackState[] Read(List<SlotAddress> slots) => slots.Select(s=>StackState.Read(s.Slot)).ToArray();
    private bool SafeContext() => api.World?.Player?.Entity is { Alive:true } && !api.IsGamePaused &&
        api.World is ClientMain { Platform.IsFocused:true } && api.World.Player.WorldData.CurrentGameMode==EnumGameMode.Survival &&
        api.World.Player.InventoryManager.MouseItemSlot?.Empty==true && !api.Input.MouseButton.Left && !api.Input.MouseButton.Right;
    private void Tick(float dt)
    {
        if(opening!=null) { try { AdvanceOpening(); } catch(Exception ex) { Stop("Opening stopped: "+ex.Message); } return; }
        if(craft!=null)
        {
            try { AdvanceCraft(); }
            catch(Exception ex) { StopCraft("Crafting stopped: "+ex.Message); api.Logger.Warning("[Tidy Inventories] {0}",ex.ToString()); }
            return;
        }
        if(job==null) return;
        try { Advance(); }
        catch(Exception ex) { Stop("Sorting stopped: "+ex.Message); api.Logger.Warning("[Tidy Inventories] {0}",ex.ToString()); }
    }
    private void Advance()
    {
        var current=job!;
        long now=Environment.TickCount64;
        var manager=api.World.Player.InventoryManager;
        if(current.Dialog!=null && !current.Dialog.IsOpened()) { Stop("Sorting stopped: inventory window closed."); return; }
        foreach(var inv in current.Inventories)
        {
            if(!manager.Inventories.TryGetValue(inv.InventoryID,out var registered) || !ReferenceEquals(inv,registered)) { Stop("Sorting stopped: inventory replaced."); return; }
            if(current.Containers.Contains(inv) && (!manager.OpenedInventories.Contains(inv) || !IsChest(inv) || !WithinServerReach(inv)))
            { Stop("Sorting stopped: a selected chest closed or went out of reach."); return; }
        }
        if(current.Pending==null && (!SafeContext() || now<pauseUntil || current.Inventories.Any(inv=>inv.PutLocked || inv.TakeLocked || inv.InvNetworkUtil.PauseInventoryUpdates)))
        { status="Paused for input, focus, or an inventory lock; resumes automatically."; return; }
        var slots=Capture(current.Inventories,current.Pending!=null);
        if(!slots.Select(s=>s.Key).SequenceEqual(current.Keys))
        {
            if(current.Pending!=null) { Stop("Sorting stopped: slot layout changed during a transfer."); return; }
            Replan(current,slots,"Slot layout refreshed"); return;
        }
        var state=Read(slots);
        if(current.Pending is SortMove pending)
        {
            var observation=TransferObserver.Observe(state,current.Baseline,current.Expected!);
            if(observation==TransferObservation.Conflict)
            {
                // Let outstanding source/target updates settle before planning from fresh state.
                if(now-pacer.SentAt<config.TimeoutMs) { status="Waiting for inventory changes to settle…"; return; }
                pacer.Cancel(now,config.TimeoutMs);
                current.Pending=null; current.Expected=null;
                if(++current.Recoveries>3) { Stop("Sorting stopped: inventory keeps changing. Close shared chests and retry."); return; }
                Replan(current,slots,"Inventory resynchronized"); return;
            }
            if(observation==TransferObservation.Confirmed)
            {
                pacer.Confirmed(now,config.IntervalMs);
                current.Completed++; current.Planner.MoveCompleted(pending);
                current.Baseline=state; current.Pending=null; current.Expected=null;
                status=$"Sorting: {current.Completed} transfers confirmed.";
                // Only a runaway guard: a full sort needs about one or two transfers per slot, however many chests there are.
                if(current.Completed>=TransferGuard(slots.Count)) Stop($"Sorting stopped after {current.Completed} transfers without finishing. Start it again to continue.");
            }
            else if(now-pacer.SentAt>=config.TimeoutMs)
            {
                if(current.Replies?.Refused(state,current.Baseline)==true)
                {
                    current.RefusedMoves.Add(MoveKey(pending,slots,current.Baseline));
                    current.Refused++;
                    current.Pending=null; current.Expected=null; current.Replies=null;
                    pacer.Confirmed(now,config.IntervalMs);
                    current.Planner.MoveRejected(pending);
                    Tell("Server declined a transfer; skipping it and continuing sorting.");
                    if(current.Refused>=32) Stop("Sorting stopped: server declined 32 transfers. Reopen storage and check access/stack restrictions.");
                    return;
                }
                string detail=TransferObserver.Describe(pending,state,current.Baseline,current.Expected!);
                api.Logger.Warning("[Tidy Inventories] Transfer timed out after {0} ms: {1}:{2} -> {3}:{4}; {5}; source/target locks={6}/{7}, updates paused={8}/{9}.",
                    now-pacer.SentAt,slots[pending.Source].Inventory.ClassName,slots[pending.Source].Index,
                    slots[pending.Target].Inventory.ClassName,slots[pending.Target].Index,detail,
                    slots[pending.Source].Inventory.TakeLocked,slots[pending.Target].Inventory.PutLocked,
                    slots[pending.Source].Inventory.InvNetworkUtil.PauseInventoryUpdates,slots[pending.Target].Inventory.InvNetworkUtil.PauseInventoryUpdates);
                Stop("Sorting stopped: no matching server update ("+detail+"). No automatic retries; reopen inventories and try again.");
            }
            return;
        }
        if(!SafeContext() || now<pauseUntil) { status="Paused for input, focus, or cursor use; resumes automatically."; return; }
        if(!state.Zip(current.Baseline).All(pair=>pair.First.Same(pair.Second))) { Replan(current,slots,"Contents refreshed"); return; }
        if(!pacer.Ready(now)) return;
        var move=current.Planner.Step(slots,state);
        if(move==null)
        {
            if(current.Planner is ThemePlanner { Planned:>20 } planned && !current.Announced)
            {
                current.Announced=true;
                Tell($"Part stacks merged. {planned.Planned} moves to go, about {Math.Max(1,(int)Math.Ceiling(planned.Planned*(config.IntervalMs+150)/60000.0))} minute(s). Stay close; Escape stops.");
            }
            if(current.Planner.Complete)
            {
                int count=current.Completed;
                if(current.Planner is ThemePlanner themes) { job=null; TellThemes(themes,slots,count,current.Refused); return; }
                string detail=current.Planner is ChestPlanner chestPlanner ? chestPlanner.Remaining(slots) : "Slot restrictions may limit ordering.";
                job=null; Tell($"Sort finished: {count} transfers confirmed. {detail} {skippedSlots} unavailable/aliased slot(s) skipped; {current.Refused} transfer(s) declined by server.");
                api.Logger.Notification("[Tidy Inventories] {0}",detail);
            }
            return;
        }
        if(current.RefusedMoves.Contains(MoveKey(move,slots,state))) { current.Planner.MoveRejected(move); return; }
        // No local inventory edits, simulated clicks, cursor shuffling, or dropped items.
        var packet=SortPackets.Create(move,slots);
        if(config.LogEveryMove) api.Logger.Notification("[Tidy Inventories] Request {0}: {1} x{2}, {3}:{4} -> {5}:{6}; before {7}/{8}, expected {9}/{10}.",
            current.Completed+1,move.Swap ? "swap" : "move",move.Quantity,
            slots[move.Source].Inventory.ClassName,slots[move.Source].Index,slots[move.Target].Inventory.ClassName,slots[move.Target].Index,
            state[move.Source].Quantity,state[move.Target].Quantity,move.Expected(state)[move.Source].Quantity,move.Expected(state)[move.Target].Quantity);
        current.Pending=move; current.Expected=move.Expected(state); pacer.Sent(now,config.IntervalMs);
        current.Replies=new(slots[move.Source].Inventory.InventoryID,slots[move.Target].Inventory.InventoryID);
        var chest=IsChest(slots[move.Target].Inventory) ? slots[move.Target].Inventory : IsChest(slots[move.Source].Inventory) ? slots[move.Source].Inventory : null;
        SortPackets.Send(api.Network,packet,chest);
    }
    private void TellThemes(ThemePlanner themes,List<SlotAddress> slots,int moves,int refused)
    {
        var report=themes.Report(slots).OrderByDescending(r=>r.Chest.Pos?.Y ?? 0).ThenBy(r=>r.Chest.Pos?.X ?? 0).ThenBy(r=>r.Chest.Pos?.Z ?? 0).ToArray();
        string extra=(themes.NoRoom>0 ? $" {themes.NoRoom} backpack stack(s) did not fit." : "")+(refused>0 ? $" The server declined {refused} move(s)." : "");
        Tell($"Done: {report.Length} chest(s) sorted with {moves} moves.{extra}");
        var spawn=api.World.DefaultSpawnPosition?.AsBlockPos;
        foreach(var (chest,text) in report.Take(20))
            api.ShowChatMessage(chest.Pos==null ? "  "+text : $"  {chest.Pos.X-(spawn?.X ?? 0)}, {chest.Pos.Y}, {chest.Pos.Z-(spawn?.Z ?? 0)}: {text}");
        if(report.Length>20) api.ShowChatMessage($"  and {report.Length-20} more.");
        foreach(var (chest,text) in report) api.Logger.Notification("[Tidy Inventories] {0}: {1}",chest.InventoryID,text);
    }
    private void MouseDown(MouseEvent args)
    {
        // The handbook + click itself must not pause the job it just started.
        if(args.Button!=EnumMouseButton.Middle && Environment.TickCount64-craftClickAt>500) pauseUntil=Environment.TickCount64+1500;
    }
    private void KeyDown(KeyEvent args) { if(args.KeyCode==(int)GlKeys.Escape) Stop("Stopped by Escape."); else pauseUntil=Environment.TickCount64+1500; }
    public static void GridMouseWheel() { if(Active!=null) Active.pauseUntil=Environment.TickCount64+1500; }
    private void Tell(string message) { status=message; api.ShowChatMessage("[Tidy] "+message); api.Logger.Notification("[Tidy Inventories] {0}",message); }
    private void Stop(string message)
    {
        bool wasActive=job!=null || opening!=null || craft!=null;
        opening=null; craft=null;
        job=null; pacer.Cancel(Environment.TickCount64,config.TimeoutMs);
        if(wasActive || message.StartsWith("Cannot sort:")) Tell(message); else status=message;
    }
    private void Open() { Close(); tickId=api.Event.RegisterGameTickListener(Tick,100); }
    private void Close()
    {
        opening=null; craft=null;
        job=null; pacer.Cancel(Environment.TickCount64,config.TimeoutMs);
        if(tickId!=0) api.Event.UnregisterGameTickListener(tickId);
        tickId=0;
    }
    public override void Dispose()
    {
        if(api!=null)
        {
            api.Event.LevelFinalize-=Open; api.Event.LeaveWorld-=Close;
            api.Event.MouseDown-=MouseDown; api.Event.KeyDown-=KeyDown;
            Close();
        }
        harmony?.UnpatchAll(HarmonyId);
        HandbookPlusButton.Dispose();
        if(ReferenceEquals(Active,this)) Active=null;
        base.Dispose();
    }
}
