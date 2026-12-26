using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.API.Client;

namespace ProsperCraft.TidyInventories;

public static class SortPackets
{
    public static void Send(IClientNetworkAPI network,object packet,InventoryBase? container)
    {
        if(container?.Pos is { } pos) network.SendBlockEntityPacketWithOffset(pos.X,pos.InternalY,pos.Z,0,packet);
        else network.SendPacketClient(packet);
    }
    public static Packet_Client ContainerInteraction(BlockSelection selection,int activeSlot,bool start) => new() {
        Id=25,HandInteraction=new Packet_ClientHandInteraction {
            MouseButton=2,SlotId=activeSlot,X=selection.Position.X,Y=selection.Position.InternalY,Z=selection.Position.Z,
            OnBlockFace=selection.Face.Index,SelectionBoxIndex=selection.SelectionBoxIndex,SelectionBoxId=selection.SelectionBoxId,
            HitX=CollectibleNet.SerializeDoublePrecise(selection.HitPosition.X),HitY=CollectibleNet.SerializeDoublePrecise(selection.HitPosition.Y),HitZ=CollectibleNet.SerializeDoublePrecise(selection.HitPosition.Z),
            UseType=(int)EnumHandInteract.BlockInteract,EnumHandInteract=(int)(start ? EnumHandInteractNw.StartBlockUse : EnumHandInteractNw.StopBlockUse),
            UsingCount=0,FirstEvent=0,CancelReason=(int)EnumItemUseCancelReason.ReleasedMouse
        }
    };
    /// <summary>Plain partial or whole stack move between two slots, the same packet the game sends for a normal transfer.</summary>
    public static Packet_Client Move(SlotAddress source,SlotAddress target,int quantity) => new() { Id = 8, MoveItemstack = new Packet_MoveItemstack {
        SourceInventoryId = source.Inventory.InventoryID, SourceSlot = source.Index, SourceLastChanged = source.Inventory.LastChanged,
        TargetInventoryId = target.Inventory.InventoryID, TargetSlot = target.Index, TargetLastChanged = target.Inventory.LastChanged,
        Quantity = quantity, MouseButton = (int)EnumMouseButton.Left, Modifiers = 0, Priority = (int)EnumMergePriority.AutoMerge
    }};
    public static object Create(SortMove move,IReadOnlyList<SlotAddress> slots)
    {
        var source = slots[move.Source]; var target = slots[move.Target];
        if (move.Swap) return target.Inventory.InvNetworkUtil.GetFlipSlotsPacket(source.Inventory,source.Index,target.Index);
        // Same packet as PlayerInventoryManager.TryTransferTo, without its speculative local mutation.
        return Move(source,target,move.Quantity);
    }
}
