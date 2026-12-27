using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace ProsperCraft.TidyInventories;

public sealed partial class TidySystem
{
    private sealed class Opening
    {
        public required Queue<InventoryBase> Candidates;
        public readonly List<InventoryBase> Opened=[];
        public readonly List<InventoryBase> Pending=[];
        public bool Sent;
        public long SentAt;
        public int Skipped;
        /// <summary>Runs after opening instead of sorting. Receives the open containers and the skipped count.</summary>
        public Action<InventoryBase[],int>? Then;
    }
    private Opening? opening;

    private TextCommandResult BeginNearby()
    {
        if(tickId==0 || !SafeContext()) return TextCommandResult.Error("Use this in a focused survival world with an empty cursor.");
        if(job!=null || opening!=null || craft!=null) return TextCommandResult.Error("Already working. Use .tidy stop to cancel first.");
        try
        {
            var selected=NearbyCandidates();
            if(selected.Length==0) return TextCommandResult.Error(config.OpenChestsBehindWalls ? "No supported storage within reach." : "No supported storage within reach that you can see.");
            opening=new Opening { Candidates=new Queue<InventoryBase>(selected) };
            Tell($"Opening {selected.Length} nearby container(s), then sorting and depositing backpack contents. Escape or .tidy stop cancels.");
            return TextCommandResult.Success(status);
        }
        catch(Exception ex) { Stop("Cannot sort: "+ex.Message); return TextCommandResult.Error(status); }
    }

    /// <summary>Supported containers to use, nearest first: those already open, plus those <see cref="ReachableSelection"/> allows.</summary>
    private InventoryBase[] NearbyCandidates()
    {
        var player=api.World.Player;
        var opened=player.InventoryManager.OpenedInventories;
        var center=player.Entity.Pos.AsBlockPos;
        int radius=(int)Math.Ceiling(player.WorldData.PickingRange)+2;
        var candidates=new List<InventoryBase>();
        for(int x=-radius;x<=radius;x++) for(int y=-radius;y<=radius;y++) for(int z=-radius;z<=radius;z++)
        {
            if(api.World.BlockAccessor.GetBlockEntity(center.AddCopy(x,y,z)) is not BlockEntityGenericTypedContainer container) continue;
            var inv=container.Inventory;
            if(!IsChest(inv)) continue;
            if((opened.Contains(inv) && WithinServerReach(inv)) || ReachableSelection(inv)!=null) candidates.Add(inv);
        }
        return candidates.Distinct().OrderBy(inv=>inv.Pos!.ToVec3d().SquareDistanceTo(player.Entity.Pos.XYZ)).ToArray();
    }

    /// <summary>
    /// A selection for right-clicking this container, or null when it should not be opened: out of reach, claimed, or
    /// (unless OpenChestsBehindWalls is set) not in view. "In view" means a line from the eye reaches it before any
    /// other block, as a real right-click needs. The server itself only checks distance, so with the setting on, the aim
    /// point nearest the eye stands in for a real hit.
    /// </summary>
    private BlockSelection? ReachableSelection(InventoryBase inventory)
    {
        var player=api.World.Player;
        var pos=inventory.Pos;
        if(pos==null || !IsChest(inventory)) return null;
        // A little inside the server's limit, since the player may shift slightly before the packets arrive.
        if(EyeDistance(pos)>Math.Max(1,player.WorldData.PickingRange-ReachMargin)) return null;
        if(api.World.Claims.TestAccess(player,pos,EnumBlockAccessFlags.Use)!=EnumWorldAccessResponse.Granted) return null;
        var eye=EyePosition();
        var boxes=SelectionBoxes(pos);
        BlockSelection? best=null; double bestDist=double.MaxValue;
        for(int b=0;b<boxes.Length;b++)
        {
            int f=0;
            foreach(var point in BoxAimPoints(boxes[b]))
            {
                var face=AimFaces[f++];
                var end=pos.ToVec3d().Add(point);
                BlockSelection? ray=null; EntitySelection? entity=null;
                api.World.RayTraceForSelection(eye,end,ref ray,ref entity);
                if(entity==null && ray!=null && ray.Position.Equals(pos)) return ray;
                double d=end.SquareDistanceTo(eye);
                if(d>=bestDist) continue;
                bestDist=d;
                best=new BlockSelection { Position=pos.Copy(),Face=face,HitPosition=point.Clone(),SelectionBoxIndex=b,Block=api.World.BlockAccessor.GetBlock(pos) };
            }
        }
        return config.OpenChestsBehindWalls ? best : null;
    }

    /// <summary>The server's own reach test for an opened container (picking range plus its usual slack), so a job only
    /// stops when the server would really refuse further moves.</summary>
    private bool WithinServerReach(InventoryBase inventory) =>
        inventory.Pos is { } pos && EyeDistance(pos)<=api.World.Player.WorldData.PickingRange+0.25;

    private Vec3d EyePosition() { var entity=api.World.Player.Entity; return entity.Pos.XYZ.AddCopy(entity.LocalEyePos); }

    /// <summary>Distance from the eye to the nearest selection box of a block; infinite in another dimension.</summary>
    private double EyeDistance(BlockPos pos)
    {
        if(pos.dimension!=api.World.Player.Entity.Pos.Dimension) return double.PositiveInfinity;
        var eye=EyePosition();
        return SelectionBoxes(pos).Min(b=>b.ToDouble().Translate(pos.X,pos.Y,pos.Z).ShortestDistanceFrom(eye.X,eye.Y,eye.Z));
    }

    private Cuboidf[] SelectionBoxes(BlockPos pos)
    {
        Cuboidf[]? boxes=null;
        try { boxes=api.World.BlockAccessor.GetBlock(pos).GetSelectionBoxes(api.World.BlockAccessor,pos); } catch { }
        return boxes is { Length:>0 } ? boxes : [new Cuboidf(0,0,0,1,1,1)];
    }

    private const double ReachMargin=0.15;
    private static readonly BlockFacing[] AimFaces=[BlockFacing.UP,BlockFacing.WEST,BlockFacing.EAST,BlockFacing.NORTH,BlockFacing.SOUTH,BlockFacing.DOWN,BlockFacing.UP];

    /// <summary>A point just inside the middle of each face of a selection box, then its centre.</summary>
    public static IEnumerable<Vec3d> BoxAimPoints(Cuboidf box)
    {
        double cx=(box.X1+box.X2)/2, cy=(box.Y1+box.Y2)/2, cz=(box.Z1+box.Z2)/2;
        double ix=Math.Min(0.02,(box.X2-box.X1)/4), iy=Math.Min(0.02,(box.Y2-box.Y1)/4), iz=Math.Min(0.02,(box.Z2-box.Z1)/4);
        yield return new Vec3d(cx,box.Y2-iy,cz);   // top first: usually the face a standing player sees
        yield return new Vec3d(box.X1+ix,cy,cz); yield return new Vec3d(box.X2-ix,cy,cz);
        yield return new Vec3d(cx,cy,box.Z1+iz); yield return new Vec3d(cx,cy,box.Z2-iz);
        yield return new Vec3d(cx,box.Y1+iy,cz);
        yield return new Vec3d(cx,cy,cz);
    }

    private void AdvanceOpening()
    {
        var current=opening!;
        long now=Environment.TickCount64;
        var manager=api.World.Player.InventoryManager;
        if(!current.Sent)
        {
            if(!SafeContext() || now<pauseUntil) return;
            // Send every open request in one go; each container is asked once, never retried (a second open would close it).
            bool position=false;
            while(current.Candidates.TryDequeue(out var inv))
            {
                if(inv.PutLocked || inv.TakeLocked) { current.Skipped++; continue; }
                if(manager.OpenedInventories.Contains(inv)) { current.Opened.Add(inv); continue; }
                var selection=ReachableSelection(inv);
                if(selection==null) { current.Skipped++; continue; }
                if(!position) { api.Network.SendPlayerPositionPacket(); position=true; }
                // Complete a normal instantaneous right-click, without leaving the server's HandUse active.
                api.Network.SendPacketClient(SortPackets.ContainerInteraction(selection,manager.ActiveHotbarSlotNumber,true));
                api.Network.SendPacketClient(SortPackets.ContainerInteraction(selection,manager.ActiveHotbarSlotNumber,false));
                current.Pending.Add(inv);
            }
            current.Sent=true; current.SentAt=now;
        }
        current.Pending.RemoveAll(inv=>{
            if(!manager.OpenedInventories.Contains(inv) || inv.InvNetworkUtil.PauseInventoryUpdates) return false;
            current.Opened.Add(inv); return true;
        });
        if(current.Pending.Count>0)
        {
            if(now-current.SentAt<config.TimeoutMs)
            {
                status=$"Opening nearby storage: {current.Opened.Count} ready, {current.Pending.Count} waiting.";
                return;
            }
            current.Skipped+=current.Pending.Count; current.Pending.Clear();
        }
        var chests=current.Opened.Where(inv=>manager.OpenedInventories.Contains(inv) && IsChest(inv) && WithinServerReach(inv)).Distinct().ToArray();
        opening=null;
        if(current.Then!=null) { current.Then(chests,current.Skipped); return; }
        if(chests.Length==0) { Tell("No containers opened and remained available. Check access and reach."); return; }
        CreateJob(chests.Concat(CarriedStorage()).Distinct().ToArray(),null,true,chests,true);
        Tell($"Sorting {chests.Length} nearby container(s) by theme and putting your backpack items away; {current.Skipped} container(s) skipped. Your hotbar is left alone.");
    }
}
