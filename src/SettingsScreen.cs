using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>The window with the settings for how the globe looks. Only for the player's own screen: the world stays the same.</summary>
public class SettingsScreen : GuiDialog
{
    public const string Key = "vsglobe-settings";
    const double Wide = 440, Row = 62;
    /// <summary>The slider for the distance counts in steps of this many blocks.</summary>
    const int FarStep = 256;

    readonly Curve curve;
    /// <summary>New clouds and new land for every step on the way would make the slider slow, so that waits until it stands still.</summary>
    long useAt = long.MaxValue;

    public override string ToggleKeyCombinationCode => Key;
    public override bool PrefersUngrabbedMouse => true;

    public SettingsScreen(ICoreClientAPI api, Curve curve) : base(api) => this.curve = curve;

    /// <summary>Further than half a globe away, the same land would be there twice.</summary>
    static int MostSteps => Math.Max(1, (int)Math.Ceiling(Math.Min(FarLand.Most, Globe.Period / 2) / (double)FarStep));
    static int Blocks(int steps) => Math.Min(steps * FarStep, FarLand.Most);

    public override bool TryOpen()
    {
        if (!Globe.Enabled)
        {
            capi.ShowChatMessage("This world is not a globe, so there is nothing to set.");
            return false;
        }
        Compose();
        return base.TryOpen();
    }

    void Compose()
    {
        var back = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        back.BothSizing = ElementSizing.FitToChildren;
        var window = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
        double top = 30;
        ElementBounds Next(double height, double down)
        {
            var bounds = ElementBounds.Fixed(0, top, Wide, height);
            top += down;
            return bounds;
        }

        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("vsglobe-settings", window)
            .AddShadedDialogBG(back)
            .AddDialogTitleBar("Globe settings", () => TryClose())
            .BeginChildElements(back);

        void Slider(string key, string name, ActionConsumable<int> changed)
        {
            composer.AddStaticText(name, CairoFont.WhiteSmallText(), ElementBounds.Fixed(0, top, Wide * 0.6, 22))
                .AddDynamicText("", CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Right), ElementBounds.Fixed(Wide * 0.5, top, Wide * 0.5 + 3, 22), key + "-text");
            top += 26;
            composer.AddSlider(changed, ElementBounds.Fixed(0, top, Wide, 20), key);
            top += Row - 26;
        }
        void Switch(string key, string name, Action<bool> changed)
        {
            composer.AddSwitch(changed, ElementBounds.Fixed(0, top, 25, 25), key, 25)
                .AddStaticText(name, CairoFont.WhiteSmallText(), ElementBounds.Fixed(38, top + 3, Wide - 38, 22));
            top += 36;
        }

        Slider("curve", "How much the land curves", percent => Change(() => curve.Now.CurvePercent = percent));
        Slider("far", "How far you can see", steps =>
        {
            curve.Now.FarBlocks = Blocks(steps);
            useAt = capi.ElapsedMilliseconds + 400;
            Texts();
            return true;
        });
        Slider("haze", "Haze in the distance", percent => Change(() => curve.Now.HazePercent = percent));
        Switch("ahead", "Show far land where you haven't been yet", on => Change(() => curve.Now.FarAhead = on));
        Switch("clouds", "Clouds reach as far as the far land", on => Change(() => curve.Now.FarClouds = on));
        Switch("shadows", "Clouds throw shadows on far land", on => Change(() => curve.Now.CloudShadows = on));
        Switch("smooth", "Smooth edges on far land, so that it doesn't flicker", on => Change(() => curve.Now.SmoothFar = on));
        Switch("smoothnear", "The same for the game's own blocks", on => Change(() => curve.Now.SmoothNear = on));
        composer.AddStaticText("Seeing less far makes the game run smoother.", CairoFont.WhiteDetailText(), Next(22, 34))
            .AddSmallButton("Back to normal", () =>
            {
                Change(curve.Now.Normal);
                Show();
                return true;
            }, ElementBounds.Fixed(0, top, 150, 26))
            .AddSmallButton("Close", TryClose, ElementBounds.Fixed(Wide - 110, top, 110, 26));
        SingleComposer = composer.EndChildElements().Compose();
        Show();
    }

    bool Change(Action change)
    {
        change();
        Use();
        Texts();
        return true;
    }

    void Use()
    {
        useAt = long.MaxValue;
        curve.Use();
    }

    public override void OnRenderGUI(float deltaTime)
    {
        if (capi.ElapsedMilliseconds >= useAt) Use();
        base.OnRenderGUI(deltaTime);
    }

    /// <summary>Puts everything where the settings are.</summary>
    void Show()
    {
        var now = curve.Now;
        int steps = Math.Min(MostSteps, (now.FarBlocks + FarStep / 2) / FarStep);
        var far = SingleComposer.GetSlider("far");
        far.OnSliderTooltip = value => value == 0 ? "off" : $"{Blocks(value):N0} blocks";
        far.SetValues(steps, 0, MostSteps, 1);
        SingleComposer.GetSlider("curve").SetValues(GameMath.Clamp(now.CurvePercent, 0, Curve.MostPercent), 0, Curve.MostPercent, 5, "%");
        SingleComposer.GetSlider("haze").SetValues(GameMath.Clamp(now.HazePercent, 0, Curve.MostHaze), 0, Curve.MostHaze, 5, "%");
        SingleComposer.GetSwitch("ahead").SetValue(now.FarAhead);
        SingleComposer.GetSwitch("clouds").SetValue(now.FarClouds);
        SingleComposer.GetSwitch("shadows").SetValue(now.CloudShadows);
        SingleComposer.GetSwitch("smooth").SetValue(now.SmoothFar);
        SingleComposer.GetSwitch("smoothnear").SetValue(now.SmoothNear);
        Texts();
    }

    void Texts()
    {
        var now = curve.Now;
        string Percent(int value, string none) => value == 0 ? none : value == 100 ? "normal" : value + "%";
        int seen = Math.Min(now.FarBlocks, Globe.Period / 2);
        SingleComposer.GetDynamicText("curve-text").SetNewText(Percent(now.CurvePercent, "flat"));
        SingleComposer.GetDynamicText("haze-text").SetNewText(Percent(now.HazePercent, "none"));
        SingleComposer.GetDynamicText("far-text").SetNewText(now.FarBlocks == 0 ? "no far land"
            : seen == Globe.Period / 2 ? "all the way round" : $"{seen:N0} blocks");
    }

    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        Use();
        curve.Save();
    }
}
