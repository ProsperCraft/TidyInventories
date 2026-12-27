using System.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace ProsperCraft.TidyInventories;

public sealed class SortConfig
{
    public int IntervalMs { get; set; } = 750;
    public int TimeoutMs { get; set; } = 6000;
    /// <summary>Pause after each confirmed crafting-grid move. Crafting needs few moves, so it uses a shorter pause than sorting.</summary>
    public int CraftIntervalMs { get; set; } = 250;
    /// <summary>Also open containers in reach that the player cannot see. Off by default, since some servers may object.</summary>
    public bool OpenChestsBehindWalls { get; set; }
    /// <summary>Write every single item move to client-main.log, for troubleshooting.</summary>
    public bool LogEveryMove { get; set; }
    public void Normalize() { IntervalMs = Math.Clamp(IntervalMs,250,5000); TimeoutMs = Math.Clamp(TimeoutMs,4000,30000); CraftIntervalMs = Math.Clamp(CraftIntervalMs,100,5000); }
}

public sealed record SlotAddress(InventoryBase Inventory,int Index,ItemSlot Slot)
{
    public string Key => Inventory.InventoryID + ":" + Index;
}
/// <param name="Kind">Theme and kind of item, for grouping inside chests. Not part of what makes two stacks equal.</param>
public sealed record StackState(string Identity,string Order,int Quantity,string MergeState = "",string Kind = "")
{
    public static StackState Read(ItemSlot slot)
    {
        var stack = slot.Itemstack;
        if (stack == null) return new("","",0);
        if (stack.StackSize <= 0 || stack.Collectible?.Code == null) throw new InvalidOperationException("An inventory stack is not ready.");
        // Use the game's merge identity; do not let normal aging/temperature updates cancel every job.
        var mergeAttributes = stack.Attributes.Clone();
        mergeAttributes.RemoveAttribute("toolMode"); mergeAttributes.RemoveAttribute("renderVariant");
        string mergeState = SafeCanonical(mergeAttributes.ToJsonToken());
        var attributes = stack.Attributes.Clone();
        foreach (string key in GlobalConstants.IgnoredStackAttributes) attributes.RemoveAttribute(key);
        string canonical = SafeCanonical(attributes.ToJsonToken());
        string identity = $"{(int)stack.Class}:{stack.Collectible.Code}:{canonical}";
        return new(identity,stack.GetName().ToUpperInvariant()+"\0"+identity,stack.StackSize,mergeState,Themes.SortKey(stack.Collectible));
    }
    private static JToken Canonical(JToken value) => value switch
    {
        JObject obj => new JObject(obj.Properties().OrderBy(p=>p.Name,StringComparer.Ordinal).Select(p=>new JProperty(p.Name,Canonical(p.Value)))),
        JArray array => new JArray(array.Select(Canonical)), _ => value.DeepClone()
    };
    private static string SafeCanonical(string raw)
    {
        try { return Canonical(JToken.Parse(raw)).ToString(Formatting.None); }
        catch (JsonReaderException)
        {
            // Some older/modded attributes emit unescaped strings from ToJsonToken().
            // Preserve them as opaque identity data instead of aborting the whole sort.
            return new JValue(raw).ToString(Formatting.None);
        }
    }
    public bool Same(StackState other) => Quantity == other.Quantity && Identity == other.Identity;
    public static int Compare(StackState a,StackState b,bool byKind = false)
    {
        if (a.Quantity == 0) return b.Quantity == 0 ? 0 : 1;
        if (b.Quantity == 0) return -1;
        int order = byKind ? StringComparer.Ordinal.Compare(a.Kind,b.Kind) : 0;
        if (order == 0) order = StringComparer.Ordinal.Compare(a.Order,b.Order);
        return order != 0 ? order : b.Quantity.CompareTo(a.Quantity);
    }
}

public sealed record SortMove(int Source,int Target,int Quantity,bool Swap)
{
    public StackState[] Expected(StackState[] before)
    {
        var result = (StackState[])before.Clone();
        if (Swap) (result[Source],result[Target]) = (result[Target],result[Source]);
        else
        {
            int remaining = before[Source].Quantity-Quantity;
            result[Source] = remaining == 0 ? new("","",0) : before[Source] with { Quantity = remaining };
            result[Target] = before[Source] with { Quantity = before[Target].Quantity+Quantity };
        }
        return result;
    }
}

public enum TransferObservation { Waiting, Confirmed, Conflict }
public static class TransferObserver
{
    public static string Describe(SortMove move,StackState[] state,StackState[] before,StackState[] expected)
    {
        string Slot(int index) => $"{before[index].Quantity} to {state[index].Quantity} (expected {expected[index].Quantity}; " +
            (state[index].Same(expected[index]) ? "confirmed" : state[index].Same(before[index]) ? "unchanged" : "different") + ")";
        return $"source {Slot(move.Source)}, target {Slot(move.Target)}";
    }
    public static TransferObservation Observe(StackState[] state,StackState[] before,StackState[] expected)
    {
        if(state.Length!=before.Length || state.Length!=expected.Length) return TransferObservation.Conflict;
        bool confirmed=true;
        for(int i=0;i<state.Length;i++)
        {
            bool after=state[i].Same(expected[i]);
            confirmed &= after;
            if(!after && !state[i].Same(before[i])) return TransferObservation.Conflict;
        }
        return confirmed ? TransferObservation.Confirmed : TransferObservation.Waiting;
    }
}

// Only full, authoritative snapshots of both inventories can establish that a request
// left every selected slot unchanged. A timeout or a single slot notification cannot.
public sealed class TransferReplies(string sourceId,string targetId)
{
    private bool sourceReceived,targetReceived;
    public void Received(string inventoryId)
    {
        sourceReceived |= inventoryId==sourceId;
        targetReceived |= inventoryId==targetId;
    }
    public bool Refused(StackState[] state,StackState[] before) => sourceReceived && targetReceived &&
        state.Length==before.Length && state.Zip(before).All(pair=>pair.First.Same(pair.Second));
}

// Incremental planning bounds work per game tick, including a completely full group.
public interface ISortPlanner
{
    bool Complete { get; }
    void MoveCompleted(SortMove move);
    void MoveRejected(SortMove move);
    SortMove? Step(IReadOnlyList<SlotAddress> slots,StackState[] states,int checkBudget = 8192);
}
public sealed class SortPlanner(bool withinInventory = false,bool mergeOnly = false,bool byKind = false) : ISortPlanner
{
    private int phase, target, source = 1, best = -1;
    public bool Complete => phase >= (mergeOnly ? 1 : 2);
    public void MoveCompleted(SortMove move)
    {
        phase = move.Swap ? 1 : 0;
        target = move.Target + (move.Swap ? 1 : 0); source = target+1; best = -1;
    }
    public void MoveRejected(SortMove move)
    {
        // Merge scans already advanced source; swaps retain a selected best candidate.
        if(move.Swap) { target++; source=target+1; best=-1; }
    }
    private IReadOnlyList<SlotAddress>? groupedFor;
    private bool grouped;
    /// <summary>True when each inventory's slots are contiguous, as Capture produces them. Checked once per slot list.</summary>
    private bool SlotsGrouped(IReadOnlyList<SlotAddress> slots)
    {
        if (ReferenceEquals(groupedFor,slots)) return grouped;
        var seen = new HashSet<InventoryBase>(ReferenceEqualityComparer.Instance);
        grouped = true;
        for (int i = 0; i < slots.Count && grouped; i++)
            if ((i == 0 || !ReferenceEquals(slots[i].Inventory,slots[i-1].Inventory)) && !seen.Add(slots[i].Inventory)) grouped = false;
        groupedFor = slots;
        return grouped;
    }
    public SortMove? Step(IReadOnlyList<SlotAddress> slots,StackState[] states,int checkBudget = 8192)
    {
        var watch = Stopwatch.StartNew();
        int checks = 0;
        while (!Complete && checks++ < checkBudget && watch.ElapsedMilliseconds < 3)
        {
            if (target >= slots.Count-1) { phase++; target = 0; source = 1; best = -1; continue; }
            if (source >= slots.Count)
            {
                if (phase == 1 && best >= 0) return new(best,target,states[best].Quantity,true);
                target++; source = target+1; best = -1; continue;
            }
            int from = source++;
            if (withinInventory && !ReferenceEquals(slots[from].Inventory,slots[target].Inventory))
            {
                // Captured slots are grouped by inventory, so once a later slot leaves target's inventory none of the rest can match.
                if (from > target && SlotsGrouped(slots)) source = slots.Count;
                continue;
            }
            var src = slots[from].Slot; var dst = slots[target].Slot;
            if (src.Empty) continue;
            if (phase == 0)
            {
                if (dst.Empty || states[from].Identity != states[target].Identity || states[from].MergeState != states[target].MergeState || !src.CanTake() || !dst.CanHold(src) || !dst.CanTakeFrom(src)) continue;
                int quantity = Math.Min(src.StackSize,Math.Min(dst.GetRemainingSlotSpace(src.Itemstack),
                    dst.Itemstack.Collectible.GetMergableQuantity(dst.Itemstack,src.Itemstack,EnumMergePriority.AutoMerge)));
                if (quantity > 0) return new(from,target,quantity,false);
            }
            else if (StackState.Compare(states[from],states[target],byKind) < 0 && (best < 0 || StackState.Compare(states[from],states[best],byKind) < 0))
            {
                if (!src.CanTake() || !dst.CanHold(src) || src.StackSize > dst.MaxSlotStackSize) continue;
                if (!dst.Empty && (!dst.CanTake() || !src.CanHold(dst) || dst.StackSize > src.MaxSlotStackSize)) continue;
                best = from;
            }
        }
        return null;
    }
}

// Shared across jobs: repeatedly clicking cannot bypass the interval or an outstanding request.
public sealed class TransferPacer
{
    public long NextSendAt { get; private set; }
    public long SentAt { get; private set; }
    public bool InFlight { get; private set; }
    private long quarantineUntil;
    public bool Ready(long now) => !InFlight && now >= NextSendAt && now >= quarantineUntil;
    public void Sent(long now,int interval) { InFlight = true; SentAt = now; NextSendAt = now+interval; }
    public void Confirmed(long now,int interval)
    {
        InFlight = false;
        // Add a quiet interval after the response; lag slows the sorter instead of causing catch-up bursts.
        NextSendAt = Math.Max(NextSendAt,now+Math.Max(interval,Math.Min(5000,now-SentAt)));
    }
    public void Cancel(long now,int timeout)
    {
        if (InFlight) quarantineUntil = Math.Max(quarantineUntil,Math.Max(now,SentAt+timeout));
        InFlight = false;
    }
}
