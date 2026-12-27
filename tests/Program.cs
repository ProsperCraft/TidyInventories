using HarmonyLib;
using ProsperCraft.TidyInventories;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Common;

// "old" runs everything but themed sorting, "themes N" only themed sorting with random seed N; no argument runs all.
string part=args.Length>0 ? args[0] : ""; int seed=args.Length>1 ? int.Parse(args[1]) : 60;
int checks=0;
void Check(bool value,string message) { checks++; if(!value) throw new Exception(message); }
var items=Enumerable.Range(1,256).Select(i=>new TestItem { ItemId=i, Code=new AssetLocation($"game:test{i:D3}"),MaxStackSize=64 }).ToArray();
List<SlotAddress> Slots(params TestInventory[] inventories) => inventories.SelectMany(inv=>Enumerable.Range(0,inv.Count).Select(i=>new SlotAddress(inv,i,inv[i]))).ToList();
StackState[] Read(List<SlotAddress> slots) => slots.Select(s=>StackState.Read(s.Slot)).ToArray();
string Totals(List<SlotAddress> slots) => string.Join(";",Read(slots).Where(s=>s.Quantity>0).GroupBy(s=>s.Identity).OrderBy(g=>g.Key).Select(g=>$"{g.Key}:{g.Sum(s=>s.Quantity)}"));
int Run(List<SlotAddress> slots,bool sorted=true,ISortPlanner? supplied=null,int budget=97)
{
    string conserved=Totals(slots);
    var planner=supplied ?? new SortPlanner();
    int moves=0,steps=0;
    while(!planner.Complete)
    {
        Check(++steps<20000,"planner terminates");
        var before=Read(slots);
        var move=planner.Step(slots,before,budget); // By default force planning across ticks.
        Check(Read(slots).Zip(before).All(p=>p.First.Same(p.Second)),"planning does not mutate slots");
        if(move==null) continue;
        Check(++moves<2000,"bounded move count");
        var packet=(Packet_Client)SortPackets.Create(move,slots);
        Check(Read(slots).Zip(before).All(p=>p.First.Same(p.Second)),"packet construction does not predict local transfers");
        var source=slots[move.Source]; var target=slots[move.Target];
        if(move.Swap)
        {
            Check(packet.Id==9 && packet.Flipitemstacks.SourceSlot==source.Index && packet.Flipitemstacks.TargetSlot==target.Index && packet.Flipitemstacks.SourceInventoryId==source.Inventory.InventoryID && packet.Flipitemstacks.TargetInventoryId==target.Inventory.InventoryID,"native swap packet canonical addresses");
            Check(target.Slot.TryFlipWith(source.Slot),"real game swap accepted");
        }
        else
        {
            Check(packet.Id==8 && packet.MoveItemstack.Quantity==move.Quantity && packet.MoveItemstack.SourceInventoryId==source.Inventory.InventoryID && packet.MoveItemstack.TargetInventoryId==target.Inventory.InventoryID,"move packet quantity and cross-inventory addresses");
            var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,move.Quantity);
            source.Slot.TryPutInto(target.Slot,ref op);
            Check(op.MovedQuantity==move.Quantity,"real game merge quantity");
        }
        Check(Read(slots).Zip(move.Expected(before)).All(p=>p.First.Same(p.Second)),"server-style result matches expected state");
        Check(Totals(slots)==conserved,"item quantities and metadata conserved");
        planner.MoveCompleted(move);
    }
    if(sorted)
    {
        var result=Read(slots);
        Check(result.Zip(result.Skip(1)).All(p=>StackState.Compare(p.First,p.Second)<=0),"global ordering and empty slots last");
        foreach(var group in result.Where(s=>s.Quantity>0).GroupBy(s=>s.Identity))
            Check(group.Count(s=>s.Quantity<64)<=1,"one partial stack per mergeable type");
    }
    return moves;
}
var a=new TestInventory(6,"chest-a"); var b=new TestInventory(6,"chest-b");
a[0].Itemstack=new(items[2],12); a[2].Itemstack=new(items[0],60); a[4].Itemstack=new(items[1],64);
b[0].Itemstack=new(items[0],30); b[1].Itemstack=new(items[2],20); b[5].Itemstack=new(items[1],8);
Run(Slots(a,b));
Check(a.Count(s=>!s.Empty)==5 && b.All(s=>s.Empty),"consolidation fills first chest and frees second");
var full=new TestInventory(200,"chest-full");
for(int i=0;i<200;i++) full[i].Itemstack=new(items[199-i],1);
Check(Run(Slots(full))<=199,"full reverse inventory sorts with at most n-1 swaps and no scratch slot");
var random=new Random(723);
for(int round=0;round<25;round++)
{
    var inv=new TestInventory(40,"random-"+round);
    for(int i=0;i<40;i++) if(random.Next(4)!=0) inv[i].Itemstack=new(items[random.Next(8)],random.Next(1,65));
    Run(Slots(inv));
}
var meta=new TestInventory(4,"metadata-1");
meta[0].Itemstack=new(items[0],20); meta[0].Itemstack.Attributes.SetInt("durability",5);
meta[1].Itemstack=new(items[0],20); meta[1].Itemstack.Attributes.SetInt("durability",10);
Run(Slots(meta));
Check(meta.Count(s=>!s.Empty)==2,"different durability stacks never merged");
var volatileInv=new TestInventory(2,"volatile-1");
volatileInv[0].Itemstack=new(items[0],10); volatileInv[1].Itemstack=new(items[0],10);
volatileInv[0].Itemstack.Attributes.SetInt("temperature",100); volatileInv[1].Itemstack.Attributes.SetInt("temperature",20);
var volatileStates=Read(Slots(volatileInv));
Check(volatileStates[0].Same(volatileStates[1]) && volatileStates[0].MergeState!=volatileStates[1].MergeState,"temperature does not reorder or falsely authorize merge");
Check(Run(Slots(volatileInv),false)==0,"different temperature metadata is kept separate");
var restrict=new TestInventory(3,"restricted-1");
restrict[0]=new RestrictedSlot(restrict,items[2].Code.ToString());
restrict[0].Itemstack=new(items[2],1); restrict[1].Itemstack=new(items[1],2); restrict[2].Itemstack=new(items[0],3);
Run(Slots(restrict),false);
Check(restrict[0].Itemstack.Collectible==items[2] && restrict[1].Itemstack.Collectible==items[0],"restricted slot preserved while remaining slots sort");
var limited=new TestInventory(2,"limited-1");
limited[0].MaxSlotStackSize=8; limited[0].Itemstack=new(items[0],5); limited[1].Itemstack=new(items[0],15);
Run(Slots(limited),false);
Check(limited[0].StackSize==8 && limited[1].StackSize==12,"slot capacity obeyed without partial swap");

var beforeUpdate=new[] { new StackState("a","a",10),new StackState("a","a",20),new StackState("b","b",1) };
var expectedUpdate=new SortMove(1,0,20,false).Expected(beforeUpdate);
Check(TransferObserver.Observe(beforeUpdate,beforeUpdate,expectedUpdate)==TransferObservation.Waiting,"unchanged server state never confirms a request");
var partialUpdate=(StackState[])beforeUpdate.Clone(); partialUpdate[0]=expectedUpdate[0];
Check(TransferObserver.Observe(partialUpdate,beforeUpdate,expectedUpdate)==TransferObservation.Waiting,"split inventory updates wait for both slots");
Check(TransferObserver.Describe(new(1,0,20,false),partialUpdate,beforeUpdate,expectedUpdate)=="source 20 to 20 (expected 0; unchanged), target 10 to 30 (expected 30; confirmed)","timeout identifies missing source update without chat markup");
var replies=new TransferReplies("source","target");
Check(!replies.Refused(beforeUpdate,beforeUpdate),"timeout alone cannot establish refusal");
replies.Received("unrelated"); replies.Received("source");
Check(!replies.Refused(beforeUpdate,beforeUpdate),"one inventory snapshot cannot establish cross-inventory refusal");
replies.Received("target");
Check(replies.Refused(beforeUpdate,beforeUpdate),"both unchanged full snapshots establish refusal");
Check(!replies.Refused(partialUpdate,beforeUpdate) && !replies.Refused(expectedUpdate,beforeUpdate),"partial and completed moves are never skipped as refused");
var sameReplies=new TransferReplies("chest","chest"); sameReplies.Received("chest");
Check(sameReplies.Refused(beforeUpdate,beforeUpdate),"same chest needs only its own full snapshot");
Check(TransferObserver.Observe(expectedUpdate,beforeUpdate,expectedUpdate)==TransferObservation.Confirmed,"complete expected update confirms");
partialUpdate[2]=partialUpdate[2] with { Quantity=2 };
Check(TransferObserver.Observe(partialUpdate,beforeUpdate,expectedUpdate)==TransferObservation.Conflict,"other player's concurrent transfer stops the job");
partialUpdate=(StackState[])beforeUpdate.Clone(); partialUpdate[0]=partialUpdate[0] with { Quantity=15 };
Check(TransferObserver.Observe(partialUpdate,beforeUpdate,expectedUpdate)==TransferObservation.Conflict,"server partial or altered transfer stops the job");
Check(TransferObserver.Observe([],beforeUpdate,expectedUpdate)==TransferObservation.Conflict,"slot removal stops the job");

var flax=new TestItem { ItemId=300,Code=new AssetLocation("game:seeds-flax"),MaxStackSize=64 };
var rye=new TestItem { ItemId=301,Code=new AssetLocation("game:seeds-rye"),MaxStackSize=64 };
var copper=new TestItem { ItemId=302,Code=new AssetLocation("game:ingot-copper"),MaxStackSize=64 };
var tin=new TestItem { ItemId=303,Code=new AssetLocation("game:ingot-tin"),MaxStackSize=64 };
void ChestRun(params TestInventory[] chests)
{
    var slots=Slots(chests);
    Run(slots,false,new ChestPlanner(slots));
    foreach(var chest in chests)
    {
        var state=Read(Slots(chest));
        Check(state.Zip(state.Skip(1)).All(p=>StackState.Compare(p.First,p.Second,true)<=0),"each ordinary chest grouped by kind and alphabetized without undoing category homes");
    }
}
var seedHome=new TestInventory(4,"chest-seeds"); var metalHome=new TestInventory(4,"chest-metals");
seedHome[0].Itemstack=new(flax,50); seedHome[1].Itemstack=new(copper,2);
metalHome[0].Itemstack=new(rye,3); metalHome[1].Itemstack=new(copper,40); metalHome[2].Itemstack=new(tin,20);
ChestRun(metalHome,seedHome);
Check(seedHome.Where(s=>!s.Empty).All(s=>ChestPlanner.Category(s.Itemstack).EndsWith(":seeds")),"different seed varieties gather in majority chest even when another chest clicked");
Check(metalHome.Where(s=>!s.Empty).All(s=>ChestPlanner.Category(s.Itemstack).EndsWith(":ingot")),"metal stragglers return home and final ordering preserves chest roles");
Check(new ChestPlanner(Slots(metalHome,seedHome))!=null && Run(Slots(metalHome,seedHome),false,new ChestPlanner(Slots(metalHome,seedHome)))==0,"second click is stable with no unnecessary traffic");
var fullSeeds=new TestInventory(2,"chest-fullseeds"); var fullMetal=new TestInventory(2,"chest-fullmetal");
fullSeeds[0].Itemstack=new(flax,60); fullSeeds[1].Itemstack=new(tin,1);
fullMetal[0].Itemstack=new(copper,60); fullMetal[1].Itemstack=new(rye,1);
ChestRun(fullMetal,fullSeeds);
Check(fullSeeds.All(s=>ChestPlanner.Category(s.Itemstack).EndsWith(":seeds")) && fullMetal.All(s=>ChestPlanner.Category(s.Itemstack).EndsWith(":ingot")),"full chests exchange stragglers without scratch space");
var overflowHome=new TestInventory(1,"chest-overflowhome"); var overflowOther=new TestInventory(2,"chest-overflowother");
overflowHome[0].Itemstack=new(flax,60); overflowOther[0].Itemstack=new(flax,10); overflowOther[1].Itemstack=new(rye,3);
ChestRun(overflowHome,overflowOther);
Check(overflowHome[0].StackSize==64 && overflowOther.Sum(s=>s.StackSize)==9,"full destination retains overflow elsewhere and preserves all items");
var tieA=new TestInventory(2,"chest-tiea"); var tieB=new TestInventory(2,"chest-tieb");
tieA[0].Itemstack=new(flax,3); tieB[0].Itemstack=new(rye,3);
ChestRun(tieB,tieA);
Check(tieA.All(s=>s.Empty) && tieB.All(s=>!s.Empty),"equal category totals favor clicked-first chest");
var weightedA=new TestInventory(4,"chest-weighteda"); var weightedB=new TestInventory(4,"chest-weightedb");
weightedA[0].Itemstack=new(flax,10);
weightedB[0].Itemstack=new(flax,1); weightedB[1].Itemstack=new(rye,1); weightedB[2].Itemstack=new(flax,1);
ChestRun(weightedB,weightedA);
Check(weightedB.All(s=>s.Empty),"majority counts items rather than occupied slots and freezes before consolidation");
Check(ChestPlanner.Category(new ItemStack(flax))==ChestPlanner.Category(new ItemStack(new TestItem { ItemId=400,Code=new AssetLocation("other:seeds-flax") })),"seed categories cross mod domains");
for(int round=0;round<20;round++)
{
    var chests=Enumerable.Range(0,3).Select(i=>new TestInventory(10,$"chest-random{round}_{i}")).ToArray();
    var kinds=new[] { flax,rye,copper,tin };
    foreach(var chest in chests) for(int i=0;i<chest.Count;i++) if(random.Next(5)!=0) chest[i].Itemstack=new(kinds[random.Next(4)],random.Next(1,65));
    ChestRun(chests);
}

var constrained=new TestInventory(2,"chest-constrained"); var loose=new TestInventory(2,"chest-loose");
constrained[0].Itemstack=new(flax,50); constrained[1]=new RestrictedSlot(constrained,copper.Code.ToString());
loose[0].Itemstack=new(rye,4);
var constrainedSlots=Slots(constrained,loose);
Run(constrainedSlots,false,new ChestPlanner(constrainedSlots));
Check(constrained[1].Empty && loose.Sum(s=>s.StackSize)==4,"category routing respects incompatible destination slots");
var roomy=new TestInventory(3,"chest-roomy"); var blocked=new TestInventory(3,"chest-blocked");
roomy[0].Itemstack=new(flax,30); roomy[1].Itemstack=new(tin,1); roomy[2].Itemstack=new(rye,60);
blocked[0].Itemstack=new(copper,60); blocked[1].Itemstack=new(flax,20); blocked[2].Itemstack=new(tin,60);
ChestRun(blocked,roomy);
Check(roomy.Where(s=>!s.Empty).All(s=>ChestPlanner.Category(s.Itemstack!).EndsWith(":seeds")),"routing frees and uses space after swaps and merges");

var sandstone=new TestItem { ItemId=410,Code=new AssetLocation("game:rock-sandstone"),MaxStackSize=64 };
var granite=new TestItem { ItemId=411,Code=new AssetLocation("game:rock-granite"),MaxStackSize=64 };
var sandstoneBrick=new TestItem { ItemId=412,Code=new AssetLocation("game:stonebricks-sandstone"),MaxStackSize=64 };
var modSeed=new TestItem { ItemId=413,Code=new AssetLocation("grassroots:seeds-hindukush"),MaxStackSize=64 };
var stoneChest=new TestInventory(6,"chest-sandstone"); var graniteChest=new TestInventory(6,"chest-granite");
var seedsChest=new TestInventory(6,"chest-allseeds"); var strays=new TestInventory(6,"chest-strays");
stoneChest[0].Itemstack=new(sandstone,30); graniteChest[0].Itemstack=new(granite,64);
seedsChest[0].Itemstack=new(flax,40);
strays[0].Itemstack=new(sandstone,10); strays[1].Itemstack=new(sandstoneBrick,4); strays[2].Itemstack=new(modSeed,3); strays[3].Itemstack=new(rye,2);
ChestRun(strays,graniteChest,stoneChest,seedsChest);
Check(strays.All(s=>s.Empty),"empty destination slots receive sandstone and cross-mod seed stragglers");
Check(stoneChest.Sum(s=>s.StackSize)==44 && graniteChest.Sum(s=>s.StackSize)==64,"sandstone not outvoted by unrelated granite");
Check(seedsChest.Sum(s=>s.StackSize)==45,"all seed varieties route to shared seed home");
Check(ChestPlanner.Category(new ItemStack(sandstone))!=ChestPlanner.Category(new ItemStack(granite)),"stone materials remain distinct");
var overflowPlan=new ChestPlanner(Slots(overflowHome,overflowOther));
Check(overflowPlan.Remaining(Slots(overflowHome,overflowOther)).Contains("remain outside"),"leftover report does not claim complete consolidation");

var pacer=new TransferPacer();
var temporal=new TestItem { ItemId=430,Code=new AssetLocation("game:gear-temporal"),MaxStackSize=64 };
var plantChest=new TestInventory(3,"chest-plant"); var gearChest=new TestInventory(3,"chest-gear");
plantChest[0].Itemstack=new(flax,30); plantChest[1].Itemstack=new(temporal,1);
gearChest[0].Itemstack=new(temporal,10); gearChest[1].Itemstack=new(rye,2);
var evacuationSlots=Slots(plantChest,gearChest); Run(evacuationSlots,false,new ChestPlanner(evacuationSlots));
Check(plantChest.Where(s=>!s.Empty).All(s=>ChestPlanner.Category(s.Itemstack!).EndsWith(":seeds")),"unrelated temporal gear is evacuated from seed chest");
Check(gearChest.Where(s=>!s.Empty).All(s=>ChestPlanner.Category(s.Itemstack!)==ChestPlanner.Category(temporalStack())),"seed stragglers leave gear chest");
ItemStack temporalStack() => new(temporal);
var treeSeed=new TestItem { ItemId=420,Code=new AssetLocation("game:treeseed-oak"),MaxStackSize=64 };
var ordinarySeeds=new TestInventory(4,"chest-ordinary-seeds"); var treeDedicated=new TestInventory(4,"chest-tree-seeds"); var treeStrays=new TestInventory(4,"chest-tree-strays");
ordinarySeeds[0].Itemstack=new(flax,40); treeDedicated[0].Itemstack=new(treeSeed,64); treeStrays[0].Itemstack=new(treeSeed,5); treeStrays[1].Itemstack=new(rye,2);
var treeSlots=Slots(treeStrays,ordinarySeeds,treeDedicated); Run(treeSlots,false,new ChestPlanner(treeSlots));
Check(treeDedicated.Sum(s=>s.StackSize)==69,"tree seeds join an already full tree-seed chest");
Check(ordinarySeeds.Sum(s=>s.StackSize)==42 && treeStrays.All(s=>s.Empty),"tree seed routing leaves ordinary seed home intact");
var noTreeHome=new TestInventory(3,"chest-no-tree-home"); var mixedSeeds=new TestInventory(3,"chest-mixed-seeds");
noTreeHome[0].Itemstack=new(treeSeed,12); mixedSeeds[0].Itemstack=new(flax,40);
var noTreeSlots=Slots(noTreeHome,mixedSeeds); Run(noTreeSlots,false,new ChestPlanner(noTreeSlots));
Check(mixedSeeds.Sum(s=>s.StackSize)==52,"tree seeds join ordinary seeds when no dedicated tree-seed chest exists");
var malformed=new TestInventory(2,"malformed-attributes");
malformed[0].Itemstack=new(flax,3); malformed[0].Itemstack.Attributes.SetString("mod text", "quoted \"value\"");
malformed[1].Itemstack=new(flax,2); malformed[1].Itemstack.Attributes.SetString("mod text", "quoted \"value\"");
var malformedStates=Read(Slots(malformed));
Check(malformedStates[0].Identity==malformedStates[1].Identity,"malformed mod attribute text is safely treated as opaque identity");
Check(Run(Slots(malformed),false)==1,"malformed attributes do not abort sorting");
Check(pacer.Ready(0),"initial send allowed"); pacer.Sent(1000,750);
Check(!pacer.Ready(99999),"no second in-flight request regardless of elapsed time");
pacer.Confirmed(1300,750);
Check(!pacer.Ready(2049) && pacer.Ready(2050),"quiet interval measured after confirmation");
pacer.Sent(2100,750); pacer.Cancel(2200,6000);
Check(!pacer.Ready(8099) && pacer.Ready(8100),"cancellation/repeated clicks cannot bypass outstanding request quarantine");
pacer.Cancel(2300,6000); Check(!pacer.Ready(8099),"repeated cancellation retains quarantine");
pacer.Sent(9000,750); pacer.Confirmed(12000,750);
Check(!pacer.Ready(14999) && pacer.Ready(15000),"latency slows the next request, never catches up");
var config=new SortConfig { IntervalMs=1,TimeoutMs=1 }; config.Normalize();
Check(config.IntervalMs==250 && config.TimeoutMs==4000,"configuration cannot enable unbounded rate");

// Carried contents are sources, never category homes, even when they outnumber chest contents.
var depositBag=new TestInventory(5,"backpack-deposit");
var depositSeeds=new TestInventory(5,"chest-depositseeds");
var depositMetals=new TestInventory(5,"chest-depositmetals");
depositBag[0].Itemstack=new(flax,64); depositBag[1].Itemstack=new(rye,60); depositBag[2].Itemstack=new(copper,32);
depositSeeds[0].Itemstack=new(flax,1); depositMetals[0].Itemstack=new(tin,1);
var depositSlots=Slots(depositBag,depositSeeds,depositMetals);
Run(depositSlots,false,new ChestPlanner(depositSlots,[depositSeeds,depositMetals]));
Check(depositBag.All(s=>s.Empty),"backpack majority deposits instead of drawing chest contents into backpack");
Check(depositSeeds.Sum(s=>s.StackSize)==125 && depositMetals.Sum(s=>s.StackSize)==33,"chest-only category homes preserve seeds and metals");
var fullDeposit=new TestInventory(1,"chest-fulldeposit"); var overflowBag=new TestInventory(2,"backpack-overflow");
fullDeposit[0].Itemstack=new(flax,64); overflowBag[0].Itemstack=new(rye,3);
var overflowDepositSlots=Slots(overflowBag,fullDeposit);
Run(overflowDepositSlots,false,new ChestPlanner(overflowDepositSlots,[fullDeposit]));
Check(fullDeposit[0].Itemstack!.Collectible==flax && overflowBag.Sum(s=>s.StackSize)==3,"full chest never swaps its contents into backpack to make room");
var emptyDeposit=new TestInventory(4,"chest-emptydeposit"); var newTypeBag=new TestInventory(2,"backpack-newtype");
newTypeBag[0].Itemstack=new(temporal,2);
var newTypeSlots=Slots(newTypeBag,emptyDeposit);
Run(newTypeSlots,false,new ChestPlanner(newTypeSlots,[emptyDeposit]));
Check(newTypeBag.All(s=>s.Empty) && emptyDeposit.Sum(s=>s.StackSize)==2,"new categories find empty chest storage");
var emptyOne=new TestInventory(1,"chest-emptyone"); var emptyTwo=new TestInventory(1,"chest-emptytwo");
newTypeBag[0].Itemstack=new(copper,1); newTypeBag[1].Itemstack=new(flax,1);
var distributeSlots=Slots(newTypeBag,emptyOne,emptyTwo);
Run(distributeSlots,false,new ChestPlanner(distributeSlots,[emptyOne,emptyTwo]));
Check(newTypeBag.All(s=>s.Empty) && !emptyOne[0].Empty && !emptyTwo[0].Empty,"new categories reserve capacity across multiple empty chests");
var unstable=new TestInventory(4,"backpack-unstable"); var foreign=new TestInventory(1,"chest-foreign");
var backingSlots=(ItemSlot[])AccessTools.Field(typeof(InventoryGeneric),"slots").GetValue(unstable)!;
backingSlots[1]=null!; backingSlots[2]=unstable[0]; backingSlots[3]=foreign[0];
var system=new TidySystem();
var jobField=AccessTools.Field(typeof(TidySystem),"job");
var dummyJob=Activator.CreateInstance(jobField.FieldType,true);
jobField.SetValue(system,dummyJob);
AccessTools.Method(typeof(TidySystem),"KeyDown").Invoke(system,[new KeyEvent { KeyCode=(int)GlKeys.W }]);
Check(ReferenceEquals(jobField.GetValue(system),dummyJob) && (long)AccessTools.Field(typeof(TidySystem),"pauseUntil").GetValue(system)!>Environment.TickCount64,"ordinary key input preserves active job and schedules automatic resume");
var captured=(List<SlotAddress>)AccessTools.Method(typeof(TidySystem),"Capture").Invoke(system,[new InventoryBase[] { unstable },false])!;
Check(captured.Count==1 && captured[0].Index==0,"null, aliased and foreign-owned bag slots are skipped, preserving canonical addresses");
var selection=new BlockSelection { Position=new Vintagestory.API.MathTools.BlockPos(1,2,3,1),Face=Vintagestory.API.MathTools.BlockFacing.UP,
    HitPosition=new Vintagestory.API.MathTools.Vec3d(0.5,1,0.5),SelectionBoxIndex=2,SelectionBoxId="lid" };
var openPacket=SortPackets.ContainerInteraction(selection,4,true);
var releasePacket=SortPackets.ContainerInteraction(selection,4,false);
Check(openPacket.Id==25 && openPacket.HandInteraction.EnumHandInteract==(int)EnumHandInteractNw.StartBlockUse &&
    releasePacket.HandInteraction.EnumHandInteract==(int)EnumHandInteractNw.StopBlockUse,"container uses native block start and release interactions");
Check(openPacket.HandInteraction.Y==selection.Position.InternalY && openPacket.HandInteraction.SlotId==4 &&
    openPacket.HandInteraction.SelectionBoxId=="lid" && openPacket.HandInteraction.HitY==CollectibleNet.SerializeDoublePrecise(1),"opening preserves dimension, slot, hit and selection box");
Check(releasePacket.HandInteraction.UsingCount==0 && releasePacket.HandInteraction.UseType==(int)EnumHandInteract.BlockInteract,"release cannot replay stale held-item use steps");

var harmony=new Harmony("tidy.tests.hooks");
var rejectedInventory=new TestInventory(6,"chest-rejected");
for(int i=0;i<6;i++) rejectedInventory[i].Itemstack=new(items[3-i/2],1);
var rejectedSlots=Slots(rejectedInventory); var rejectedBefore=Read(rejectedSlots);
foreach(var planner in new ISortPlanner[] { new SortPlanner(),new ChestPlanner(rejectedSlots) })
{
    int steps=0,refusals=0;
    while(!planner.Complete)
    {
        Check(++steps<1000,"rejected merge/swap candidates cannot leave planner stuck");
        var move=planner.Step(rejectedSlots,rejectedBefore,97);
        if(move!=null) { refusals++; planner.MoveRejected(move); }
    }
    Check(refusals>0 && Read(rejectedSlots).Zip(rejectedBefore).All(pair=>pair.First.Same(pair.Second)),"refused transfers leave item quantities and metadata intact");
}
var network=System.Reflection.DispatchProxy.Create<IClientNetworkAPI,RecordingNetwork>();
var recorder=(RecordingNetwork)(object)network;
var routePacket=SortPackets.Create(new(1,0,1,false),rejectedSlots);
rejectedInventory.Pos=new Vintagestory.API.MathTools.BlockPos(3,4,5,1);
SortPackets.Send(network,routePacket,rejectedInventory);
Check(recorder.Method=="SendBlockEntityPacketWithOffset" && (int)recorder.Args![0]! == 3 &&
    (int)recorder.Args[1]! == rejectedInventory.Pos.InternalY && (int)recorder.Args[3]! == 0 && ReferenceEquals(recorder.Args[4],routePacket),"chest sends original packet via native block route with dimension and zero offset");
SortPackets.Send(network,routePacket,null);
Check(recorder.Method=="SendPacketClient" && ReferenceEquals(recorder.Args![0],routePacket),"carried-only transfer retains global packet route");
try
{
    var method=AccessTools.Method(typeof(GuiElementItemSlotGridBase),"OnMouseDownOnElement");
    harmony.Patch(method,prefix:new HarmonyMethod(typeof(TidySystem),nameof(TidySystem.GridMouseDown)));
    harmony.Patch(AccessTools.Method(typeof(GuiElementItemSlotGridBase),"OnMouseWheel"),prefix:new HarmonyMethod(typeof(TidySystem),nameof(TidySystem.GridMouseWheel)));
    var contents=AccessTools.Method(typeof(InventoryNetworkUtil),"UpdateFromPacket",[typeof(IWorldAccessor),typeof(Packet_InventoryContents)]);
    harmony.Patch(contents,postfix:new HarmonyMethod(typeof(TidySystem),nameof(TidySystem.ContentsReceived)));
    Check(Harmony.GetPatchInfo(contents)!.Owners.Contains(harmony.Id),"authoritative contents observation patches real game overload");
    Check(Harmony.GetPatchInfo(method)!.Owners.Contains(harmony.Id),"actual GUI interception patches install");
}
finally { harmony.UnpatchAll(harmony.Id); }

if(part!="themes")
{
// ---- No container cap (0.4.1): 40 chests / 1080 slots, run twice: the first run includes one-time JIT ----
for(int bigRound=0;bigRound<2;bigRound++)
{
    var rng=new Random(41);
    var chests=Enumerable.Range(0,40).Select(i=>new TestInventory(27,$"chest-big-{bigRound}-{i:D2}")).ToArray();
    foreach(var chest in chests) for(int i=0;i<27;i++) if(rng.NextDouble()<0.6) chest[i].Itemstack=new ItemStack(items[rng.Next(60)],rng.Next(1,65));
    var slots=Slots(chests);
    Check(slots.Count==1080,"large job keeps every slot");
    string before=Totals(slots);
    var planner=new ChestPlanner(slots);
    var watch=System.Diagnostics.Stopwatch.StartNew();
    int steps=0,moves=0; long worst=0, worstRead=0, firstTick=0;
    while(!planner.Complete)
    {
        Check(++steps<200000,"large planner terminates");
        var readWatch=System.Diagnostics.Stopwatch.StartNew();
        var bigStates=Read(slots);
        worstRead=Math.Max(worstRead,readWatch.ElapsedMilliseconds);
        var tick=System.Diagnostics.Stopwatch.StartNew();
        var move=planner.Step(slots,bigStates);
        if(steps==1) firstTick=tick.ElapsedMilliseconds; else worst=Math.Max(worst,tick.ElapsedMilliseconds);
        if(move==null) continue;
        Check(++moves<20000,"large job bounded moves");
        var source=slots[move.Source]; var target=slots[move.Target];
        if(move.Swap) Check(target.Slot.TryFlipWith(source.Slot),"large swap accepted");
        else { var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,move.Quantity); source.Slot.TryPutInto(target.Slot,ref op); Check(op.MovedQuantity==move.Quantity,"large merge quantity"); }
        planner.MoveCompleted(move);
    }
    Check(Totals(slots)==before,"large job conserves every item");
    if(bigRound==1) Check(worst<=6,"large job planner ticks stay short once compiled, worst "+worst+" ms");
    Console.WriteLine($"Large job round {bigRound+1}: 40 chests, 1080 slots, {moves} moves, {steps} planner ticks, {watch.ElapsedMilliseconds} ms planning, first tick (JIT) {firstTick} ms, worst later planner tick {worst} ms, worst slot read {worstRead} ms.");
}
}
// ---- Handbook + crafting planner (0.4.0) ----
var stick=new TestItem { ItemId=400,Code=new AssetLocation("game:stick"),MaxStackSize=64 };
var ingot=new TestItem { ItemId=401,Code=new AssetLocation("game:ingot-copper"),MaxStackSize=64 };
var junk=new TestItem { ItemId=402,Code=new AssetLocation("game:ingot-tin"),MaxStackSize=64 };
var knife=new TestItem { ItemId=403,Code=new AssetLocation("game:knife-flint"),MaxStackSize=1 };
var oak=new TestItem { ItemId=404,Code=new AssetLocation("game:plank-oak"),MaxStackSize=64 };
var pine=new TestItem { ItemId=405,Code=new AssetLocation("game:plank-pine"),MaxStackSize=64 };
CraftCell Need(Item item,int quantity=1,bool tool=false,string? group=null) => new() { Accepts=st=>st.Collectible.Code.Equals(item.Code),Quantity=quantity,Tool=tool,Group=group };
CraftCell AnyOf(string group,params Item[] options) => new() { Accepts=st=>options.Any(o=>o.Code.Equals(st.Collectible.Code)),Group=group };
List<SlotAddress> Addr(TestInventory inv,int count=-1) => Enumerable.Range(0,count<0?inv.Count:count).Select(i=>new SlotAddress(inv,i,inv[i])).ToList();
int Count(TestInventory inv,Item item) => Enumerable.Range(0,inv.Count).Sum(i=>inv[i].Itemstack?.Collectible.Code.Equals(item.Code)==true ? inv[i].StackSize : 0);
(int Moves,CraftResult Last) Craft(CraftCell?[] cells,TestInventory grid,List<SlotAddress> sources,List<SlotAddress> spill,int crafts,System.Func<ItemStack?[],bool>? validate=null)
{
    int moves=0;
    while(true)
    {
        var result=CraftPlanner.Next(cells,Addr(grid,9),sources,spill,crafts,validate);
        if(result.Outcome!=CraftOutcome.Step) return (moves,result);
        Check(++moves<64,"craft planning terminates");
        var step=result.Step!;
        var packet=SortPackets.Move(step.Source,step.Target,step.Quantity);
        Check(packet.Id==8 && packet.MoveItemstack.Quantity==step.Quantity && packet.MoveItemstack.SourceInventoryId==step.Source.Inventory.InventoryID &&
            packet.MoveItemstack.TargetInventoryId==step.Target.Inventory.InventoryID && packet.MoveItemstack.TargetSlot==step.Target.Index,"craft move packet addresses");
        var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,step.Quantity);
        step.Source.Slot.TryPutInto(step.Target.Slot,ref op);
        Check(op.MovedQuantity==step.Quantity,"real game accepts planned craft move");
    }
}
{
    // Shaped: stick top-left, two copper below it. Chests are preferred over carried storage.
    var grid=new TestInventory(10,"craftinggrid-a"); var chest=new TestInventory(4,"chest-craft-a"); var bag=new TestInventory(4,"backpack-craft-a");
    chest[0].Itemstack=new ItemStack(stick,5); chest[1].Itemstack=new ItemStack(ingot,1); chest[2].Itemstack=new ItemStack(ingot,9);
    bag[0].Itemstack=new ItemStack(stick,3);
    var cells=new CraftCell?[9]; cells[0]=Need(stick); cells[3]=Need(ingot,2);
    var sources=Addr(chest).Concat(Addr(bag)).ToList(); var spill=Addr(bag).Concat(Addr(chest)).ToList();
    var (moves,last)=Craft(cells,grid,sources,spill,1);
    Check(last.Outcome==CraftOutcome.Done && grid[0].StackSize==1 && grid[3].StackSize==2 && Count(grid,ingot)==2,"one craft fills exact cells");
    Check(bag[0].StackSize==3 && Count(chest,stick)==4 && Count(chest,ingot)==8,"chest items used before carried items; totals conserved");
    Check(moves==3,"split copper stacks merge into one cell");
    Check(CraftPlanner.Next(cells,Addr(grid,9),sources,spill,1).Outcome==CraftOutcome.Done,"second plan sees the grid as ready");
    // Shift: as many as possible. Sticks 4+3 carried=8 total incl grid, copper 10 total -> 5 crafts.
    int max=CraftPlanner.MaxCrafts(cells,Addr(grid,9),sources,spill);
    Check(max==5,"max crafts limited by the scarcest ingredient, got "+max);
    var (_,maxLast)=Craft(cells,grid,sources,spill,max);
    Check(maxLast.Outcome==CraftOutcome.Done && grid[0].StackSize==5 && grid[3].StackSize==10,"max fill tops up existing cells");
    Check(CraftPlanner.Next(cells,Addr(grid,9),sources,spill,6).Outcome==CraftOutcome.Impossible,"too many crafts reported impossible");
}
{
    // Unrelated and excess grid items are returned to carried storage first.
    var grid=new TestInventory(10,"craftinggrid-b"); var chest=new TestInventory(3,"chest-craft-b"); var bag=new TestInventory(3,"backpack-craft-b");
    grid[0].Itemstack=new ItemStack(stick,7); grid[4].Itemstack=new ItemStack(junk,2); chest[0].Itemstack=new ItemStack(ingot,4);
    var cells=new CraftCell?[9]; cells[0]=Need(stick); cells[3]=Need(ingot,2);
    var (_,last)=Craft(cells,grid,Addr(chest).Concat(Addr(bag)).ToList(),Addr(bag).Concat(Addr(chest)).ToList(),1);
    Check(last.Outcome==CraftOutcome.Done && grid[0].StackSize==1 && grid[4].Empty && grid[3].StackSize==2,"grid cleared of junk and excess");
    Check(Count(bag,junk)==2 && Count(bag,stick)==6,"cleared items land in carried storage");
}
{
    // No room to clear, missing ingredients, tools, named variants and game validation.
    var grid=new TestInventory(10,"craftinggrid-c"); var fullBag=new TestInventory(1,"backpack-craft-c");
    grid[5].Itemstack=new ItemStack(junk,1); fullBag[0].Itemstack=new ItemStack(stick,64);
    var cells=new CraftCell?[9]; cells[0]=Need(stick);
    Check(CraftPlanner.Next(cells,Addr(grid,9),Addr(fullBag),Addr(fullBag),1).Outcome==CraftOutcome.Impossible,"grid clear without room refuses instead of dropping");
    Check(!grid[5].Empty,"refused plan leaves grid untouched");

    var grid2=new TestInventory(10,"craftinggrid-d"); var chest=new TestInventory(3,"chest-craft-d");
    chest[0].Itemstack=new ItemStack(stick,2);
    var need3=new CraftCell?[9]; need3[0]=Need(stick,3);
    var none=CraftPlanner.Next(need3,Addr(grid2,9),Addr(chest),Addr(chest),1);
    Check(none.Outcome==CraftOutcome.Impossible && none.Reason.Contains("Not enough"),"shortfall explains itself");
    Check(chest[0].StackSize==2 && grid2[0].Empty,"shortfall moves nothing");

    var grid3=new TestInventory(10,"craftinggrid-e"); var chest3=new TestInventory(3,"chest-craft-e");
    chest3[0].Itemstack=new ItemStack(knife,1); chest3[1].Itemstack=new ItemStack(stick,20);
    var toolCells=new CraftCell?[9]; toolCells[0]=Need(knife,1,true); toolCells[1]=Need(stick,2);
    Check(CraftPlanner.MaxCrafts(toolCells,Addr(grid3,9),Addr(chest3),Addr(chest3))==10,"tools are not multiplied by craft count");
    var (_,toolLast)=Craft(toolCells,grid3,Addr(chest3),Addr(chest3),10);
    Check(toolLast.Outcome==CraftOutcome.Done && grid3[0].StackSize==1 && grid3[1].StackSize==20,"tool cell holds one tool for many crafts");

    var grid4=new TestInventory(10,"craftinggrid-f"); var chest4=new TestInventory(3,"chest-craft-f");
    chest4[0].Itemstack=new ItemStack(oak,1); chest4[1].Itemstack=new ItemStack(pine,5);
    var named=new CraftCell?[9]; named[0]=AnyOf("wood",oak,pine); named[1]=AnyOf("wood",oak,pine);
    var (_,namedLast)=Craft(named,grid4,Addr(chest4),Addr(chest4),1);
    Check(namedLast.Outcome==CraftOutcome.Done && grid4[0].Itemstack!.Collectible.Code.Equals(grid4[1].Itemstack!.Collectible.Code),"named wildcard cells use one variant");

    var grid5=new TestInventory(10,"craftinggrid-g"); var chest5=new TestInventory(2,"chest-craft-g");
    chest5[0].Itemstack=new ItemStack(stick,5);
    var simple=new CraftCell?[9]; simple[0]=Need(stick);
    var rejected=CraftPlanner.Next(simple,Addr(grid5,9),Addr(chest5),Addr(chest5),1,_=>false);
    Check(rejected.Outcome==CraftOutcome.Impossible && chest5[0].StackSize==5,"game recipe check can veto a plan before any move");
    ItemStack?[]? seen=null;
    CraftPlanner.Next(simple,Addr(grid5,9),Addr(chest5),Addr(chest5),1,st=>{ seen=st; return true; });
    Check(seen!=null && seen.Length==9 && seen[0]?.StackSize==1 && seen.Skip(1).All(x=>x==null),"validation sees the final planned grid");
}
{
    // 0.4.4: partial fills and alternate recipes.
    var chiselBronze=new TestItem { ItemId=406,Code=new AssetLocation("game:chisel-tinbronze"),MaxStackSize=1 };
    var chiselCopper=new TestItem { ItemId=407,Code=new AssetLocation("game:chisel-copper"),MaxStackSize=1 };

    // Partial: one ingot of two is available. Complete mode moves nothing; partial mode moves what exists.
    var grid=new TestInventory(10,"craftinggrid-p1"); var chest=new TestInventory(3,"chest-craft-p1"); var bag=new TestInventory(3,"backpack-craft-p1");
    chest[0].Itemstack=new ItemStack(stick,5); chest[1].Itemstack=new ItemStack(ingot,1);
    var cells=new CraftCell?[9]; cells[0]=Need(stick); cells[3]=Need(ingot,2); cells[3]!.Label="Copper ingot";
    var src=Addr(chest).Concat(Addr(bag)).ToList(); var spl=Addr(bag).Concat(Addr(chest)).ToList();
    Check(CraftPlanner.Next(cells,Addr(grid,9),src,spl,1).Outcome==CraftOutcome.Impossible,"complete mode still refuses a short recipe");
    bool vetoCalled=false;
    int moves=0; CraftResult last;
    while(true)
    {
        last=CraftPlanner.Next(cells,Addr(grid,9),src,spl,1,_=>{ vetoCalled=true; return false; },partial:true);
        if(last.Outcome!=CraftOutcome.Step) break;
        Check(++moves<20,"partial fill terminates");
        var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,last.Step!.Quantity);
        last.Step.Source.Slot.TryPutInto(last.Step.Target.Slot,ref op);
        Check(op.MovedQuantity==last.Step.Quantity,"real game accepts partial move");
    }
    Check(last.Outcome==CraftOutcome.Done && last.Missing==1 && last.ShortCells!.SequenceEqual(new[]{3}),"partial fill reports the one missing ingot and its cell");
    Check(grid[0].StackSize==1 && grid[3].StackSize==1 && Count(chest,ingot)==0 && Count(chest,stick)==4,"partial fill moves every available ingredient");
    Check(!vetoCalled,"game recipe check is skipped for an incomplete grid");

    // Alternates: the clicked recipe wants a bronze chisel, another recipe for the same item takes a copper one.
    var bronzeRecipe=new CraftCell?[9]; bronzeRecipe[0]=Need(chiselBronze,1,true); bronzeRecipe[1]=Need(stick,2);
    var copperRecipe=new CraftCell?[9]; copperRecipe[0]=Need(chiselCopper,1,true); copperRecipe[1]=Need(stick,2);
    var options=new List<CraftCell?[]> { bronzeRecipe,copperRecipe };
    var grid2=new TestInventory(10,"craftinggrid-p2"); var chest2=new TestInventory(4,"chest-craft-p2");
    chest2[0].Itemstack=new ItemStack(chiselCopper,1); chest2[1].Itemstack=new ItemStack(stick,7);
    var choice=CraftPlanner.Choose(options,Addr(grid2,9),Addr(chest2),Addr(chest2),false);
    Check(choice.Option==1 && !choice.Partial && choice.Crafts==1,"copper-chisel recipe chosen when no bronze chisel exists");
    var maxChoice=CraftPlanner.Choose(options,Addr(grid2,9),Addr(chest2),Addr(chest2),true);
    Check(maxChoice.Option==1 && maxChoice.Crafts==3,"Shift with an alternate still finds the most crafts");
    var (_,altLast)=Craft(options[choice.Option],grid2,Addr(chest2),Addr(chest2),1);
    Check(altLast.Outcome==CraftOutcome.Done && grid2[0].Itemstack?.Collectible.Code.Equals(chiselCopper.Code)==true && grid2[1].StackSize==2,"alternate tool and ingredients placed");

    var grid3=new TestInventory(10,"craftinggrid-p3"); var chest3=new TestInventory(4,"chest-craft-p3");
    chest3[0].Itemstack=new ItemStack(chiselCopper,1); chest3[1].Itemstack=new ItemStack(chiselBronze,1); chest3[2].Itemstack=new ItemStack(stick,4);
    Check(CraftPlanner.Choose(options,Addr(grid3,9),Addr(chest3),Addr(chest3),false).Option==0,"clicked recipe preferred when it can be filled");
    Check(CraftPlanner.Choose(options,Addr(grid3,9),Addr(chest3),Addr(chest3),false,new System.Func<ItemStack?[],bool>?[]{ _=>false,null }).Option==1,"an option the game rejects falls through to the next");

    // Nothing complete: the option leaving the fewest items missing is filled partway.
    var grid4=new TestInventory(10,"craftinggrid-p4"); var chest4=new TestInventory(4,"chest-craft-p4");
    chest4[0].Itemstack=new ItemStack(chiselCopper,1); chest4[1].Itemstack=new ItemStack(stick,1);
    var partialChoice=CraftPlanner.Choose(options,Addr(grid4,9),Addr(chest4),Addr(chest4),true);
    Check(partialChoice.Option==1 && partialChoice.Partial && partialChoice.Missing==1 && partialChoice.Crafts==1,"partial fill picks the closest recipe (copper chisel, one stick short)");
    Check(CraftPlanner.Choose(options,Addr(grid4,9),Addr(chest4),Addr(chest4),false,null,allowPartial:false).Option==-1,"complete-only choice reports nothing possible");

    var conversion=new CraftCell?[9]; conversion[0]=Need(stick);
    Check(CraftPlanner.SamePattern(bronzeRecipe,copperRecipe) && !CraftPlanner.SamePattern(bronzeRecipe,conversion),"alternates must use the same grid cells as the clicked recipe");
    var aims=TidySystem.BoxAimPoints(new Cuboidf(0.0625f,0,0.0625f,0.9375f,0.8125f,0.9375f)).ToList();
    Check(aims.Count==7 && aims.All(a=>a.X>0.0625 && a.X<0.9375 && a.Z>0.0625 && a.Z<0.9375 && a.Y>0 && a.Y<0.8125),"chest aim points lie inside the chest's real shape, not the block space");
    Check(aims[0].Y>0.79 && aims[0].Y<0.8125,"first aim point is just under the chest lid");
    // No room to clear a blocked grid: nothing can be done, even partially.
    var grid5=new TestInventory(10,"craftinggrid-p5"); var fullP5=new TestInventory(1,"backpack-craft-p5");
    grid5[0].Itemstack=new ItemStack(junk,1); fullP5[0].Itemstack=new ItemStack(stick,64);
    Check(CraftPlanner.Choose(options,Addr(grid5,9),Addr(fullP5),Addr(fullP5),false).Option==-1,"no room to clear means no fill at all");
}
{
    var shaped=new GridRecipe { Width=2,Height=2,Shapeless=false };
    var i1=new CraftingRecipeIngredient { Code=stick.Code,Type=EnumItemClass.Item,Quantity=1 };
    var i2=new CraftingRecipeIngredient { Code=ingot.Code,Type=EnumItemClass.Item,Quantity=2 };
    var i3=new CraftingRecipeIngredient { Code=knife.Code,Type=EnumItemClass.Item,Quantity=1,IsTool=true };
    typeof(GridRecipe).GetProperty("ResolvedIngredients")!.SetValue(shaped,new CraftingRecipeIngredient?[] { i1,null,i2,i3 });
    var layout=CraftPlanner.Layout(shaped);
    Check(layout[0]!=null && layout[1]==null && layout[3]!=null && layout[4]!=null && layout[4]!.Tool && layout[3]!.Quantity==2 && layout.Count(c=>c!=null)==3,"shaped 2x2 recipe maps to grid rows of three");
    var shapeless=new GridRecipe { Width=2,Height=2,Shapeless=true };
    typeof(GridRecipe).GetProperty("ResolvedIngredients")!.SetValue(shapeless,new CraftingRecipeIngredient?[] { null,i1,null,i2 });
    var packed=CraftPlanner.Layout(shapeless);
    Check(packed[0]!=null && packed[1]!=null && packed.Skip(2).All(c=>c==null),"shapeless recipe packs ingredients from the first cell");
}
try
{
    var fakeClient=System.Reflection.DispatchProxy.Create<ICoreClientAPI,TestApi>();
    HandbookPlusButton.Install(harmony,fakeClient);
    foreach(var name in new[] { "CalcBounds","RenderInteractiveElements","OnMouseDown" })
        Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(SlideshowGridRecipeTextComponent),name))!.Owners.Contains(harmony.Id),"handbook + patches real recipe component "+name);
    Vintagestory.API.Config.RuntimeEnv.GUIScale=1f;
    var r=HandbookPlusButton.Rect(40,10,20);
    Check(r.X>10+3*40 && r.Size>=16 && r.Y>20 && r.Y+r.Size<20+3*40+6,"+ sits beside the grid, vertically inside it");
}
finally { harmony.UnpatchAll(harmony.Id); HandbookPlusButton.Dispose(); }
// ---- 0.5.0 ----
{
    // Middle-click: untouched outside survival, handled in survival.
    object Blank(Type type)=>System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
    var data=Blank(typeof(Vintagestory.Client.NoObf.ClientWorldPlayerData)); var player=(IClientPlayer)Blank(typeof(Vintagestory.Client.NoObf.ClientPlayer));
    AccessTools.Field(player.GetType(),"worlddata").SetValue(player,data);
    void Mode(EnumGameMode mode)=>AccessTools.Field(data.GetType(),"gameMode").SetValue(data,mode);
    var world=Stub.Of<IClientWorldAccessor>(out var worldStub); var client=Stub.Of<ICoreClientAPI>(out var clientStub);
    worldStub.Values["get_Player"]=_=>player; clientStub.Values["get_World"]=_=>world;
    var active=new TidySystem();
    AccessTools.Field(typeof(TidySystem),"api").SetValue(active,client);
    AccessTools.Property(typeof(TidySystem),"Active").SetValue(null,active);
    foreach(var mode in new[] { EnumGameMode.Creative,EnumGameMode.Spectator,EnumGameMode.Guest })
    {
        Mode(mode);
        var click=new MouseEvent(5,5,EnumMouseButton.Middle,0); bool passed;
        try { passed=TidySystem.GridMouseDown(null!,null!,client,click); } catch(NullReferenceException) { passed=false; }
        Check(passed && !click.Handled,"middle-click is left to the game in "+mode);
    }
    Mode(EnumGameMode.Survival);
    bool reached=false;
    try { TidySystem.GridMouseDown(null!,null!,client,new MouseEvent(5,5,EnumMouseButton.Middle,0)); } catch(NullReferenceException) { reached=true; }
    Check(reached,"survival middle-click still goes on to find the clicked slot");

    // Chests: only those in view by default; every one in reach with the setting on.
    var chest=(Vintagestory.GameContent.BlockEntityGenericTypedContainer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.GameContent.BlockEntityGenericTypedContainer));
    var stored=new TestInventory(4,"chest-sight"); stored.Pos=new BlockPos(2,1,0,0);
    AccessTools.Field(typeof(Vintagestory.GameContent.BlockEntityGenericTypedContainer),"inventory").SetValue(chest,stored);
    var accessor=Stub.Of<IBlockAccessor>(out var accessorStub); var claims=Stub.Of<ILandClaimAPI>(out var claimStub);
    var entity=(EntityPlayer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EntityPlayer));
    AccessTools.Field(typeof(Vintagestory.API.Common.Entities.Entity),"<Pos>k__BackingField").SetValue(entity,new Vintagestory.API.Common.Entities.EntityPos(0.5,0,0.5));
    AccessTools.Field(typeof(Vintagestory.API.Common.Entities.Entity),"<LocalEyePos>k__BackingField").SetValue(entity,new Vec3d(0,1.6,0));
    AccessTools.Field(data.GetType(),"entityplayer").SetValue(data,entity); AccessTools.Field(data.GetType(),"pickingRange").SetValue(data,4.5f);
    worldStub.Values["get_BlockAccessor"]=_=>accessor; worldStub.Values["get_Claims"]=_=>claims;
    var answer=EnumWorldAccessResponse.Granted; claimStub.Values["TestAccess"]=_=>answer;
    accessorStub.Values["GetBlockEntity"]=_=>chest;
    accessorStub.Values["GetBlock"]=_=>new Block();
    BlockPos? hit=null;
    worldStub.Values["RayTraceForSelection"]=a=>{ a[2]=hit==null ? null : new BlockSelection { Position=hit,Face=BlockFacing.WEST,HitPosition=new Vec3d(0,0.5,0.5) }; return null; };
    var settings=(SortConfig)AccessTools.Field(typeof(TidySystem),"config").GetValue(active)!;
    bool Opens() => AccessTools.Method(typeof(TidySystem),"ReachableSelection").Invoke(active,[stored])!=null;
    Check(!new SortConfig().OpenChestsBehindWalls && !new SortConfig().LogEveryMove,"see-only and quiet logging are the defaults");
    hit=stored.Pos.Copy(); Check(Opens(),"a chest in view opens");
    hit=new BlockPos(1,1,0,0); Check(!Opens(),"a chest behind another block stays closed by default");
    settings.OpenChestsBehindWalls=true; Check(Opens(),"the setting includes chests out of view");
    answer=EnumWorldAccessResponse.LandClaimed; Check(!Opens(),"claimed chests stay closed even with the setting on");
    answer=EnumWorldAccessResponse.Granted; stored.Pos=new BlockPos(9,1,0,0); Check(!Opens(),"chests out of reach stay closed even with the setting on");
    AccessTools.Property(typeof(TidySystem),"Active").SetValue(null,null);

    Check(TidySystem.TransferGuard(1080)>1414*2 && TidySystem.TransferGuard(0)>=1024,"runaway guard sits far above what a 40-chest sort needs");
    Check(new CmdArgs("on").PopBool(null,"on")==true && new CmdArgs("off").PopBool(null,"on")==false,"walls command understands on and off");

    // One craft: bags holding only an alternate's ingredients must not pre-empt the clicked recipe waiting in chests.
    var bronzeChisel=new TestItem { ItemId=430,Code=new AssetLocation("game:chisel-tinbronze"),MaxStackSize=1 };
    var copperChisel=new TestItem { ItemId=431,Code=new AssetLocation("game:chisel-copper"),MaxStackSize=1 };
    var clicked=new CraftCell?[9]; clicked[0]=Need(bronzeChisel,1,true); clicked[1]=Need(stick,2);
    var alternate=new CraftCell?[9]; alternate[0]=Need(copperChisel,1,true); alternate[1]=Need(stick,2);
    var grid=new TestInventory(10,"craftinggrid-v5"); var bag=new TestInventory(3,"backpack-v5"); var box=new TestInventory(3,"chest-v5");
    bag[0].Itemstack=new(copperChisel,1); bag[1].Itemstack=new(stick,2); box[0].Itemstack=new(bronzeChisel,1);
    Check(!CraftPlanner.CanFill(clicked,Addr(grid,9),Addr(bag),Addr(bag)) && CraftPlanner.CanFill(alternate,Addr(grid,9),Addr(bag),Addr(bag)),"bags cover only the alternate, so chests are opened");
    Check(CraftPlanner.Choose([clicked,alternate],Addr(grid,9),Addr(bag).Concat(Addr(box)).ToList(),Addr(bag),false).Option==0,"clicked recipe wins once chests are open");
    bag[2].Itemstack=new(bronzeChisel,1);
    Check(CraftPlanner.CanFill(clicked,Addr(grid,9),Addr(bag),Addr(bag)),"bags that cover the clicked recipe need no chests");
    Check(!CraftPlanner.CanFill(clicked,Addr(grid,9),Addr(bag),Addr(bag),_=>false),"the game's own recipe check still applies");

    // "Full stack" of tree seeds follows the item's real stack size.
    var smallSeed=new TestItem { ItemId=432,Code=new AssetLocation("game:treeseed-pine"),MaxStackSize=16 };
    var home=new TestInventory(3,"chest-small-tree"); var other=new TestInventory(3,"chest-small-other"); var seeds=new TestInventory(3,"chest-small-seeds");
    home[0].Itemstack=new(smallSeed,16); other[0].Itemstack=new(smallSeed,3); seeds[0].Itemstack=new(flax,30);
    var small=Slots(other,seeds,home); Run(small,false,new ChestPlanner(small));
    Check(home.Sum(s=>s.StackSize)==19 && seeds.Sum(s=>s.StackSize)==30,"a full 16-stack marks a tree-seed chest");
}
// ---- Themed sorting (0.6.0) ----
if(part!="old")
{
    var made=new Dictionary<string,TestItem>();
    TestItem Make(string code,int max=64) { if(!made.TryGetValue(code,out var item)) made[code]=item=new TestItem { ItemId=5000+made.Count,Code=new AssetLocation(code),MaxStackSize=max }; return item; }
    int ThemeRun(List<SlotAddress> slots,InventoryBase[] chests,string label,int limit=int.MaxValue,int budget=100000)
    {
        var bagsBefore=Totals(slots.Where(s=>!chests.Contains(s.Inventory)).ToList());
        var planner=new ThemePlanner(slots,chests); int moves=Run(slots,false,planner,budget);
        Check(planner.Complete && moves<=limit,$"{label}: {moves} moves, limit {limit}");
        return moves;
    }
    int ThemeOf(ItemSlot s) => Themes.Theme(s.Itemstack!.Collectible);
    // A real, completely full chest wall: seven chests and 500 stacks, then with two chests more.
    // The snapshot is not published; without it a made-up wall of the same shape is used.
    var snapshot=Path.Combine(AppContext.BaseDirectory,"walls.json");
    string[] words=["stone","rock","clay","ingot","ore","gear","log","plank","resin","leather","bone","flower","seeds","axe","knife","clothes","armor","lantern","bed","clutter"];
    var walls=File.Exists(snapshot) ? Newtonsoft.Json.Linq.JArray.Parse(File.ReadAllText(snapshot)) : new Newtonsoft.Json.Linq.JArray(Enumerable.Range(0,2).Select(w=>{
        var pick=new Random(7+w); return new Newtonsoft.Json.Linq.JArray(Enumerable.Range(0,500).Where(i=>w==0 || i%6!=0).Select(i=>new Newtonsoft.Json.Linq.JArray(
            i<100?0:i<200?1:i<232?2:i<264?3:i<364?4:i<432?5:6,i<200?i%100:i<232?i-200:i<264?i-232:i<364?i-264:i<432?i-364:i-432,"game:"+words[pick.Next(20)]+"-"+pick.Next(12),pick.Next(1,65),64,"","",1))); }));
    int[][] sizes=[[100,100,32,32,100,68,68],[100,100,32,32,100,68,48,68,48]];
    for(int w=0;w<2;w++)
    {
        var wall=sizes[w].Select((n,i)=>new TestInventory(n,"chest-wall"+w+"-"+i)).ToArray();
        foreach(var x in walls[w])
        {
            var stack=new ItemStack(Make((string)x[2]!,(int)x[4]!),(int)x[3]!);
            if(((string)x[6]!).Length>4) stack.Attributes.SetString("identity",(string)x[6]!);
            wall[(int)x[0]!][(int)x[1]!].Itemstack=stack;
        }
        var slots=Slots(wall); int stacks=slots.Count(s=>!s.Slot.Empty);
        var clock=System.Diagnostics.Stopwatch.StartNew(); int moves=ThemeRun(slots,wall,"real wall"); 
        Console.WriteLine($"Real wall {w+1}: {stacks} stacks to {slots.Count(s=>!s.Slot.Empty)}, {moves} moves, {clock.ElapsedMilliseconds} ms");
        foreach(var chest in wall) Console.WriteLine($"   {chest.InventoryID}: {chest.Count(s=>!s.Empty)} of {chest.Count}: "+string.Join(", ",chest.Where(s=>!s.Empty).GroupBy(ThemeOf).OrderByDescending(g=>g.Count()).Select(g=>Themes.Names[g.Key]+" "+g.Count())));
        Console.WriteLine("   decor kinds: "+string.Join(" ",slots.Where(s=>!s.Slot.Empty && ThemeOf(s.Slot)==Themes.Decor).Select(s=>Themes.Kind(s.Slot.Itemstack!.Collectible)).Distinct().Order()));
        Check(Read(slots).Where(s=>s.Quantity>0).GroupBy(s=>(s.Identity,s.MergeState)).All(g=>g.Count(s=>s.Quantity<slots.First(x=>!x.Slot.Empty && StackState.Read(x.Slot).Identity==s.Identity).Slot.Itemstack!.Collectible.MaxStackSize)<=1),"real wall: at most one part stack of each item");
        Check(slots.Where(s=>!s.Slot.Empty).GroupBy(s=>ThemeOf(s.Slot)).Where(g=>g.Count()>=4).All(g=>g.Select(s=>s.Inventory).Distinct().Count()==1),"real wall: every theme sits in one chest");
        Check(ThemeRun(slots,wall,"real wall again")==0,"real wall: sorting twice moves nothing");
        Check(Run(slots,false,new ChestPlanner(slots))==0,"real wall: a middle-click afterwards changes nothing");
        // Something new from a backpack goes to its theme's chest.
        var bag=new TestInventory(4,"backpack-w"+w); bag[0].Itemstack=new(Make("game:axe-felling-copper",1),1); bag[1].Itemstack=new(Make("game:rock-obsidian"),10);
        ThemeRun(Slots([..wall,bag]),wall,"deposit"); Check(bag.All(s=>s.Empty),"carried items are put away by theme");
    }
    // Random storage: different sizes, fullness and numbers of chests. Everything ends, nothing is lost, bags never receive chest items.
    var rng=new Random(seed); string[] codes=walls[0].Select(x=>(string)x[2]!).Distinct().ToArray(); int unstable2=0,rounds=150; long worstPlan=0;
    for(int round=0;round<rounds;round++)
    {
        var chests=Enumerable.Range(0,rng.Next(1,14)).Select(i=>new TestInventory(new[]{ 4,8,16,32,48,68 }[rng.Next(6)],$"chest-t{round}-{i:D2}")).ToArray();
        var bag=new TestInventory(rng.Next(1,20),"backpack-t"+round); double fill=rng.NextDouble()<0.3 ? 1 : rng.NextDouble();
        foreach(var inv in chests.Append(bag)) for(int i=0;i<inv.Count;i++) if(rng.NextDouble()<fill)
        { string code=codes[rng.Next(codes.Length)]; int max=made[code].MaxStackSize; inv[i].Itemstack=new(made[code],rng.Next(1,max+1)); }
        var slots=Slots([..chests,bag]); int bagCount=bag.Count(s=>!s.Empty); int chestCount=chests.Sum(c=>c.Count(s=>!s.Empty));
        var timer=System.Diagnostics.Stopwatch.StartNew(); ThemeRun(slots,chests,"random "+round,2*slots.Count,round%10==0 ? 97 : 100000);
        worstPlan=Math.Max(worstPlan,timer.ElapsedMilliseconds);
        Check(bag.Count(s=>!s.Empty)<=bagCount,"bags never receive chest items");
        Check(bag.All(s=>s.Empty) || chests.All(c=>c.All(s=>!s.Empty)),"carried items stay only when every chest is full");
        var rest=Slots([..chests,bag]); if(ThemeRun(rest,chests,"random again "+round)>0) unstable2++;
    }
    Console.WriteLine($"Random storage: {rounds} rounds, {unstable2} moved something on a second sort, longest whole run {worstPlan} ms");
    Check(unstable2<=rounds/10,"sorting again rarely moves anything, "+unstable2+" of "+rounds);
    // Food goes where it keeps longest; a refused move is skipped; a second planner keeps the roles of the first.
    var vessel=new TestInventory(12,"chest-vessel") { Spoil=0.5f }; var plain=new TestInventory(12,"chest-plain");
    for(int i=0;i<6;i++) { plain[i].Itemstack=new(Make("game:vegetable-v"+i),5); vessel[i].Itemstack=new(Make("game:stone-s"+i),5); }
    ThemeRun(Slots(plain,vessel),[plain,vessel],"food"); Check(vessel.Where(s=>!s.Empty).All(s=>ThemeOf(s)==Themes.Food) && plain.Where(s=>!s.Empty).All(s=>ThemeOf(s)==Themes.Stone),"food moves to the storage vessel");
    var refusedSlots=Slots(plain,vessel); (plain[0].Itemstack,vessel[0].Itemstack)=(vessel[0].Itemstack,plain[0].Itemstack);
    var stubborn=new ThemePlanner(refusedSlots,[plain,vessel]); int tries=0;
    while(!stubborn.Complete) { Check(++tries<1000,"refused themed moves end"); var m=stubborn.Step(refusedSlots,Read(refusedSlots),97); if(m!=null) stubborn.MoveRejected(m); }
    var half=new[] { new TestInventory(20,"chest-half1"),new TestInventory(20,"chest-half2") };
    for(int i=0;i<16;i++) half[i%2][i/2].Itemstack=new(Make((i%4<2 ? "game:stone-h" : "game:plank-h")+i),1);
    var halfSlots=Slots(half); var first=new ThemePlanner(halfSlots,half); SortMove? mv=null; while(mv==null) mv=first.Step(halfSlots,Read(halfSlots));
    var roles=first.Roles; Run(halfSlots,false,new ThemePlanner(halfSlots,half,roles));
    Check(half.All(c=>roles[c].Contains(ThemeOf(c.First(s=>!s.Empty))) && c.Where(s=>!s.Empty).Select(ThemeOf).Distinct().Count()==1),"planning again halfway keeps each chest's theme");
    // A locked-type slot is respected.
    var special=new TestInventory(3,"chest-special"); special[0]=new RestrictedSlot(special,"game:stone-only"); special[1].Itemstack=new(Make("game:stone-aa"),1); special[2].Itemstack=new(Make("game:stone-bb"),1);
    ThemeRun(Slots(special),[special],"restricted"); Check(special[0].Empty,"themed sorting respects restricted slots");
    // Nine themes in three to eight chests: the pairing search must not stall a frame either.
    for(int few=3;few<=8;few++)
    {
        var fewChests=Enumerable.Range(0,few).Select(i=>new TestInventory(500/few+8,$"chest-few{few}-{i}")).ToArray(); int made2=0;
        foreach(var x in walls[0].Take(430)) { fewChests[made2%few][made2/few].Itemstack=new(made[(string)x[2]!],Math.Min((int)x[3]!,made[(string)x[2]!].MaxStackSize)); made2++; }
        var fewSlots=Slots(fewChests); var fewPlan=new ThemePlanner(fewSlots,fewChests); long worst2=0; int moved=0;
        while(!fewPlan.Complete)
        {
            var st=Read(fewSlots); var tick=System.Diagnostics.Stopwatch.StartNew(); var m=fewPlan.Step(fewSlots,st); worst2=Math.Max(worst2,tick.ElapsedMilliseconds); if(m==null) continue; moved++;
            if(m.Swap) fewSlots[m.Target].Slot.TryFlipWith(fewSlots[m.Source].Slot); else { var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,m.Quantity); fewSlots[m.Source].Slot.TryPutInto(fewSlots[m.Target].Slot,ref op); }
            fewPlan.MoveCompleted(m);
        }
        int splits=fewSlots.Where(s=>!s.Slot.Empty).GroupBy(s=>ThemeOf(s.Slot)).Sum(g=>g.Select(s=>s.Inventory).Distinct().Count()-1);
        Console.WriteLine($"{few} chests of {fewChests[0].Count}: {moved} moves, {splits} theme splits, longest planner tick {worst2} ms"); Check(worst2<=80,"pairing search stays short, "+worst2+" ms");
    }
    // Forty chests at once.
    var many=Enumerable.Range(0,40).Select(i=>new TestInventory(27,$"chest-many-{i:D2}")).ToArray();
    foreach(var chest in many) for(int i=0;i<27;i++) if(rng.NextDouble()<0.7) { string code=codes[rng.Next(codes.Length)]; chest[i].Itemstack=new(made[code],rng.Next(1,made[code].MaxStackSize+1)); }
    var manySlots=Slots(many); var big=new ThemePlanner(manySlots,many); long worstTick=0; int n2=0; bool warm=false;
    while(!big.Complete)
    {
        var st=Read(manySlots); var tick=System.Diagnostics.Stopwatch.StartNew(); var m=big.Step(manySlots,st); if(warm) worstTick=Math.Max(worstTick,tick.ElapsedMilliseconds); warm=true;
        if(m==null) continue; n2++;
        if(m.Swap) manySlots[m.Target].Slot.TryFlipWith(manySlots[m.Source].Slot); else { var op=new ItemStackMoveOperation(null!,EnumMouseButton.Left,0,EnumMergePriority.AutoMerge,m.Quantity); manySlots[m.Source].Slot.TryPutInto(manySlots[m.Target].Slot,ref op); }
        big.MoveCompleted(m);
    }
    Console.WriteLine($"Forty chests: {n2} moves, longest planner tick {worstTick} ms"); Check(worstTick<=25,"planning forty chests does not stall a frame, "+worstTick+" ms");
}
Console.WriteLine($"PASS: {checks} assertions, real game merges/swaps, handbook + crafting planner, 25 randomized inventories, full 200-slot reverse sort, cross-chest conservation, attributes, capacity/restrictions, native packets, rate/cancel/latency, Harmony hooks. No live server/GUI test.");

public class TestInventory : InventoryGeneric
{
    public float Spoil=1;
    public override float GetTransitionSpeedMul(EnumTransitionType transType,ItemStack stack) => Spoil;
    public TestInventory(int count,string id) : base(count,id,null!) { Api=System.Reflection.DispatchProxy.Create<ICoreAPI,TestApi>(); InvNetworkUtil=new InventoryNetworkUtil(this,null!); }
    public override void DidModifyItemSlot(ItemSlot slot,ItemStack? stack=null) { }
}
public class TestItem : Item
{
    public TestItem() { api=System.Reflection.DispatchProxy.Create<ICoreAPI,TestApi>(); }
    public override string GetHeldItemName(ItemStack stack) => Code.Path;
    public override TransitionState[] UpdateAndGetTransitionStates(IWorldAccessor world,ItemSlot slot) => null!;
}
public class TestApi : System.Reflection.DispatchProxy
{
    protected override object? Invoke(System.Reflection.MethodInfo? method,object?[]? args) => null;
}
public class Stub : System.Reflection.DispatchProxy
{
    public readonly Dictionary<string,System.Func<object?[],object?>> Values=[];
    public static T Of<T>(out Stub stub) where T:class { var made=System.Reflection.DispatchProxy.Create<T,Stub>(); stub=(Stub)(object)made; return made; }
    protected override object? Invoke(System.Reflection.MethodInfo? method,object?[]? args)
    {
        if(Values.TryGetValue(method!.Name,out var value)) return value(args ?? []);
        var type=method.ReturnType; return type.IsValueType && type!=typeof(void) ? Activator.CreateInstance(type) : null;
    }
}
public class RecordingNetwork : System.Reflection.DispatchProxy
{
    public string? Method;
    public object?[]? Args;
    protected override object? Invoke(System.Reflection.MethodInfo? method,object?[]? args)
    { Method=method?.Name; Args=args; return null; }
}
public class RestrictedSlot : ItemSlot
{
    private readonly string accepted;
    public RestrictedSlot(InventoryBase inventory,string accepted) : base(inventory) { this.accepted=accepted; }
    public override bool CanHold(ItemSlot source) => source.Itemstack?.Collectible.Code.ToString()==accepted && base.CanHold(source);
    public override bool CanTakeFrom(ItemSlot source,EnumMergePriority priority=EnumMergePriority.AutoMerge) => CanHold(source) && base.CanTakeFrom(source,priority);
}
