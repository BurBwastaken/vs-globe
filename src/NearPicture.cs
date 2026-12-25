using System;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// The game's own blocks a few hundred blocks away are about as thin as a dot on the screen too, so on a hillside the bright tops came
/// and went with every move of the camera. While the game draws its land, each dot here looks at several places. What was drawn before,
/// such as the sky and far land, is copied in first, so that see-through edges have the right thing behind them.
/// </summary>
public sealed class NearPicture
{
    /// <summary>Whether to do it at all.</summary>
    public static bool Wanted = true;

    /// <summary>At how many places each dot looks: to begin with, and if that is easy for the graphics card.</summary>
    const int Looks = 4, Most = 8;

    /// <summary>In milliseconds for the graphics card: how much longer land may take with those many looks.</summary>
    const double Patience = 4, Easy = 2.5;

    /// <summary>In dots. Bigger pictures than this have small enough dots without it.</summary>
    const int Biggest = 9_000_000;

    /// <summary>The game has 4 pictures at most. Other mods could add some.</summary>
    const int MostPictures = 6;

    const string Everywhere = "#version 330 core\nvoid main() { gl_Position = vec4(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0, 0.0, 1.0); }\n";

    readonly ILogger log;
    readonly int[] view = new int[4];
    readonly int[] theirs = new int[MostPictures], ours = new int[MostPictures], formats = new int[MostPictures];
    int buffer, depths, theirDepth, depthFormat, count, program, points;
    int width, height, samples;
    int before, beforeRead;
    bool broken, told;

    public NearPicture(ILogger log) => this.log = log;

    // ---- Around the game's own drawing ----

    static NearPicture picture;
    static ClientMain current;

    public static void Apply(Harmony harmony) => harmony.Patch(Patches.Need(typeof(ChunkRenderer), "RenderOpaque"),
        prefix: new HarmonyMethod(typeof(NearPicture), nameof(Before)), finalizer: new HarmonyMethod(typeof(NearPicture), nameof(After)));

    static void Before(ClientMain ___game, out int __state)
    {
        __state = 0;
        if (current != ___game)
        {
            // The old one went with its world
            picture?.Free();
            (picture, current) = (null, ___game);
        }
        if (!Wanted)
        {
            picture?.Free();
            picture = null;
            return;
        }
        var main = ___game.Platform.FrameBuffers[(int)EnumFrameBuffer.Primary];
        if (main == null) return;
        picture ??= new NearPicture(___game.Logger);
        __state = picture.Begin(main.FboId) ? 2 : 1;
    }

    /// <summary>The world is closed.</summary>
    public static void Leave()
    {
        picture?.Free();
        (picture, current) = (null, null);
    }

    static void After(int __state)
    {
        if (__state == 2) picture?.End();
        if (__state != 0) picture?.Stop();
    }

    /// <summary>
    /// At the edge of a block a dot can look at the block without its middle being on it. The place on the block's picture would then
    /// be next to it, where another block's picture is. This keeps it on the block.
    /// </summary>
    public static string Inside(string code) => Regex.Replace(code, @"^([ \t]*)(in|out)([ \t]+vec2[ \t]+uv2?[ \t]*;)", "$1centroid $2$3", RegexOptions.Multiline);

    // ---- The picture ----

    int rest;

    /// <summary>From now on land is drawn in here. False when that doesn't work, and then nothing has changed.</summary>
    /// <param name="main">The game's picture. Anything else that is being drawn stays as it is.</param>
    public bool Begin(int main)
    {
        if (broken || main == 0) return false;
        // Asking takes time, and what didn't work a moment ago won't work now
        if (rest > 0 && rest-- > 0) return false;
        rest = 90;
        before = GL.GetInteger(GetPName.DrawFramebufferBinding);
        if (before != main) return false;
        GL.GetInteger(GetPName.Viewport, view);
        if (view[0] != 0 || view[1] != 0 || view[2] <= 0 || view[3] <= 0 || (long)view[2] * view[3] > Biggest) return false;
        rest = 0;
        while (!told && GL.GetError() != ErrorCode.NoError) { }
        beforeRead = GL.GetInteger(GetPName.ReadFramebufferBinding);
        int looks = Next();
        if (looks == 0)
        {
            if (decided) rest = 90;
            return false;
        }
        try
        {
            Prepare(looks);
            Copy();
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
            GL.Enable(EnableCap.Multisample);
            return true;
        }
        catch (InvalidOperationException e)
        {
            Back();
            FreePicture();
            if (samples > Looks) most = Looks;
            else GiveUp(e.Message);
            return false;
        }
    }

    void Copy()
    {
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, before);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
        int reading = GL.GetInteger(GetPName.ReadBuffer);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        if (scissor) GL.Disable(EnableCap.ScissorTest);
        for (int i = 0; i < count; i++)
        {
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0 + i);
            GL.DrawBuffer(DrawBufferMode.ColorAttachment0 + i);
            GL.BlitFramebuffer(0, 0, width, height, 0, 0, width, height, i == 0 ? ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit : ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        }
        GL.ReadBuffer((ReadBufferMode)reading);
        GL.DrawBuffers(count, Pictures(count));
        if (scissor) GL.Enable(EnableCap.ScissorTest);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, beforeRead);
    }

    static DrawBuffersEnum[] Pictures(int count)
    {
        var all = new DrawBuffersEnum[count];
        for (int i = 0; i < count; i++) all[i] = DrawBuffersEnum.ColorAttachment0 + i;
        return all;
    }

    /// <summary>Puts it into the game's picture.</summary>
    public void End()
    {
        Back();
        int array = GL.GetInteger(GetPName.VertexArrayBinding), used = GL.GetInteger(GetPName.CurrentProgram), unit = GL.GetInteger(GetPName.ActiveTexture);
        int compare = GL.GetInteger(GetPName.DepthFunc);
        bool cull = GL.IsEnabled(EnableCap.CullFace), deep = GL.IsEnabled(EnableCap.DepthTest), write = GL.GetBoolean(GetPName.DepthWritemask);
        var blend = new bool[count];
        for (int i = 0; i < count; i++)
        {
            blend[i] = GL.IsEnabled(IndexedEnableCap.Blend, i);
            GL.Disable(IndexedEnableCap.Blend, i);
        }
        var bound = new int[count + 1];
        for (int i = 0; i <= count; i++)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + i);
            bound[i] = GL.GetInteger(GetPName.TextureBinding2DMultisample);
            GL.BindTexture(TextureTarget.Texture2DMultisample, i == count ? depths : ours[i]);
        }
        GL.UseProgram(program);
        GL.Uniform1(GL.GetUniformLocation(program, "samples"), samples);
        GL.BindVertexArray(points);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Always);
        GL.DepthMask(true);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        GL.DepthMask(write);
        GL.DepthFunc((DepthFunction)compare);
        if (!deep) GL.Disable(EnableCap.DepthTest);
        if (cull) GL.Enable(EnableCap.CullFace);
        for (int i = 0; i < count; i++) if (blend[i]) GL.Enable(IndexedEnableCap.Blend, i);
        for (int i = 0; i <= count; i++)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + i);
            GL.BindTexture(TextureTarget.Texture2DMultisample, bound[i]);
        }
        GL.ActiveTexture((TextureUnit)unit);
        GL.BindVertexArray(array);
        GL.UseProgram(used);
        if (told) return;
        told = true;
        if (GL.GetError() is var error && error != ErrorCode.NoError) GiveUp(error.ToString());
        else log.Notification("[vsglobe] The game's land has a picture of its own, {0} x {1}, {2} looks for each dot", width, height, samples);
    }

    // ---- How long it takes ----

    // Once, when most land is there: a moment without, one with a few looks and one with many. Then it stays with the best that is quick enough
    const int Wait = 1800, Turn = 24, Skip = 8, Kept = Turn - Skip;
    static readonly int[] Tries = { 0, Looks, Most };
    readonly int[] clocks = new int[Tries.Length * Kept * 2];
    int frame, chosen = Looks, most = Most, running = -1;
    bool decided;

    int Next()
    {
        if (decided) return Math.Min(chosen, most);
        int since = frame++ - Wait;
        if (since < 0) return Looks;
        int turn = since / Turn, at = since % Turn;
        if (turn < Tries.Length)
        {
            if (clocks[0] == 0) GL.GenQueries(clocks.Length, clocks);
            if (at >= Skip) GL.QueryCounter(clocks[running = (turn * Kept + at - Skip) * 2], QueryCounterTarget.Timestamp);
            return Math.Min(Tries[turn], most);
        }
        // The graphics card is a few frames behind
        if (since == Tries.Length * Turn + 30) Decide();
        return Looks;
    }

    /// <summary>The game's land is drawn.</summary>
    public void Stop()
    {
        if (running >= 0) GL.QueryCounter(clocks[running + 1], QueryCounterTarget.Timestamp);
        running = -1;
    }

    void Decide()
    {
        decided = true;
        var took = new double[Tries.Length];
        for (int turn = 0; turn < took.Length; turn++)
        {
            var all = new double[Kept];
            for (int i = 0; i < Kept; i++)
            {
                GL.GetQueryObject(clocks[(turn * Kept + i) * 2], GetQueryObjectParam.QueryResult, out long from);
                GL.GetQueryObject(clocks[(turn * Kept + i) * 2 + 1], GetQueryObjectParam.QueryResult, out long to);
                all[i] = (to - from) / 1e6;
            }
            Array.Sort(all);
            took[turn] = all[Kept / 2];
        }
        chosen = most >= Most && took[2] - took[0] <= Easy ? Most : took[1] - took[0] <= Patience ? Looks : 0;
        log.Notification("[vsglobe] The graphics card needs {0:0.0} ms for the game's land, {1:0.0} with {2} looks for each dot and {3:0.0} with {4}. From now on: {5}", took[0], took[1], Looks, took[2], Most, chosen == 0 ? "none" : chosen);
        if (chosen == 0) FreePicture();
    }

    void Back()
    {
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, before);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, beforeRead);
    }

    void Prepare(int looks)
    {
        static int Attached(FramebufferAttachment which)
        {
            GL.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, which, FramebufferParameterName.FramebufferAttachmentObjectType, out int kind);
            if (kind == 0) return 0;
            if (kind != (int)All.Texture) throw new InvalidOperationException("the game's picture isn't a texture");
            GL.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, which, FramebufferParameterName.FramebufferAttachmentObjectName, out int name);
            return name;
        }
        looks = Math.Min(looks, Math.Min(GL.GetInteger(GetPName.MaxColorTextureSamples), GL.GetInteger(GetPName.MaxDepthTextureSamples)));
        int depth = Attached(FramebufferAttachment.DepthAttachment), found = 0;
        bool same = buffer != 0 && (width, height, samples) == (view[2], view[3], looks) && depth == theirDepth;
        for (int i = 0; i < MostPictures; i++)
        {
            int name = Attached(FramebufferAttachment.ColorAttachment0 + i);
            if (name == 0) break;
            same &= theirs[i] == name;
            theirs[i] = name;
            found++;
        }
        if (same && found == count) return;
        FreePicture();
        (width, height, samples, theirDepth) = (view[2], view[3], looks, depth);
        if (looks < 2) throw new InvalidOperationException("this graphics card can't");
        if (depth == 0 || found == 0) throw new InvalidOperationException("the game's picture is different than expected");
        if (found != count || program == 0)
        {
            if (program != 0) GL.DeleteProgram(program);
            program = Link(found);
        }
        count = found;
        if (points == 0) points = GL.GenVertexArray();

        int flat = GL.GetInteger(GetPName.TextureBinding2D), many = GL.GetInteger(GetPName.TextureBinding2DMultisample);
        int Like(int texture, out int format)
        {
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureInternalFormat, out format);
            GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureWidth, out int wide);
            GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureHeight, out int tall);
            if (wide != width || tall != height) throw new InvalidOperationException("the game's pictures have different sizes");
            int made = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2DMultisample, made);
            GL.TexImage2DMultisample(TextureTargetMultisample.Texture2DMultisample, samples, (PixelInternalFormat)format, width, height, true);
            return made;
        }
        try
        {
            for (int i = 0; i < count; i++) ours[i] = Like(theirs[i], out formats[i]);
            depths = Like(theirDepth, out depthFormat);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, flat);
            GL.BindTexture(TextureTarget.Texture2DMultisample, many);
        }
        buffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
        for (int i = 0; i < count; i++) GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0 + i, TextureTarget.Texture2DMultisample, ours[i], 0);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2DMultisample, depths, 0);
        GL.DrawBuffers(count, Pictures(count));
        if (GL.GetError() is var error && error != ErrorCode.NoError) throw new InvalidOperationException(error.ToString());
        var state = GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer);
        if (state != FramebufferErrorCode.FramebufferComplete) throw new InvalidOperationException(state.ToString());
        told = false;
    }

    // Colours and glow are averages. The others say where something is and how it is turned, and half of two places is nowhere, so
    // those come from whatever is closest
    int Link(int pictures)
    {
        var code = new StringBuilder("#version 330 core\n#extension GL_ARB_explicit_attrib_location: enable\nuniform int samples;\nuniform sampler2DMS depths;\n");
        for (int i = 0; i < pictures; i++) code.Append($"uniform sampler2DMS part{i};\nlayout(location = {i}) out vec4 out{i};\n");
        // SheyderMod lights the game's land afterwards, once for each dot. It marks that land in the second picture and keeps the plain
        // colour in the fourth. Land that still gets its light can't be mixed with what already has it, so there the most common of the two
        // wins. The average of the directions gives nearly the average of the light
        code.Append(pictures < 2 ? "#define LATER(i) false\n" : "#define LATER(i) (texelFetch(part1, at, i).g < -1.001)\n");
        code.Append("void main() {\n\tivec2 at = ivec2(gl_FragCoord.xy);\n\tint nearest = 0, later = 0, used = 0;\n\tfloat closest = 2.0;\n");
        code.Append("\tfor (int i = 0; i < samples; i++) if (LATER(i)) later++;\n\tbool dark = later * 2 >= samples;\n");
        code.Append("\tfor (int i = 0; i < samples; i++) {\n\t\tif (LATER(i) != dark) continue;\n\t\tused++;\n\t\tfloat one = texelFetch(depths, at, i).r;\n\t\tif (one < closest) { closest = one; nearest = i; }\n\t}\n\tgl_FragDepth = closest;\n");
        for (int i = 0; i < pictures; i++)
        {
            string all = $"\t\tvec4 sum = vec4(0.0);\n\t\tfor (int i = 0; i < samples; i++) if (LATER(i) == dark) sum += texelFetch(part{i}, at, i);\n\t\tout{i} = sum / float(used);\n";
            code.Append($"\tout{i} = texelFetch(part{i}, at, nearest);\n");
            if (i < 2) code.Append("\t{\n" + all + "\t}\n");
            else if (i < 4) code.Append("\tif (dark) {\n" + (i == 2 ? "\t\tfloat kept = out2.a;\n" : "") + all + (i == 2 ? "\t\tout2.a = kept;\n" : "") + "\t}\n");
        }
        int result = FarPicture.Link(Everywhere, code.Append("}\n").ToString()), used = GL.GetInteger(GetPName.CurrentProgram);
        GL.UseProgram(result);
        for (int i = 0; i < pictures; i++) GL.Uniform1(GL.GetUniformLocation(result, "part" + i), i);
        GL.Uniform1(GL.GetUniformLocation(result, "depths"), pictures);
        GL.UseProgram(used);
        return result;
    }

    void GiveUp(string why)
    {
        broken = true;
        Free();
        log.Warning("[vsglobe] The edges of the game's land can't be made smooth, so far away it can flicker a bit: {0}", why);
    }

    void FreePicture()
    {
        if (buffer != 0) GL.DeleteFramebuffer(buffer);
        if (depths != 0) GL.DeleteTexture(depths);
        for (int i = 0; i < MostPictures; i++) if (ours[i] != 0) GL.DeleteTexture(ours[i]);
        Array.Clear(ours);
        buffer = depths = 0;
    }

    public void Free()
    {
        FreePicture();
        if (program != 0) GL.DeleteProgram(program);
        if (points != 0) GL.DeleteVertexArray(points);
        if (clocks[0] != 0) GL.DeleteQueries(clocks.Length, clocks);
        Array.Clear(clocks);
        program = points = count = 0;
    }
}
