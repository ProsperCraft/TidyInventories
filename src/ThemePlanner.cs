using System.Diagnostics;
using Vintagestory.API.Common;

namespace ProsperCraft.TidyInventories;

/// <summary>
/// Plans the whole storage at once: merges part stacks everywhere, gives each chest one theme, then puts every stack straight into its
/// final slot. A chest keeps the theme it already holds most of, so sorting again moves little or nothing. Carried items are only put
/// away; nothing is ever moved from a chest into the player's bags.
/// </summary>
public sealed class ThemePlanner : ISortPlanner
{
    private readonly HashSet<InventoryBase> chests;
    private readonly SortPlanner merge=new(false,true);
    private int[]? goal; // For the stack now in each slot: the slot it belongs in, or -1 for no goal, -2 for given up.
    private bool complete;
    /// <summary>Theme(s) of each chest once planned. Handed to the next planner if the job has to plan again halfway.</summary>
    public Dictionary<InventoryBase,int[]> Roles { get; }=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<InventoryBase,int[]>? earlier;
    public bool Complete => complete;
    /// <summary>Moves needed after merging, or -1 while that is not known yet.</summary>
    public int Planned { get; private set; }=-1;
    /// <summary>Carried stacks that do not fit in the chests.</summary>
    public int NoRoom { get; private set; }

    public ThemePlanner(IReadOnlyList<SlotAddress> slots,IEnumerable<InventoryBase> destinations,Dictionary<InventoryBase,int[]>? earlier=null)
    {
        chests=destinations.ToHashSet(); this.earlier=earlier;
        if(!slots.Any(s=>chests.Contains(s.Inventory))) throw new InvalidOperationException("No destination slots available.");
        // Merging fills earlier slots first, so chests must come before bags for items to flow only into chests.
        bool carried=false;
        foreach(var slot in slots) { if(!chests.Contains(slot.Inventory)) carried=true; else if(carried) throw new InvalidOperationException("Chests must come before carried storage."); }
    }
    public void MoveCompleted(SortMove move)
    {
        if(goal==null) { merge.MoveCompleted(move); return; }
        (goal[move.Source],goal[move.Target])=(move.Swap ? goal[move.Target] : -1,goal[move.Source]);
    }
    public void MoveRejected(SortMove move) { if(goal==null) merge.MoveRejected(move); else goal[move.Source]=-2; }
    public SortMove? Step(IReadOnlyList<SlotAddress> slots,StackState[] states,int checkBudget=8192)
    {
        if(complete) return null;
        if(goal==null)
        {
            var move=merge.Step(slots,states,checkBudget);
            if(move!=null || !merge.Complete) return move;
            goal=Layout(slots,states);
            Planned=Enumerable.Range(0,goal.Length).Count(i=>goal[i]>=0 && goal[i]!=i);
            return null;
        }
        // Every move below puts one stack in its final slot, where nothing disturbs it again, so this always ends.
        SortMove? swap=null;
        for(int from=0;from<goal.Length;from++)
        {
            int to=goal[from];
            if(to<0 || to==from) continue;
            var src=slots[from].Slot; var dst=slots[to].Slot;
            if(src.Empty) { goal[from]=-1; continue; }
            if(!src.CanTake() || !dst.CanHold(src) || src.StackSize>dst.MaxSlotStackSize) { goal[from]=-2; continue; }
            if(dst.Empty)
            {
                if(!dst.CanTakeFrom(src) || dst.GetRemainingSlotSpace(src.Itemstack)<src.StackSize) { goal[from]=-2; continue; }
                return new(from,to,src.StackSize,false);
            }
            // A bag item waits until its slot is empty: swapping would put a chest item in the bag.
            if(swap!=null || !chests.Contains(slots[from].Inventory)) continue;
            if(!dst.CanTake() || !src.CanHold(dst) || dst.StackSize>src.MaxSlotStackSize) { goal[from]=-2; continue; }
            swap=new(from,to,src.StackSize,true);
        }
        if(swap==null) complete=true;
        return swap;
    }

    private sealed class Chest { public required InventoryBase Inventory; public required int[] Slots; public int Room; public float Spoil=1; public readonly List<int> Stacks=[]; }
    private sealed class Group { public required List<int> Themes; public required List<int> Stacks; }

    private int[] Layout(IReadOnlyList<SlotAddress> slots,StackState[] states)
    {
        var all=Enumerable.Range(0,slots.Count).Where(i=>chests.Contains(slots[i].Inventory)).GroupBy(i=>slots[i].Inventory,ReferenceEqualityComparer.Instance)
            .Select(g=>new Chest { Inventory=(InventoryBase)g.Key!,Slots=g.ToArray(),Room=g.Count() })
            .OrderBy(c=>c.Inventory.InventoryID,StringComparer.Ordinal).ToArray();
        var at=new Dictionary<InventoryBase,int>(ReferenceEqualityComparer.Instance);
        for(int c=0;c<all.Length;c++) at[all[c].Inventory]=c;
        int Where(int i) => at.TryGetValue(slots[i].Inventory,out int c) ? c : -1;
        int ThemeOf(int i) => Themes.Theme(slots[i].Slot.Itemstack!.Collectible);
        var stacks=Enumerable.Range(0,slots.Count).Where(i=>!slots[i].Slot.Empty && Where(i)>=0).ToList();
        var bag=Enumerable.Range(0,slots.Count).Where(i=>!slots[i].Slot.Empty && Where(i)<0).ToList();
        int free=all.Sum(c=>c.Room)-stacks.Count;
        NoRoom=Math.Max(0,bag.Count-free);
        stacks.AddRange(bag.Take(free));

        // How fast food spoils in each chest: storage vessels and cellars keep it longer.
        var food=stacks.Where(i=>ThemeOf(i)==Themes.Food).Select(i=>slots[i].Slot.Itemstack!).FirstOrDefault();
        if(food!=null) foreach(var chest in all) try { chest.Spoil=chest.Inventory.GetTransitionSpeedMul(EnumTransitionType.Perish,food); } catch { chest.Spoil=1; }
        bool coolSpot=all.Max(c=>c.Spoil)-all.Min(c=>c.Spoil)>0.05f;

        // A few stacks of something join a related theme instead of taking a whole chest.
        var byTheme=stacks.GroupBy(ThemeOf).ToDictionary(g=>g.Key,g=>g.ToList());
        foreach(int theme in byTheme.Keys.Where(t=>byTheme[t].Count<4).OrderBy(t=>byTheme[t].Count).ThenBy(t=>t).ToArray())
        {
            int relative=Themes.Relative[theme];
            if((theme==Themes.Food && coolSpot) || (relative==Themes.Food && coolSpot) || !byTheme.TryGetValue(relative,out var host) || byTheme[theme].Count>=4) continue;
            host.AddRange(byTheme[theme]); byTheme.Remove(theme);
        }
        var groups=byTheme.OrderBy(p=>p.Key).Select(p=>new Group { Themes=[p.Key],Stacks=p.Value }).ToList();
        long Fit(Group g,int c)
        {
            long value=100L*g.Stacks.Count(i=>Where(i)==c);
            if(earlier!=null && earlier.TryGetValue(all[c].Inventory,out var role) && role.Intersect(g.Themes).Any()) value+=100000;
            if(g.Themes.Contains(Themes.Food)) value-=(long)(800*all[c].Spoil*g.Stacks.Count(i=>ThemeOf(i)==Themes.Food));
            return value;
        }
        if(!(groups.Count<=all.Length && OneThemeEach(groups,all,Fit)) && !Share(groups,all,Fit) && !OneThemeEach(Smallest(groups,all.Length),all,Fit)) InLine();

        var result=new int[slots.Count]; Array.Fill(result,-1);
        var sources=new Dictionary<(string,int),Queue<int>>();
        var open=new List<(int Slot,(string,int) Key)>();
        foreach(var chest in all)
        {
            Roles[chest.Inventory]=chest.Stacks.GroupBy(ThemeOf).OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key).Select(g=>g.Key).ToArray();
            var ordered=chest.Stacks.OrderBy(i=>states[i],Comparer<StackState>.Create((x,y)=>StackState.Compare(x,y,true))).ToArray();
            for(int n=0;n<ordered.Length;n++)
            {
                var key=(states[ordered[n]].Identity,states[ordered[n]].Quantity); int slot=chest.Slots[n];
                // Equal stacks are interchangeable: one that is already right stays put.
                if(states[slot].Identity==key.Identity && states[slot].Quantity==key.Quantity) result[slot]=slot;
                else open.Add((slot,key));
            }
        }
        foreach(int i in stacks)
        {
            if(result[i]==i) continue;
            var key=(states[i].Identity,states[i].Quantity);
            if(!sources.TryGetValue(key,out var queue)) sources[key]=queue=new();
            queue.Enqueue(i);
        }
        foreach(var (slot,key) in open) if(sources.TryGetValue(key,out var queue) && queue.TryDequeue(out int from)) result[from]=slot;
        return result;

        // Themes that have to share: try every pairing and take the best one that fits, weighing related themes and what is already in place.
        bool Share(List<Group> groups,Chest[] all,System.Func<Group,int,long> fit)
        {
            var left=Enumerable.Range(0,all.Length).ToList(); var room=all.Select(c=>c.Slots.Length).OrderDescending().ToArray();
            for(int parts=Math.Min(groups.Count,all.Length);parts>0;parts--)
            {
                var found=new List<(long Cost,int[] Part)>(); Split(new int[groups.Count],0,0);
                (long Value,List<Group> Groups,int[] Match)? best=null;
                foreach(var (cost,part) in found.OrderBy(f=>f.Cost).Take(400).Concat(found.OrderBy(f=>f.Cost).Skip(400).Where(f=>Current(f.Part))))
                {
                    var shared=Join(part,parts); var match=Assign(shared,left,all,fit); if(match==null) continue;
                    long value=shared.Select((g,i)=>fit(g,match[i])).Sum()-100*cost;
                    if(best==null || value>best.Value.Value) best=(value,shared,match);
                }
                if(best==null) continue;
                for(int g=0;g<best.Value.Groups.Count;g++) Fill(best.Value.Groups[g],[best.Value.Match[g]]);
                return true;

                void Split(int[] part,int at,int used)
                {
                    if(parts-used>groups.Count-at) return;
                    if(at==groups.Count)
                    {
                        var size=new int[parts]; for(int i=0;i<at;i++) size[part[i]]+=groups[i].Stacks.Count;
                        if(size.OrderDescending().Zip(room).Any(p=>p.First>p.Second)) return;
                        long cost=0;
                        for(int i=0;i<at;i++) for(int j=0;j<i;j++) if(part[i]==part[j]) cost+=Themes.Distance(groups[i].Themes[0],groups[j].Themes[0])*Math.Min(groups[i].Stacks.Count,groups[j].Stacks.Count);
                        found.Add((cost,(int[])part.Clone())); return;
                    }
                    for(int p=0;p<=Math.Min(used,parts-1);p++) { part[at]=p; Split(part,at+1,Math.Max(used,p+1)); }
                }
            }
            return false;
            List<Group> Join(int[] part,int parts) => Enumerable.Range(0,parts).Select(p=>{
                var own=groups.Where((_,i)=>part[i]==p).ToArray(); return new Group { Themes=own.SelectMany(g=>g.Themes).ToList(),Stacks=own.SelectMany(g=>g.Stacks).ToList() }; }).ToList();
            // The pairing the chests have now, judged by where most of each theme is.
            bool Current(int[] part)
            {
                var home=groups.Select(g=>left.OrderByDescending(c=>g.Stacks.Count(i=>Where(i)==c)).First()).ToArray();
                for(int i=0;i<part.Length;i++) for(int j=0;j<i;j++) if((part[i]==part[j])!=(home[i]==home[j])) return false;
                return true;
            }
        }
        List<Group> Smallest(List<Group> groups,int most)
        {
            var list=groups.Select(g=>new Group { Themes=[..g.Themes],Stacks=[..g.Stacks] }).ToList();
            while(list.Count>most)
            {
                var small=list.OrderBy(g=>g.Stacks.Count).ThenBy(g=>g.Themes[0]).Take(2).ToArray();
                small[1].Themes.AddRange(small[0].Themes); small[1].Stacks.AddRange(small[0].Stacks); list.Remove(small[0]);
            }
            return list;
        }
        // Too full or too small for whole themes: lay all themes end to end, so each one is only cut where a chest ends.
        void InLine()
        {
            foreach(var chest in all) { chest.Room=chest.Slots.Length; chest.Stacks.Clear(); }
            var line=new Queue<int>(stacks.OrderBy(i=>coolSpot && ThemeOf(i)==Themes.Food ? 0 : 1).ThenBy(i=>states[i],Comparer<StackState>.Create((x,y)=>StackState.Compare(x,y,true))));
            foreach(var chest in all.OrderBy(c=>coolSpot ? c.Spoil : 0)) while(chest.Room>0 && line.TryDequeue(out int i)) { chest.Stacks.Add(i); chest.Room--; }
        }
        bool OneThemeEach(List<Group> groups,Chest[] all,System.Func<Group,int,long> fit)
        {
            var left=Enumerable.Range(0,all.Length).ToList();
            var single=groups.ToList(); var large=new List<(Group,int[])>();
            while(true)
            {
                var next=single.Where(g=>!left.Any(c=>all[c].Slots.Length>=g.Stacks.Count)).OrderByDescending(g=>g.Stacks.Count).ThenBy(g=>g.Themes[0]).FirstOrDefault();
                int[]? match=null;
                if(next==null)
                {
                    if(single.Count==0) break;
                    if(single.Count<=left.Count) match=Assign(single,left,all,fit);
                    if(match!=null) { for(int g=0;g<single.Count;g++) large.Add((single[g],[left[match[g]]])); break; }
                    next=single.OrderByDescending(g=>g.Stacks.Count).ThenBy(g=>g.Themes[0]).First();
                }
                // This theme needs several chests; leave at least one for each other theme.
                var take=new List<int>(); int room=0;
                foreach(int c in left.OrderByDescending(c=>fit(next,c)).ThenByDescending(c=>all[c].Slots.Length).ThenBy(c=>c))
                {
                    if(room>=next.Stacks.Count) break;
                    take.Add(c); room+=all[c].Slots.Length;
                }
                if(room<next.Stacks.Count || left.Count-take.Count<single.Count-1) return false;
                large.Add((next,take.ToArray())); single.Remove(next); left.RemoveAll(take.Contains);
            }
            foreach(var (group,own) in large) Fill(group,own);
            return true;
        }
        // Spread one group over its chests, keeping items of one kind together and, where possible, where they already are.
        void Fill(Group group,int[] own)
        {
            foreach(var kind in group.Stacks.GroupBy(i=>Themes.SortKey(slots[i].Slot.Itemstack!.Collectible),StringComparer.Ordinal).OrderByDescending(k=>k.Count()).ThenBy(k=>k.Key,StringComparer.Ordinal))
            {
                var rest=kind.ToList();
                int Here(int c) => rest.Count(i=>Where(i)==c);
                var ranked=own.OrderByDescending(Here).ThenByDescending(c=>all[c].Room).ThenBy(c=>c).ToArray();
                int whole=Array.FindIndex(ranked,c=>all[c].Room>=rest.Count);
                if(whole>=0) { all[ranked[whole]].Stacks.AddRange(rest); all[ranked[whole]].Room-=rest.Count; continue; }
                // First keep what is already there, then use whatever room is left.
                foreach(bool stay in new[] { true,false }) foreach(int c in ranked)
                {
                    var part=rest.Where(i=>!stay || Where(i)==c).Take(all[c].Room).ToArray();
                    all[c].Stacks.AddRange(part); all[c].Room-=part.Length; rest.RemoveAll(part.Contains);
                }
            }
        }
    }

    /// <summary>Best one-to-one match of groups to chests (Hungarian method), or null when some group cannot fit.</summary>
    private static int[]? Assign(List<Group> groups,List<int> left,Chest[] all,System.Func<Group,int,long> fit)
    {
        const long No=1L<<40;
        int n=groups.Count,m=left.Count;
        var cost=new long[n+1,m+1];
        for(int g=1;g<=n;g++) for(int c=1;c<=m;c++)
        {
            int size=all[left[c-1]].Slots.Length,count=groups[g-1].Stacks.Count;
            // Prefer what is already there, then a little spare room, then not wasting a large chest on a small theme.
            cost[g,c]=size<count ? No : -1000*fit(groups[g-1],left[c-1])+(size-count<2 ? 100000 : 0)+(size-count);
        }
        var u=new long[n+1]; var v=new long[m+1]; var p=new int[m+1]; var way=new int[m+1];
        for(int g=1;g<=n;g++)
        {
            p[0]=g; int j=0; var min=new long[m+1]; Array.Fill(min,long.MaxValue/4); var used=new bool[m+1];
            do
            {
                used[j]=true; int row=p[j],best=0; long delta=long.MaxValue/4;
                for(int c=1;c<=m;c++)
                {
                    if(used[c]) continue;
                    long current=cost[row,c]-u[row]-v[c];
                    if(current<min[c]) { min[c]=current; way[c]=j; }
                    if(min[c]<delta) { delta=min[c]; best=c; }
                }
                for(int c=0;c<=m;c++) if(used[c]) { u[p[c]]+=delta; v[c]-=delta; } else min[c]-=delta;
                j=best;
            } while(p[j]!=0);
            do { int back=way[j]; p[j]=p[back]; j=back; } while(j!=0);
        }
        var result=new int[n];
        for(int c=1;c<=m;c++) if(p[c]!=0) { if(cost[p[c],c]>=No) return null; result[p[c]-1]=c-1; }
        return result;
    }
    /// <summary>One line per chest for the chat, for example "stone and earth 83 of 100".</summary>
    public IEnumerable<(InventoryBase Chest,string Text)> Report(IReadOnlyList<SlotAddress> slots) => slots.Where(s=>chests.Contains(s.Inventory))
        .GroupBy(s=>s.Inventory,ReferenceEqualityComparer.Instance).Select(g=>{
            var chest=(InventoryBase)g.Key!; int used=g.Count(s=>!s.Slot.Empty);
            string name=used==0 ? "empty" : string.Join(" + ",Roles.GetValueOrDefault(chest,[]).Take(3).Select(t=>Themes.Names[t]));
            return (chest,used==0 ? "empty" : $"{name}, {used} of {g.Count()}");
        });
}
