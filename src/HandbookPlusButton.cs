using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace ProsperCraft.TidyInventories;

/// <summary>
/// Adds a + button to the right of every 3x3 recipe the handbook draws. Hosts that reuse the game's handbook pages,
/// such as Questline's Reference tab, get it too, without depending on any footer button layout.
/// </summary>
public static class HandbookPlusButton
{
    private static readonly AccessTools.FieldRef<SlideshowGridRecipeTextComponent,double> Size =
        AccessTools.FieldRefAccess<SlideshowGridRecipeTextComponent,double>("size");
    private static readonly AccessTools.FieldRef<SlideshowGridRecipeTextComponent,int> VisibleIndex =
        AccessTools.FieldRefAccess<SlideshowGridRecipeTextComponent,int>("currentItemIndex");
    private static ICoreClientAPI? capi;
    private static LoadedTexture? normal, hover, hint;
    private const string HintText = "Craft from nearby chests\nShift: as many as possible";

    public static void Install(Harmony harmony,ICoreClientAPI api)
    {
        capi = api;
        var type = typeof(SlideshowGridRecipeTextComponent);
        harmony.Patch(AccessTools.Method(type,nameof(SlideshowGridRecipeTextComponent.CalcBounds)),
            postfix:new HarmonyMethod(typeof(HandbookPlusButton),nameof(CalcBoundsPostfix)));
        harmony.Patch(AccessTools.Method(type,nameof(SlideshowGridRecipeTextComponent.RenderInteractiveElements)),
            postfix:new HarmonyMethod(typeof(HandbookPlusButton),nameof(RenderPostfix)));
        harmony.Patch(AccessTools.Method(type,nameof(SlideshowGridRecipeTextComponent.OnMouseDown)),
            prefix:new HarmonyMethod(typeof(HandbookPlusButton),nameof(MouseDownPrefix)) { priority = Priority.First });
    }

    public static void Dispose()
    {
        normal?.Dispose(); hover?.Dispose(); hint?.Dispose();
        normal = hover = hint = null; capi = null;
    }

    private static double Gap => GuiElement.scaled(6);
    private static double ButtonSize(double cell) => Math.Max(GuiElement.scaled(16),Math.Round(cell*0.6));

    /// <summary>Button rectangle in the component's own coordinates, vertically centered beside the grid.</summary>
    public static (double X,double Y,double Size) Rect(double cell,double boundsX,double boundsY)
    {
        double button = ButtonSize(cell);
        double gridSide = 3*cell+2*GuiElement.scaled(3);
        return (boundsX+gridSide+Gap,boundsY+(gridSide-button)/2,button);
    }

    public static void CalcBoundsPostfix(SlideshowGridRecipeTextComponent __instance,ref double nextOffsetX)
    {
        // Widen the recipe so the + has its own room; following text (the "=" output) moves right with it.
        double add = 2*Gap+ButtonSize(Size(__instance));
        __instance.BoundsPerLine[0].Width += add;
        nextOffsetX += add;
    }

    public static void RenderPostfix(SlideshowGridRecipeTextComponent __instance,double renderX,double renderY)
    {
        var api = capi;
        if (api == null || TidySystem.Active == null) return;
        var bounds = __instance.BoundsPerLine[0];
        var rect = Rect(Size(__instance),bounds.X,bounds.Y);
        double x = renderX+rect.X, y = renderY+rect.Y;
        double mx = api.Input.MouseX, my = api.Input.MouseY;
        bool over = mx>=x && mx<x+rect.Size && my>=y && my<y+rect.Size;
        var texture = Texture(api,over);
        api.Render.Render2DTexturePremultipliedAlpha(texture.TextureId,(float)x,(float)y,(float)rect.Size,(float)rect.Size,110);
        if (over)
        {
            hint ??= api.Gui.TextTexture.GenTextTexture(HintText,CairoFont.WhiteSmallText(),
                new TextBackground { FillColor = GuiStyle.DialogLightBgColor,Padding = (int)GuiElement.scaled(5),Radius = GuiStyle.ElementBGRadius });
            api.Render.Render2DTexturePremultipliedAlpha(hint.TextureId,(float)(mx+GuiElement.scaled(14)),(float)(my+GuiElement.scaled(14)),hint.Width,hint.Height,500);
        }
    }

    private static LoadedTexture Texture(ICoreClientAPI api,bool over)
    {
        ref LoadedTexture? slot = ref over ? ref hover : ref normal;
        slot ??= api.Gui.TextTexture.GenTextTexture("+",CairoFont.WhiteMediumText().WithWeight(Cairo.FontWeight.Bold).WithOrientation(EnumTextOrientation.Center),
            new TextBackground {
                FillColor = over ? new double[] { 0.45,0.36,0.22,0.95 } : new double[] { 0.25,0.2,0.13,0.9 },
                BorderColor = new double[] { 0.85,0.7,0.45,1 }, BorderWidth = 1.5,
                Padding = (int)GuiElement.scaled(6), Radius = GuiStyle.ElementBGRadius
            });
        return slot;
    }

    public static bool MouseDownPrefix(SlideshowGridRecipeTextComponent __instance,MouseEvent args)
    {
        var api = capi;
        if (api == null || TidySystem.Active == null || args.Button != EnumMouseButton.Left || __instance.BoundsPerLine == null) return true;
        var bounds = __instance.BoundsPerLine[0];
        var rect = Rect(Size(__instance),bounds.X,bounds.Y);
        if (args.X < rect.X || args.X >= rect.X+rect.Size || args.Y < rect.Y || args.Y >= rect.Y+rect.Size) return true;
        args.Handled = true;
        try
        {
            var recipes = __instance.GridRecipesAndUnnamedIngredients;
            var recipe = __instance.CurrentVisibleRecipe?.Recipe ?? (recipes.Length > 0 ? recipes[VisibleIndex(__instance) % recipes.Length].Recipe : null);
            if (recipe == null) return false;
            bool shift = api.Input.KeyboardKeyStateRaw[(int)GlKeys.ShiftLeft] || api.Input.KeyboardKeyStateRaw[(int)GlKeys.ShiftRight];
            api.Gui.PlaySound("menubutton_press");
            TidySystem.Active.BeginCraft(recipe,shift);
        }
        catch (Exception ex) { api.Logger.Warning("[Tidy Inventories] Handbook + failed: {0}",ex); }
        return false;
    }
}
