using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Client;

namespace VSGlobe;

public enum GlobeAnswer { None, Globe, Flat, Cancelled }

/// <summary>
/// Asks how big the globe should be when a new single player world is made. The game doesn't run mods yet in its own
/// screens for new worlds, so this comes right after them: the world waits until something is chosen.
/// </summary>
public static class GlobeCreator
{
    /// <summary>Call this from the server's thread. Only comes back once the player has chosen.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static GlobeChoice Ask(ICoreServerAPI api, int width, int height)
    {
        var manager = ClientProgram.screenManager;
        if (manager == null) return default;
        var config = api.WorldManager.SaveGame.WorldConfiguration;
        // The game's own size is far too big to ever get around, so only follow it if someone picked another
        int start = width == 1024000 ? GlobeSize.Usual : width;
        var look = GlobeLook.From(config);
        int seed = Versions.Seed(api);

        using var chosen = new ManualResetEventSlim();
        GlobeChoice result = null;
        GuiScreenGlobe screen = null;
        bool gone = false;
        LandScouts scouts = null;
        // Someone who doesn't wait for the real land still gets it on the map, a bit later
        LandWish? late = null;
        void Found(LandWish wish, LandGrid grid)
        {
            if (late == null) screen?.Found(wish, grid);
            else if (wish == late && grid.Done >= 1)
            {
                DiscoveredMap.Better(grid.Picture(wish, result.Land, GuiScreenGlobe.RoomIn(height)));
                scouts.Dispose();
            }
        }
        try { scouts = LandScouts.For(api, height, Found); }
        catch (Exception e) { api.Logger.Warning("[vsglobe] The globe screen can't show the real land, so it shows an example: {0}", e); }
        ScreenManager.EnqueueMainThreadTask(() =>
        {
            if (gone) return;
            try
            {
                screen = new GuiScreenGlobe(manager, scouts, start, height, seed, look, choice =>
                {
                    result = choice;
                    if (!gone) chosen.Set();
                });
                manager.LoadScreenNoLoadCall(screen);
            }
            catch (Exception e)
            {
                api.Logger.Error("[vsglobe] Could not show the globe screen, the world gets the size from the menu: {0}", e);
                if (!gone) chosen.Set();
            }
        });
        while (!chosen.Wait(200))
        {
            if (api.Server.IsShuttingDown) result = new GlobeChoice(GlobeAnswer.Cancelled, default, false, look, seed);
            else continue;
            break;
        }
        gone = true;
        if (scouts is { Busy: true } && result is { Answer: GlobeAnswer.Globe, Discovered: true, Look.Picture: null })
        {
            late = new LandWish(result.Size.Around, result.Seed, result.Look);
            api.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, scouts.Dispose);
        }
        else scouts?.Dispose();
        return result;
    }
}

/// <summary>A turning globe, a slider for its size with how long it takes to get around, and on a second page sliders for what it looks like.</summary>
public class GuiScreenGlobe : GuiScreen
{
    static readonly FieldInfo Current = AccessTools.Field(typeof(ScreenManager), "CurrentScreen");
    const int GlobeSpace = 440, TextSpace = 420;

    readonly GuiScreen before;
    readonly Action<GlobeChoice> choose;
    int seed;
    string seedText;
    readonly GlobeLook firstLook;
    readonly GlobePicture picture = new() { Longitude = 1, Latitude = 0.35 };
    LoadedTexture texture;
    ElementBounds globeBounds;

    int index;
    GlobeLook look;
    enum Page { Size, Look, Picture }
    Page page;
    /// <summary>Blocks from the sea to the top of the world.</summary>
    readonly int room, mapHeight;
    /// <summary>What went wrong with the last picture.</summary>
    string trouble;
    List<(string Name, string Title)> pictures = PlanetPicture.All();
    /// <summary>The last one that was opened, as that takes a moment. Only used by the thread that makes the land.</summary>
    (string Name, PlanetPicture Picture) opened;
    /// <summary>Nothing until the player touches the switch.</summary>
    bool? timeZones;
    bool discovered;
    volatile LandPicture land;
    volatile ExampleLand example;
    LandWish wanted;
    /// <summary>Shows the real land. Null when that can't be done here.</summary>
    readonly LandScouts scouts;
    /// <summary>How much of the real land is known, from 0 to 1.</summary>
    float known;
    bool making, dragging, answered;
    int mouseX, mouseY;
    double radius, spin = 0.12;

    // The screen behind this one shows the loading of the world and is needed again afterwards
    public override bool ShouldDisposePreviousScreen => false;

    GlobeSize Size => GlobeSize.All[index];
    bool WithTimeZones => timeZones ?? Size.Around >= TimeZones.SmallestUsual;

    public GuiScreenGlobe(ScreenManager manager, LandScouts scouts, int around, int mapHeight, int seed, GlobeLook look, Action<GlobeChoice> choose)
        : base(manager, null)
    {
        before = (GuiScreen)Current.GetValue(manager);
        this.seed = seed;
        seedText = seed.ToString();
        firstLook = look;
        this.look = Realistic(look);
        this.choose = choose;
        this.scouts = scouts;
        room = RoomIn(mapHeight);
        this.mapHeight = mapHeight;
        index = GlobeSize.IndexClosestTo(around);
        texture = new LoadedTexture(manager.api);
        Compose();
        MakeLand();
    }

    void Compose()
    {
        const int gap = 30, top = 45;
        globeBounds = ElementBounds.Fixed(0, top, GlobeSpace, GlobeSpace);
        ElementBounds Right(double y, double height) => ElementBounds.Fixed(GlobeSpace + gap, y, TextSpace, height);
        double seedRow = top + GlobeSpace + 12, buttons = seedRow + 48;
        var inside = ElementBounds.Fixed(0, 0, GlobeSpace + gap + TextSpace, buttons + 40);
        var background = inside.ForkBoundingParent(25, 20, 25, 20);
        var dialog = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

        ElementComposer?.Dispose();
        var composer = ScreenManager.GuiComposers.Create("vsglobe-create", dialog)
            .AddShadedDialogBG(background, false)
            .BeginChildElements(inside)
            .AddStaticText("Make your globe", CairoFont.WhiteSmallishText().WithFontSize(24), ElementBounds.Fixed(0, 0, GlobeSpace, 35))
            .AddCustomRender(globeBounds, RenderGlobe)
            .AddToggleButton("Size", CairoFont.ButtonText().WithFontSize(18), _ => GoTo(Page.Size), ElementBounds.Fixed(GlobeSpace + gap, 0, 80, 30), "page-size")
            .AddToggleButton("Land and climate", CairoFont.ButtonText().WithFontSize(18), _ => GoTo(Page.Look), ElementBounds.Fixed(GlobeSpace + gap + 90, 0, 170, 30), "page-look")
            .AddToggleButton("Kind of land", CairoFont.ButtonText().WithFontSize(18), _ => GoTo(Page.Picture), ElementBounds.Fixed(GlobeSpace + gap + 270, 0, 150, 30), "page-picture");
        if (page == Page.Look) AddLook(composer, Right, top);
        else if (page == Page.Picture) AddPicture(composer, Right, top);
        else AddSize(composer, Right, top);
        ElementComposer = composer
            .AddDynamicText("", CairoFont.WhiteDetailText().WithOrientation(EnumTextOrientation.Center), ElementBounds.Fixed(0, top + GlobeSpace - 20, GlobeSpace, 20), "water")
            .AddStaticText("Seed", CairoFont.WhiteSmallText(), ElementBounds.Fixed(0, seedRow + 5, 50, 25))
            .AddTextInput(ElementBounds.Fixed(55, seedRow, GlobeSpace - 55 - 120, 30), OnSeed, CairoFont.TextInput().WithFontSize(18), "seed")
            .AddButton("Random", () =>
            {
                Versions.SetText(ElementComposer.GetTextInput("seed"), System.Random.Shared.Next().ToString());
                return true;
            }, ElementBounds.Fixed(GlobeSpace - 105, seedRow + 2, 105, 25), CairoFont.ButtonText().WithFontSize(16), EnumButtonStyle.Small)
            .AddStaticText("The same seed and settings always give the same planet.", CairoFont.WhiteDetailText(), ElementBounds.Fixed(GlobeSpace + gap, seedRow + 7, TextSpace, 20))
            .AddButton("Cancel", () => Answer(GlobeAnswer.Cancelled), ElementBounds.Fixed(0, buttons, 150, 30))
            .AddButton("Normal flat world", () => Answer(GlobeAnswer.Flat), ElementBounds.Fixed(GlobeSpace + gap - 40, buttons, 220, 30))
            .AddButton("Create this globe", () => Answer(GlobeAnswer.Globe), ElementBounds.Fixed(GlobeSpace + gap + TextSpace - 220, buttons, 220, 30))
            .EndChildElements()
            .Compose();
        Versions.SetText(composer.GetTextInput("seed"), seedText);
        composer.GetToggleButton("page-size").SetValue(page == Page.Size);
        composer.GetToggleButton("page-look").SetValue(page == Page.Look);
        composer.GetToggleButton("page-picture").SetValue(page == Page.Picture);
        if (page == Page.Look) ShowLook();
        else if (page == Page.Picture)
        {
            ShowPicture();
            composer.GetSwitch("real")?.SetValue(look.RealHeights);
        }
        else
        {
            var slider = composer.GetSlider("slider");
            slider.OnSliderTooltip = value => $"{GlobeSize.All[value].Around:N0} blocks, {GlobeSize.All[value].Scale}";
            slider.SetValues(index, 0, GlobeSize.All.Length - 1, 1);
            composer.GetSwitch("discovered").SetValue(discovered);
            ShowFacts();
        }
        ShowWater();
    }

    void OnSeed(string text)
    {
        seedText = text;
        text = text.Trim();
        // Nothing yet: keep the last one
        if (text.Length == 0) return;
        // The same rule as the game's own seed box, so words work too
        int typed = int.TryParse(text, out int number) ? number : GameMath.DotNetStringHash(text);
        if (typed == seed) return;
        seed = typed;
        MakeLand();
    }

    void GoTo(Page to)
    {
        page = to;
        if (page == Page.Picture) pictures = PlanetPicture.All();
        // Not during the click itself, because this throws the button away
        ScreenManager.EnqueueMainThreadTask(() =>
        {
            if (!answered) Compose();
        });
    }

    void AddSize(GuiComposer composer, System.Func<double, double, ElementBounds> right, double top) => composer
        .AddDynamicText("", CairoFont.WhiteSmallishText().WithFontSize(18), right(top + 5, 30), "size")
        .AddSlider(OnSlider, right(top + 45, 25), "slider")
        .AddStaticText("small", CairoFont.WhiteDetailText(), right(top + 78, 20))
        .AddStaticText("huge", CairoFont.WhiteDetailText(), EnumTextOrientation.Right, right(top + 78, 20))
        .AddDynamicText("", CairoFont.WhiteSmallText(), right(top + 115, 230), "facts")
        .AddSwitch(value => timeZones = value, right(top + GlobeSpace - 103, 25), "zones", 25)
        .AddStaticText("Time zones: night on one side while it is day on the other", CairoFont.WhiteDetailText(), right(top + GlobeSpace - 99, 20).WithFixedPadding(0).WithFixedOffset(35, 0))
        .AddSwitch(value => discovered = value, right(top + GlobeSpace - 70, 25), "discovered", 25)
        .AddStaticText("Map fully discovered from the start", CairoFont.WhiteDetailText(), right(top + GlobeSpace - 66, 20).WithFixedOffset(35, 0))
        .AddStaticText("Oceans and climate are where they will be in your world.\nDrag the globe to turn it.", CairoFont.WhiteDetailText(), right(top + GlobeSpace - 36, 40));

    // ---- What the land looks like ----

    /// <summary>One line on the second page. The slider counts in whole steps.</summary>
    /// <param name="Game">Only for the game's own land, as a picture already says it.</param>
    record Setting(string Key, bool Game, int Least, int Most, int Step, string Unit, System.Func<GlobeLook, int> Get, System.Func<GlobeLook, int, GlobeLook> Set, System.Func<GlobeLook, string> Text);

    static int Percent(double value) => (int)Math.Round(value * 100);
    static string Compared(int percent, string less, string more) => percent == 100 ? "normal" : percent < 100 ? less : more;

    static readonly Setting[] Settings =
    {
        new("sea", false, 0, 90, 5, "%", look => Percent(look.Water), (look, value) => look with { Water = value / 100.0 },
            look => look.Water <= 0 ? "Oceans: none" : $"Oceans: {Percent(look.Water)}% of the globe"),
        new("seas", true, 0, GlobeLook.SeasAround.Length - 1, 1, "", look => look.Seas, (look, value) => look with { Seas = value },
            look => $"Size of oceans and continents: {GlobeLook.SeaNames[look.Seas]}"),
        new("level", true, GlobeLook.LowestSea, GlobeLook.HighestSea, 1, " blocks", look => look.SeaLevel, (look, value) => look with { SeaLevel = value },
            look => "Sea level: " + (look.SeaLevel == 0 ? "normal" : $"{look.SeaLevel} blocks higher, low land is flooded")),
        new("warmth", false, 40, 160, 5, "%", look => Percent(look.Warmth), (look, value) => look with { Warmth = value / 100.0 },
            look => $"Temperature: {Compared(Percent(look.Warmth), "colder", "warmer")}, {GlobeLook.Temperature(0, look.Warmth):0}° at the equator, {GlobeLook.Temperature(0.5, look.Warmth):0}° halfway"),
        new("rain", false, 0, 200, 10, "%", look => Percent(look.Rain), (look, value) => look with { Rain = value / 100.0 },
            look => $"Rain: {Compared(Percent(look.Rain), "drier", "wetter")}"),
        new("hills", false, 0, 100, 10, "%", look => Percent(look.Hills), (look, value) => look with { Hills = value / 100.0 },
            look => look.Picture == null ? $"High land: {Percent(look.Hills)}%" : $"Height of the mountains: {Percent(look.Hills)}%"),
    };

    IEnumerable<Setting> SettingsNow() => Settings.Where(setting => look.Picture == null || !setting.Game);

    void AddLook(GuiComposer composer, System.Func<double, double, ElementBounds> right, double top)
    {
        var settings = SettingsNow().ToArray();
        for (int i = 0; i < settings.Length; i++)
        {
            var setting = settings[i];
            composer.AddDynamicText("", CairoFont.WhiteSmallText(), right(top + i * 62, 22), setting.Key + "-text")
                .AddSlider(value =>
                {
                    look = setting.Set(look, value);
                    ElementComposer.GetDynamicText(setting.Key + "-text").SetNewText(setting.Text(look));
                    MakeLand();
                    return true;
                }, right(top + 32 + i * 62, 20), setting.Key);
        }
        composer.AddButton("Back to normal", () =>
            {
                look = GlobeLook.Usual with { Picture = look.Picture };
                if (look.Picture != null) look = look with { Water = look.Picture == MadeLand.Name ? MadeLand.UsualWater : opened.Name == look.Picture ? opened.Picture.UsualWater : 0.5, Hills = GlobeLook.PlanetMountains };
                ShowLook();
                MakeLand();
                return true;
            }, right(top + GlobeSpace - 52, 25).WithFixedWidth(170), CairoFont.ButtonText().WithFontSize(16), EnumButtonStyle.Small)
            .AddStaticText("Oceans and climate are where they will be in your world.", CairoFont.WhiteDetailText(), right(top + GlobeSpace - 18, 20));
    }

    void ShowLook()
    {
        foreach (var setting in SettingsNow())
        {
            var slider = ElementComposer.GetSlider(setting.Key);
            if (setting.Key == "seas") slider.OnSliderTooltip = value => GlobeLook.SeaNames[value];
            slider.SetValues(GameMath.Clamp(setting.Get(look), setting.Least, setting.Most), setting.Least, setting.Most, look.Picture == null ? setting.Step : 1, setting.Unit);
            ElementComposer.GetDynamicText(setting.Key + "-text").SetNewText(setting.Text(look));
        }
    }

    // ---- Land from a picture ----

    void AddPicture(GuiComposer composer, System.Func<double, double, ElementBounds> right, double top)
    {
        // The usual one first
        var kinds = pictures.ToList();
        kinds.Insert(1, ("", scouts?.HasLandMods == true ? "The game's own land, with your land mods" : "The game's own land"));
        string[] names = kinds.Select(one => one.Name).ToArray(), titles = kinds.Select(one => one.Title).ToArray();
        composer.AddStaticText("The land comes from", CairoFont.WhiteSmallText(), right(top + 5, 22))
            .AddDropDown(names, titles, Math.Max(0, Array.IndexOf(names, look.Picture ?? "")), (name, _) => Pick(name == "" ? null : name), right(top + 32, 30), "picture")
            .AddDynamicText("", CairoFont.WhiteSmallText(), right(top + 80, 70), "trouble");
        if (look.Picture == PlanetPicture.Earth)
        {
            bool big = Size.Around >= RealHeights.SmallestAround;
            composer.AddSwitch(value => look = look with { RealHeights = value }, right(top + 155, 25), "real", 25)
                .AddStaticText("Download real heights while you explore", CairoFont.WhiteSmallText(), right(top + 158, 25).WithFixedOffset(36, 0))
                .AddStaticText((big ? "Gives the real hills, valleys and coasts around you, much finer than the map in this mod. "
                    : $"This only works from {RealHeights.SmallestAround:N0} blocks around. Pick a bigger planet on the page \"Size\" first. ") +
                    "The world gets 512 blocks high, so that hills fit.\n\n" +
                    "It uses the internet while you play: maps of the places you explore are downloaded from Terrain Tiles, a free service on Amazon's servers. So Amazon can see your internet address and which places on the globe you visit. The maps stay on your computer.\n\n" +
                    "Turn it off if you don't want that. Then, or without internet, land follows the map in the mod, which is a lot flatter.",
                    CairoFont.WhiteDetailText(), right(top + 195, 210));
        }
        else if (look.Picture == MadeLand.Name) composer.AddStaticText("A whole planet made from your seed the way it happens on a real one. Plates push up mountains where they meet, and rain cuts valleys that all run down to the sea.\n\n" +
                "Look for volcanoes with lava in them, rings of coral in warm seas, fjords in the cold, dry canyons, dunes, glaciers, mountain lakes, and rivers with waterfalls.\n\n" +
                $"Best from {4096:N0} blocks around. Making the world takes a bit longer, but after that far land shows up quickly.",
                CairoFont.WhiteDetailText(), right(top + 155, 170));
        else composer.AddStaticText("Make a planet from your own height map: a grey picture where white is high and black is low.\n\n" +
                "It should show the whole planet, twice as wide as high, for example 2048 by 1024. North is at the top. PNG and JPG both work.\n\n" +
                "Put it in the folder, then press Look again. The page \"Land and climate\" sets how much is under water and how high the mountains are.",
                CairoFont.WhiteDetailText(), right(top + 155, 170));
        composer.AddButton("Open the folder", () =>
            {
                Directory.CreateDirectory(PlanetPicture.Folder);
                Versions.Open(PlanetPicture.Folder);
                return true;
            }, right(top + 335, 25).WithFixedWidth(200), CairoFont.ButtonText().WithFontSize(16), EnumButtonStyle.Small)
            .AddButton("Look again", () =>
            {
                GoTo(Page.Picture);
                return true;
            }, right(top + 335, 25).WithFixedWidth(200).WithFixedOffset(220, 0), CairoFont.ButtonText().WithFontSize(16), EnumButtonStyle.Small)
            .AddStaticText("There is always a narrow sea around each pole, at 60° north and south, because the land can't join up there.", CairoFont.WhiteDetailText(), right(top + GlobeSpace - 55, 40));
    }

    void Pick(string name)
    {
        if (name == look.Picture) return;
        trouble = null;
        look = name == null ? firstLook with { Warmth = look.Warmth, Rain = look.Rain }
            // How much water suits it is only known when it has been opened
            : name == MadeLand.Name ? Realistic(look) : look with { Picture = name, Water = -1, SeaLevel = 0, Hills = GlobeLook.PlanetMountains };
        ShowPicture();
        MakeLand();
        GoTo(Page.Picture);
    }

    /// <summary>What a new globe starts with, unless something else is picked.</summary>
    static GlobeLook Realistic(GlobeLook look) => look with { Picture = MadeLand.Name, Water = MadeLand.UsualWater, SeaLevel = 0, Hills = GlobeLook.PlanetMountains };

    void ShowPicture() => ElementComposer?.GetDynamicText("trouble")?.SetNewText(trouble ?? (look.Picture == null ? "" : look.Water < 0 ? "Opening it..." : look.Picture == MadeLand.Name ? "The globe shows it. Every seed gives another planet." : "The globe shows it. Its sea, coasts and mountains will be in the same places in your world. Pick how big it is on the page \"Size\"."));

    /// <summary>On another thread.</summary>
    /// <param name="sharp">For the mod's own land. That comes twice, as the good one takes a few seconds.</param>
    Planet Shape(LandWish wish, bool sharp)
    {
        if (wish.Look.Picture is not { } name) return null;
        if (name == MadeLand.Name) return Planet.From(MadeLand.Once(wish.Seed, wish.Around, sharp ? Math.Min(LandPicture.Usual, MadeLand.WidthFor(wish.Around)) : 256, wish.Look.Water), wish.Around, wish.Look.Hills);
        if (opened.Name != name) opened = (name, PlanetPicture.Load(name));
        var result = Planet.From(opened.Picture, wish.Around, wish.Look.Water < 0 ? opened.Picture.UsualWater : wish.Look.Water, wish.Look.Hills);
        result.IsEarth = name == PlanetPicture.Earth;
        return result;
    }

    /// <summary>The picture could be opened, or not.</summary>
    void Opened(LandWish wish, Exception error)
    {
        if (look.Picture == null || look.Picture != wish.Look.Picture) return;
        if (error != null)
        {
            ScreenManager.api.Logger.Warning("[vsglobe] Could not use the picture {0}: {1}", look.Picture, error);
            trouble = "That picture doesn't work. " + (error.InnerException ?? error).Message;
            look = firstLook with { Warmth = look.Warmth, Rain = look.Rain };
            wanted = default;
            GoTo(page);
            return;
        }
        if (look.Water >= 0) return;
        look = look with { Water = opened.Picture.UsualWater };
        wanted = wanted with { Look = look };
        if (page == Page.Picture) ShowPicture();
        else if (page == Page.Look) GoTo(page);
    }

    void ShowWater()
    {
        if (land == null) return;
        string text = (look.Picture == MadeLand.Name ? "Realistic land. " : "") + $"About {land.Water * 100:0}% water";
        if (look.Picture == null && scouts is { Busy: true }) text += Size.Around > LandGrid.Biggest ? ". Checking the coasts..."
            : known <= 0 ? ". Finding the real hills and coasts..." : known < 0.03 ? $". Drawing the real land: {known * 100:0}%" : $". Real land, getting sharper: {known * 100:0}%";
        ElementComposer?.GetDynamicText("water").SetNewText(text);
    }

    bool OnSlider(int value)
    {
        index = GameMath.Clamp(value, 0, GlobeSize.All.Length - 1);
        ShowFacts();
        MakeLand();
        return true;
    }

    void ShowFacts()
    {
        ElementComposer.GetSwitch("zones").SetValue(WithTimeZones);
        ElementComposer.GetDynamicText("size").SetNewText($"{Size.Around:N0} blocks around, {Size.Scale}");
        ElementComposer.GetDynamicText("facts").SetNewText(Facts(Size));
    }

    public static string Facts(GlobeSize size)
    {
        double sprint = size.SecondsAround(GlobeSize.SprintSpeed), walk = size.SecondsAround(GlobeSize.WalkSpeed);
        return $"{size.Verdict}\n\n" +
            $"Once around, without stopping:\n" +
            $"  Sprinting: {GlobeSize.Time(sprint)}  ({GlobeSize.Days(sprint)})\n" +
            $"  Walking: {GlobeSize.Time(walk)}  ({GlobeSize.Days(walk)})\n\n" +
            $"From the equator to a pole: {size.Around * 3 / 8:N0} blocks,\n" +
            $"  {GlobeSize.Time(sprint * 3 / 8)} of sprinting\n\n" +
            "Hills, water and nights make a real trip longer.";
    }

    bool Answer(GlobeAnswer answer)
    {
        if (answered) return true;
        answered = true;
        // Not during the click itself, because this throws the button away
        ScreenManager.EnqueueMainThreadTask(() =>
        {
            GoBack();
            if (answer == GlobeAnswer.Cancelled) CancelGame();
            choose(new GlobeChoice(answer, Size, WithTimeZones, look, seed) { Discovered = discovered, Land = land });
        });
        return true;
    }

    void GoBack() => ScreenManager.LoadScreenNoLoadCall(before);

    /// <summary>What the Cancel button of the loading screen does.</summary>
    void CancelGame()
    {
        try
        {
            AccessTools.Method(before.GetType(), "onCancel")?.Invoke(before, null);
        }
        catch (Exception e)
        {
            ScreenManager.Platform.Logger.Error("[vsglobe] Cancelling went wrong: {0}", e);
        }
    }

    // ---- The globe ----

    /// <summary>Takes a moment, so in the background. While the slider moves only the newest size is made.</summary>
    /// <summary>Blocks from the sea to the top of the world.</summary>
    public static int RoomIn(int mapHeight) => mapHeight - (int)(mapHeight * 0.4313725490196078);

    void MakeLand() => MakeLand(false);

    void MakeLand(bool sharp)
    {
        var wish = new LandWish(Size.Around, seed, look);
        if (wish != wanted) known = 0;
        wanted = wish;
        // A picture already shows where everything is
        scouts?.Want(look.Picture == null ? wish : null);
        if (making) return;
        making = true;
        Task.Run(() => new ExampleLand(wish.Around, wish.Seed, wish.Look, Shape(wish, sharp), wish.Look.Picture == MadeLand.Name ? RoomIn(MadeLand.WorldHeight(mapHeight)) : RealHeights.Suits(wish.Look, wish.Around) ? RoomIn(RealHeights.WorldHeight(mapHeight, wish.Around)) : room)).ContinueWith(task => ScreenManager.EnqueueMainThreadTask(() =>
        {
            making = false;
            if (task.IsCompletedSuccessfully)
            {
                example = task.Result;
                if (known <= 0) land = example;
            }
            if (answered) return;
            if (wish.Look.Picture != null)
            {
                bool same = wanted == wish;
                Opened(wish, task.Exception);
                if (same && task.Exception == null) wish = wanted;
            }
            ShowWater();
            if (wanted != wish) MakeLand();
            else if (!sharp && wish.Look.Picture == MadeLand.Name) MakeLand(true);
        }));
    }

    /// <summary>On another thread: here is what the land really looks like, or a part of it.</summary>
    public void Found(LandWish wish, LandGrid grid)
    {
        var picture = grid.Picture(wish, example, room);
        ScreenManager.EnqueueMainThreadTask(() =>
        {
            if (answered || wish != wanted) return;
            known = grid.Done;
            if (picture != null) land = picture;
            ShowWater();
        });
    }

    /// <summary>Bigger globes are drawn bigger, though not nearly as much as they really are.</summary>
    double WantedRadius(double space) => space * (0.26 + 0.2 * Math.Log2(Size.Around / 1024.0) / 10);

    void RenderGlobe(float dt, ElementBounds bounds)
    {
        int size = (int)bounds.InnerWidth;
        if (land == null || size < 10) return;
        dt = Math.Min(dt, 0.1f);
        double target = WantedRadius(size);
        radius = radius == 0 ? target : radius + (target - radius) * (1 - Math.Exp(-8 * dt));
        if (!dragging) picture.Longitude -= spin * dt;
        picture.Radius = radius;
        picture.Resize(size, size);
        picture.Draw(land);
        if (texture.Width != size)
        {
            texture.Dispose();
            texture = new LoadedTexture(ScreenManager.api, 0, size, size);
        }
        var render = ScreenManager.api.Render;
        render.LoadOrUpdateTextureFromRgba(picture.Pixels, true, 1, ref texture);
        render.Render2DTexturePremultipliedAlpha(texture.TextureId, (float)(int)bounds.renderX, (int)bounds.renderY, size, size);
    }

    public override void OnMouseDown(MouseEvent e)
    {
        base.OnMouseDown(e);
        if (e.Handled || !globeBounds.PointInside(e.X, e.Y)) return;
        dragging = true;
        (mouseX, mouseY) = (e.X, e.Y);
        e.Handled = true;
    }

    public override void OnMouseUp(MouseEvent e)
    {
        dragging = false;
        base.OnMouseUp(e);
    }

    public override void OnMouseMove(MouseEvent e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        picture.Longitude -= (e.X - mouseX) / radius;
        picture.Latitude = GameMath.Clamp(picture.Latitude + (e.Y - mouseY) / radius, -Math.PI / 2, Math.PI / 2);
        (mouseX, mouseY) = (e.X, e.Y);
    }

    public override void OnWindowResized(int width, int height) => ElementComposer.ReCompose();

    public override bool OnWindowClosed()
    {
        if (!answered)
        {
            answered = true;
            choose(new GlobeChoice(GlobeAnswer.Cancelled, Size, false, look, seed));
        }
        return before.OnWindowClosed();
    }

    public override void Dispose()
    {
        base.Dispose();
        texture?.Dispose();
    }
}
