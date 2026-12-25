using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>Draws the dials of the instruments that you hold, in the corner at the bottom right.</summary>
public class InstrumentView : IRenderer
{
    /// <summary>How far the sextant is with measuring, from 0 to 1.</summary>
    public static float Measuring;
    /// <summary>What it said last, in degrees. Nothing yet, or not any more, when it isn't a number.</summary>
    public static double Measured = double.NaN;

    const int Wide = 170, Tall = 215;
    const double Middle = Wide / 2.0, Radius = 72;
    static readonly double[] Brass = { 0.63, 0.48, 0.2 }, DarkBrass = { 0.33, 0.24, 0.1 }, Paper = { 0.86, 0.78, 0.6 }, Ink = { 0.17, 0.12, 0.08 }, Red = { 0.62, 0.13, 0.1 };

    /// <summary>One dial on the screen.</summary>
    sealed class Dial
    {
        public LoadedTexture Texture;
        public string Shown;
        public long DrawnAt = -1000;
    }

    readonly ICoreClientAPI capi;
    readonly Dictionary<Type, Dial> dials = new();
    double card, speed;
    bool cardKnown;

    public double RenderOrder => 0.9;
    public int RenderRange => 0;

    public InstrumentView(ICoreClientAPI api)
    {
        capi = api;
        Measuring = 0;
        Measured = double.NaN;
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        var entity = capi.World?.Player?.Entity;
        if (entity == null || capi.HideGuis) return;
        var right = entity.RightHandItemSlot?.Itemstack?.Collectible as Instrument;
        var left = entity.LeftHandItemSlot?.Itemstack?.Collectible as Instrument;
        if (left?.GetType() == right?.GetType()) left = null;
        if (right is not ItemSextant && left is not ItemSextant) Measured = double.NaN;
        if (right is ItemCompass || left is ItemCompass) TurnCard(entity.Pos.X, entity.Pos.Z, entity.Pos.GetViewVector(), deltaTime);
        else cardKnown = false;
        int place = 0;
        if (right != null) Show(right, place++, entity.Pos.X, entity.Pos.Z);
        if (left != null) Show(left, place, entity.Pos.X, entity.Pos.Z);
    }

    /// <summary>The card swings a little, like a real one.</summary>
    void TurnCard(double x, double z, Vec3f look, float deltaTime)
    {
        double wanted = Navigation.NorthFrom(x, z, look.X, look.Z);
        if (!cardKnown)
        {
            (card, speed, cardKnown) = (wanted, 0, true);
            return;
        }
        // Small steps, or it gets out of hand when the game is slow
        double left = Math.Min(deltaTime, 0.5);
        while (left > 0)
        {
            double step = Math.Min(left, 0.01);
            speed += (Math.IEEERemainder(wanted - card, 2 * Math.PI) * 70 - speed * 9) * step;
            card = Math.IEEERemainder(card + speed * step, 2 * Math.PI);
            left -= step;
        }
    }

    void Show(Instrument tool, int place, double x, double z)
    {
        if (!dials.TryGetValue(tool.GetType(), out var dial)) dials[tool.GetType()] = dial = new Dial { Texture = new LoadedTexture(capi) };
        double scale = RuntimeEnv.GUIScale;
        int width = (int)Math.Ceiling(Wide * scale), height = (int)Math.Ceiling(Tall * scale);

        Action<Context> draw;
        string now;
        switch (tool)
        {
            case ItemCompass:
                now = Math.Round(card * 180 / Math.PI).ToString();
                draw = context => DrawCompass(context, card);
                break;
            case ItemSextant:
                double measured = Measured;
                float measuring = Measuring;
                now = measured + " " + Math.Round(measuring * 60);
                draw = context => DrawSextant(context, measured, measuring);
                break;
            default:
                var calendar = capi.World.Calendar;
                double home = calendar.HourOfDay / calendar.HoursPerDay, ahead = TimeZones.Ahead(x, z);
                double? here = TimeZones.On ? GameMath.Mod(home + ahead, 1) : null;
                now = Clock(home) + " " + (here is { } hour ? Clock(hour) : "") + Navigation.Longitude(x, z).ToString("0.0");
                draw = context => DrawClock(context, home, here, Navigation.Longitude(x, z));
                break;
        }
        now += " " + width;
        // Drawing it takes a moment, so only when something has changed, and not more than thirty times a second
        long time = capi.ElapsedMilliseconds;
        if (dial.Shown != now && time - dial.DrawnAt >= 33)
        {
            using var surface = new ImageSurface(Format.Argb32, width, height);
            using (var context = new Context(surface))
            {
                context.Scale(scale, scale);
                draw(context);
            }
            capi.Gui.LoadOrUpdateCairoTexture(surface, true, ref dial.Texture);
            (dial.Shown, dial.DrawnAt) = (now, time);
        }
        if (dial.Texture.TextureId == 0) return;
        capi.Render.Render2DTexturePremultipliedAlpha(dial.Texture.TextureId, capi.Render.FrameWidth - (place + 1) * (width + 10.0), capi.Render.FrameHeight - height - 10.0, (double)width, (double)height, 50f, null);
    }

    public void Dispose()
    {
        foreach (var dial in dials.Values) dial.Texture?.Dispose();
        dials.Clear();
    }

    // ---- Drawing ----

    static void Color(Context context, double[] color, double solid = 1) => context.SetSourceRGBA(color[0], color[1], color[2], solid);

    /// <summary>The brass case with a sheet of paper in it. From here on (0, 0) is the middle.</summary>
    static void DrawCase(Context context)
    {
        context.Translate(Middle, Radius + 8);
        Circle(context, 0, 2, Radius + 3);
        context.SetSourceRGBA(0, 0, 0, 0.35);
        context.Fill();
        Circle(context, 0, 0, Radius);
        Color(context, DarkBrass);
        context.Fill();
        Circle(context, 0, 0, Radius - 1.5);
        Color(context, Brass);
        context.Fill();
        // Some light on the brass
        context.LineWidth = 2;
        context.SetSourceRGBA(1, 0.9, 0.6, 0.45);
        context.NewPath();
        context.Arc(0, 0, Radius - 4, Math.PI * 1.05, Math.PI * 1.6);
        context.Stroke();
        Circle(context, 0, 0, Radius - 8);
        Color(context, DarkBrass);
        context.Fill();
        Circle(context, 0, 0, Radius - 9.5);
        Color(context, Paper);
        context.Fill();
    }

    static void Circle(Context context, double x, double y, double radius)
    {
        context.NewPath();
        context.Arc(x, y, radius, 0, 2 * Math.PI);
    }

    /// <summary>A line on the dial, pointing away from the middle.</summary>
    static void Tick(Context context, double angle, double from, double to, double width, double[] color)
    {
        context.NewPath();
        context.LineWidth = width;
        context.MoveTo(Math.Sin(angle) * from, -Math.Cos(angle) * from);
        context.LineTo(Math.Sin(angle) * to, -Math.Cos(angle) * to);
        Color(context, color);
        context.Stroke();
    }

    /// <summary>A pointed hand from the middle.</summary>
    static void Hand(Context context, double angle, double length, double width, double[] color)
    {
        context.Save();
        context.Rotate(angle);
        context.NewPath();
        context.MoveTo(0, -length);
        context.LineTo(width, 0);
        context.LineTo(0, width * 1.6);
        context.LineTo(-width, 0);
        context.ClosePath();
        Color(context, color);
        context.Fill();
        context.Restore();
    }

    static void Letter(Context context, string text, double x, double y, double size, double[] color, bool bold = true)
    {
        context.SelectFontFace(GuiStyle.StandardFontName, FontSlant.Normal, bold ? FontWeight.Bold : FontWeight.Normal);
        context.SetFontSize(size);
        var extents = context.TextExtents(text);
        context.MoveTo(x - extents.Width / 2 - extents.XBearing, y - extents.Height / 2 - extents.YBearing);
        Color(context, color);
        context.ShowText(text);
    }

    /// <summary>A line of white text under the dial, readable on anything.</summary>
    static void Line(Context context, string text, double y, double size = 16)
    {
        context.SelectFontFace(GuiStyle.StandardFontName, FontSlant.Normal, FontWeight.Bold);
        context.SetFontSize(size);
        var extents = context.TextExtents(text);
        context.NewPath();
        context.MoveTo(-extents.Width / 2 - extents.XBearing, y);
        context.TextPath(text);
        context.LineJoin = LineJoin.Round;
        context.LineWidth = 4;
        context.SetSourceRGBA(0, 0, 0, 0.7);
        context.StrokePreserve();
        context.SetSourceRGBA(0.95, 0.9, 0.8, 1);
        context.Fill();
    }

    static readonly string[] Winds = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };

    /// <param name="north">How far to the right of straight ahead north is.</param>
    internal static void DrawCompass(Context context, double north)
    {
        DrawCase(context);
        context.Save();
        context.Rotate(north);
        for (int i = 0; i < 32; i++) Tick(context, i * Math.PI / 16, i % 4 == 0 ? 52 : 56, 61, i % 4 == 0 ? 2 : 1, Ink);
        // The star of the winds
        for (int i = 1; i < 8; i += 2) Hand(context, i * Math.PI / 4, 30, 5, Brass);
        for (int i = 1; i < 4; i++) Hand(context, i * Math.PI / 2, 36, 7, Ink);
        Hand(context, 0, 38, 7, Red);
        for (int i = 0; i < 4; i++)
        {
            context.Save();
            context.Rotate(i * Math.PI / 2);
            Letter(context, "NESW"[i].ToString(), 0, -45, 15, i == 0 ? Red : Ink);
            context.Restore();
        }
        context.Restore();
        Circle(context, 0, 0, 4);
        Color(context, DarkBrass);
        context.Fill();
        // Straight ahead
        context.NewPath();
        context.MoveTo(0, -Radius + 11);
        context.LineTo(-5, -Radius + 1);
        context.LineTo(5, -Radius + 1);
        context.ClosePath();
        Color(context, Red);
        context.Fill();
        Line(context, Winds[(int)GameMath.Mod(Math.Round(-north / (Math.PI / 4)), 8)], Radius + 24);
    }

    /// <param name="latitude">Not a number when nothing has been measured.</param>
    internal static void DrawSextant(Context context, double latitude, float measuring)
    {
        DrawCase(context);
        // A scale from 0 to 90 degrees at the bottom, with the arm turning around the top
        const double top = -38, reach = 86, half = Math.PI / 6;
        double Angle(double degrees) => Math.PI + half - degrees / 90 * 2 * half;
        context.Save();
        Circle(context, 0, 0, Radius - 9.5);
        context.Clip();
        context.Translate(0, top);
        foreach (double end in new[] { 0.0, 90 }) Tick(context, Angle(end), 0, reach, 4, Brass);
        context.NewPath();
        context.LineWidth = 9;
        context.Arc(0, 0, reach, Math.PI / 2 - half - 0.03, Math.PI / 2 + half + 0.03);
        Color(context, Brass);
        context.Stroke();
        for (int degrees = 0; degrees <= 90; degrees += 5) Tick(context, Angle(degrees), degrees % 15 == 0 ? reach - 9 : reach - 6, reach + 4, degrees % 15 == 0 ? 1.6 : 0.8, Ink);
        for (int degrees = 0; degrees <= 90; degrees += 30)
        {
            // The first and the last a little to the inside, next to the brass
            double at = Angle(degrees + (degrees == 0 ? 9 : degrees == 90 ? -9 : 0));
            Letter(context, degrees.ToString(), Math.Sin(at) * (reach - 18), -Math.Cos(at) * (reach - 18), 10, Ink);
        }
        bool known = !double.IsNaN(latitude);
        // While you measure, the arm goes up and down until it has found the right place
        double arm = measuring > 0 ? 45 + 40 * Math.Sin(measuring * 7) * (1.1 - measuring) : known ? Math.Abs(latitude) : 0;
        Tick(context, Angle(arm), -8, reach + 2, 3, Red);
        Circle(context, 0, 0, 5);
        Color(context, DarkBrass);
        context.Fill();
        context.Restore();
        if (measuring > 0) Line(context, "measuring...", Radius + 24);
        else if (known) Line(context, Navigation.Degrees(latitude, "north", "south", "on the equator"), Radius + 24);
        else
        {
            Line(context, "hold right mouse", Radius + 22, 13);
            Line(context, "on the sun or stars", Radius + 38, 13);
        }
    }

    static string Clock(double day)
    {
        int minutes = (int)(GameMath.Mod(day, 1) * 24 * 60);
        return $"{minutes / 60:00}:{minutes % 60:00}";
    }

    /// <param name="home">The time where the time of the world is kept, as a part of the day.</param>
    /// <param name="here">And where you are, or nothing when it is the same everywhere.</param>
    internal static void DrawClock(Context context, double home, double? here, double longitude)
    {
        DrawCase(context);
        for (int i = 0; i < 60; i++) Tick(context, i * Math.PI / 30, i % 5 == 0 ? 55 : 58, 61, i % 5 == 0 ? 2 : 0.8, Ink);
        for (int i = 1; i <= 12; i++) Letter(context, i.ToString(), Math.Sin(i * Math.PI / 6) * 46, -Math.Cos(i * Math.PI / 6) * 46, 12, Ink);
        // The clock keeps the time of home, and the red hand shows the hour here
        if (here != null) Hand(context, here.Value * 4 * Math.PI, 30, 3.5, Red);
        Hand(context, home * 4 * Math.PI, 30, 4.5, Ink);
        Hand(context, home * 48 * Math.PI, 50, 3, Ink);
        Circle(context, 0, 0, 4);
        Color(context, Brass);
        context.Fill();
        if (here == null)
        {
            Line(context, Clock(home), Radius + 24);
            return;
        }
        Line(context, "here " + Clock(here.Value) + "   home " + Clock(home), Radius + 22, 13);
        Line(context, Navigation.Degrees(longitude, "east of home", "west of home", "right at home"), Radius + 40, 13);
    }
}
