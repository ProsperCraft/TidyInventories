using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace ProsperCraft.TidyInventories;

/// <summary>Broad groups a person would use to label chests. The kind (first word of the item's code) groups items inside one.</summary>
public static class Themes
{
    public const int Stone=0, Metal=1, Wood=2, Creature=3, Plants=4, Food=5, Tools=6, Clothes=7, Decor=8, Count=9;
    public static readonly string[] Names=["stone and earth","metal, ore and machine parts","wood and fibre","leather, bone and creature parts",
        "plants and seeds","food","tools and weapons","clothes, books and keepsakes","light, furniture and decor"];
    /// <summary>Where a theme goes when there is too little of it to deserve its own chest.</summary>
    public static readonly int[] Relative=[Decor,Stone,Decor,Clothes,Food,Plants,Decor,Decor,Tools];
    /// <summary>How odd it is to find two themes in one chest: 1 for related ones, 4 for unrelated ones.</summary>
    public static int Distance(int a,int b)
    {
        if(a>b) (a,b)=(b,a);
        return (a,b) switch { (Plants,Food) or (Tools,Decor) or (Clothes,Decor) => 1,
            (Stone,Metal) or (Metal,Tools) or (Wood,Plants) or (Wood,Decor) or (Creature,Clothes) or (Creature,Food) or (Tools,Clothes) => 2, _ => 4 };
    }
    private static readonly Dictionary<string,int> Words=new(StringComparer.Ordinal);
    static Themes()
    {
        void Add(int theme,string words) { foreach(var word in words.Split(' ',StringSplitOptions.RemoveEmptyEntries)) Words[word]=theme; }
        Add(Stone,"stone rock rockpolished polishedrock polishedrockold crackedrock rockslab rockstairs cobblestone cobblestoneslab cobblestonestairs cobbleskull stonebricks stonebrickslab stonebrickstairs agedstonebricks crackedstonebricks drystone drystonefence "+
            "stonepath stonepathslab stonepathstairs sand gravel dirtygravel muddygravel sludgygravel bonysoil soil packeddirt rammed peat peatbrick clay rawclay cob daub mudbrick brick bricks claybricks claybrick burnedbrick refractorybrick refractorybricks brickslabs brickstairs "+
            "claytile tile shingle clayshinglelabs clayshingleslabs clayshinglestairs mortar plaster lime quicklime flint calcined embraced glass glassslab glasspane rawice ice lakeice packedglacierice snowblock snowball quartz quartzslab quartzstairs");
        Add(Metal,"metal metalbit metalblock metalchain metallamellae metalplate metalnailsandstrips metalsheet metal-parts ingot nugget ore crystalizedore ironbloom blistersteel ironfence rod jonasframes jonasparts gear tuningcylinder archimedesscrew brake chute chutesection "+
            "crystal clearquartz rosequartz smokyquartz gem diamond crushed powder powdered saltpeter blastingpowder netherite primordialfragment rustydust salt sulfur potash charcoal coke coal alum cinnabar borax "+
            "woodenaxle woodengear angledgears windmillrotor largegear3 helvehammerbase pulverizerframe pounder sawblade transmission clutch woodentoggle");
        Add(Wood,"log logsection debarkedlog carvedlog strippedlog plank planks plankslab plankstairs agedwallpaperplanks burnedplanks supportbeam firewood stick resin rope flaxfibers flaxstalks flaxtwine twine cattailtops cattailroot papyrustops papyrusroot tuleroot tuletops "+
            "drygrass hay thatch bamboostakes bamboo bambooleaves wildvine spiderweb gr paperlog reeds linen cloth-raw shingle-wood");
        Add(Creature,"leather leatherstrips hide pelt bone bones bonemeal strongbone sinew ivory antler horn hoovedwearables parts feather fat bonyremains carcass drycarcass tallow wool fleece scute claw claws tooth teeth skull");
        Add(Plants,"flower sapling treeseed trees seed seeds wildseeds nettle nettleleaf tallnettle mistletoe cannabisbud cannabisleaf compost rot fertilizer tallfern fern waterlily seaweed barrelcactus leaves leavesbranchy tallgrass herb poultice-raw fruittreecutting cutting");
        Add(Food,"grain flour dough bread pie fruit vegetable legume mushroom choppedmushroom choppedvegetable redmeat bushmeat primemeat poultry fish fishfillet meat offal sausage egg cheese honeycomb candiedfruit pickledvegetable pemmican hardtack trailmix sugar spice");
        Add(Tools,"arrow arrowhead axe axehead felling blade bladehead bow bowstave chisel chiselhead club cleaver hammer hammerhead hoe hoehead knife knifeblade pickaxe pickaxehead prospectingpick prospectingpickhead saw scythe scythehead shears shovel shovelhead spear spearhead "+
            "sword falx mace sling wrench tongs crowbar awl awlthorn spindle shield bandage poultice pan toolprotowand toolresonator quiver");
        Add(Clothes,"armor clothes cloth buttons necklace schematic lore painting banner book books grimoireblank guidebook runicscroll skillbook locatormap map scroll tapestry bodyarmor backpack linensack miningbag hunterbackpack elkgoatskullmask br el inkandquill parchment paper dye gambeson");
        Add(Decor,"altar bed beeswax candle chandelier chest trunk crate door claypot clayplanter flowerpot storagevessel lantern oillamp torch torchholder lamp jonas chair table shelf sign padlock plaque quern bowl crock jug bucket woodbucket barrel basket clutter figurehead carpet smallcarpet wallpaper");
    }
    private sealed class Info { public int Theme; public string Kind=""; public string SortKey=""; }
    private static readonly ConditionalWeakTable<CollectibleObject,Info> cache=[];
    private static Info Of(CollectibleObject item) => cache.GetValue(item,static c=>{
        string kind=c.Code.Path.Split('-','/')[0]; int theme=Classify(c,kind);
        return new Info { Theme=theme,Kind=kind,SortKey=theme+"\0"+kind+"\0" };
    });
    public static int Theme(CollectibleObject item) => Of(item).Theme;
    public static string Kind(CollectibleObject item) => Of(item).Kind;
    /// <summary>Puts items of one theme and one kind next to each other inside a chest.</summary>
    public static string SortKey(CollectibleObject item) => Of(item).SortKey;
    private static int Classify(CollectibleObject item,string kind)
    {
        if(Words.TryGetValue(kind,out int theme)) return theme;
        // Unknown words, mostly from other mods: use what the item says about itself.
        if(item.Attributes?["clothescategory"].Exists==true || item.Attributes?["backpack"].Exists==true) return Clothes;
        if(item.Tool!=null || item.GetType().Name is "ItemSpear" or "ItemBow" or "ItemArrow" or "ItemSword") return Tools;
        if(item.GetType().Name=="ItemPlantableSeed") return Plants;
        if(item is Item && item.NutritionProps!=null) return Food;
        if(item is BlockPlant || item is Block { BlockMaterial:EnumBlockMaterial.Plant or EnumBlockMaterial.Leaves }) return Plants;
        if(item is Block { BlockMaterial:EnumBlockMaterial.Stone or EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand or EnumBlockMaterial.Brick or EnumBlockMaterial.Mantle }) return Stone;
        if(item is Block { BlockMaterial:EnumBlockMaterial.Ore }) return Metal;
        if(kind.EndsWith("meat") || kind.EndsWith("fruit") || kind.EndsWith("vegetable")) return Food;
        if(kind.EndsWith("ingot") || kind.EndsWith("nugget") || kind.EndsWith("ore")) return Metal;
        if(kind.EndsWith("seed") || kind.EndsWith("seeds")) return Plants;
        if(kind.EndsWith("hide") || kind.EndsWith("leather") || kind.EndsWith("bone")) return Creature;
        return Decor;
    }
}
