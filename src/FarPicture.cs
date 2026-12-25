using System;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// Far land is drawn into a picture of its own first, for two reasons. Small steps far away are thinner than a dot on the screen, so
/// they came and went with every move of the camera. Here each dot looks at several places and takes the average. And the game
/// measures distance so roughly far away that a tree and the hill behind it could swap places. Here it starts to measure further
/// away, which makes it exact. After that the picture is put in the game's own, together with the distances the way the game wants them.
/// </summary>
public sealed class FarPicture
{
    /// <summary>Nothing is further away than this.</summary>
    const float Furthest = 200000;

    /// <summary>At how many places each dot of the picture looks.</summary>
    public static int Looks = 4;

    /// <summary>
    /// How many times as wide and high as the screen the picture is. Blocks of one step, a few hundred blocks away, are about as big as
    /// a dot: with 4 looks one in ten dots still jumped, with 16 one in a thousand.
    /// </summary>
    public static int Finer = 2;

    /// <summary>In milliseconds for the graphics card. If it takes longer than this it isn't worth it, and the picture gets as big as the screen.</summary>
    const double Patience = 5;

    const string Everywhere = "#version 330 core\nvoid main() { gl_Position = vec4(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0, 0.0, 1.0); }\n";

    // The other three are what the game's own shaders tell the rest of the game about what they drew. As in farland.fsh
    const string Together = @"#version 330 core
#extension GL_ARB_explicit_attrib_location: enable
uniform sampler2DMS colours;
uniform sampler2DMS depths;
uniform int samples;
uniform int finer;
uniform ivec2 corner;
uniform float nearest;
uniform vec2 projection;
// Whether there are two layers: the nearer half of the distances is far land, and the other half is what is always behind it
uniform int layers;
// What is behind the game's own water where nothing is drawn. behind.a: how much of it. sea: the bend, how high the camera is above
// the sea, how steep you look at the horizon, and up to where the game's own water goes
uniform vec4 behind;
uniform vec4 sea;
uniform mat4 toWorld;
uniform vec2 dots;
layout(location = 0) out vec4 outColor;
layout(location = 1) out vec4 outGlow;
layout(location = 2) out vec4 outGNormal;
layout(location = 3) out vec4 outGPosition;
void main() {
	ivec2 at = ivec2(gl_FragCoord.xy) - corner;
	vec4 sum = vec4(0.0);
	float closest = 1.0;
	for (int part = 0; part < finer * finer; part++) {
		ivec2 here = at * finer + ivec2(part % finer, part / finer);
		for (int i = 0; i < samples; i++) {
			vec4 one = texelFetch(colours, here, i);
			if (one.a < 0.5) continue;
			sum += vec4(one.rgb, 1.0);
			closest = min(closest, texelFetch(depths, here, i).r);
		}
	}
	outGlow = vec4(0.0, 0.0, 0.0, 1.0);
	outGNormal = vec4(0.0);
	outGPosition = vec4(0.0, 0.0, 0.0, 2.0);
	if (sum.a < 0.5) {
		// Pieces of the sea floor can be missing for a while, and it ends before far sea begins if it is deep. You would see the sky there
		if (behind.a <= 0.0) discard;
		vec4 there = toWorld * vec4((vec2(at) + 0.5) / dots * 2.0 - 1.0, 1.0, 1.0);
		vec3 look = there.xyz / there.w;
		float steep = -look.y / max(length(look.xz), 0.0001), down = sea.y - 8.0 * steep;
		if (steep <= sea.z || 8.0 + 2.0 * down / (steep + sqrt(max(steep * steep - 4.0 * sea.x * down, 0.0))) > sea.w) discard;
		outColor = behind;
		gl_FragDepth = 0.999999;
		return;
	}
	outColor = vec4(sum.rgb / sum.a, sum.a / float(samples * finer * finer));
	if (layers > 0) closest = min(closest < 0.5 ? closest * 2.0 : closest * 2.0 - 1.0, 1.0);
	const float furthest = 200000.0, squeeze = 2000.0;
	float away = 2.0 * furthest * nearest / (furthest + nearest - (closest * 2.0 - 1.0) * (furthest - nearest));
	// The same as in farland.vsh
	float there = (projection.y - projection.x * min(away, squeeze)) / min(away, squeeze);
	if (away > squeeze) there = mix(there, 0.99999, 1.0 - squeeze / away);
	gl_FragDepth = clamp(there * 0.5 + 0.5, 0.0, 1.0);
}
";

    readonly ILogger log;
    int buffer, colours, depths, program, points;
    int width, height, samples, finer = 1;
    bool broken, told;

    // How everything was before. Asking for that can make the game wait until the graphics driver is done with all it was told, and it
    // is the same in every frame. So it is asked now and then, and when the game starts to draw into something else
    int before, unit, array, used, compare, first, second, attached;
    bool cull, blend, ask = true;
    readonly int[] view = new int[4], mix = new int[4];
    long lastKey;
    int asks;
    const int AskEvery = 90;

    public FarPicture(ILogger log) => this.log = log;

    /// <summary>From now on everything is drawn in here. False when that doesn't work, and then nothing has changed.</summary>
    /// <param name="smooth">Whether each dot looks at more than one place.</param>
    /// <param name="key">Something that is different when the game draws into something else. 0 is not known.</param>
    public bool Begin(bool smooth, long key = 0)
    {
        if (broken) return false;
        layers = false;
        while (!told && GL.GetError() != ErrorCode.NoError) { }
        ask = key == 0 || key != lastKey || ++asks >= AskEvery;
        lastKey = key;
        if (ask)
        {
            asks = 0;
            before = GL.GetInteger(GetPName.DrawFramebufferBinding);
            GL.GetInteger(GetPName.Viewport, view);
        }
        if (view[2] <= 0 || view[3] <= 0) return false;
        try
        {
            // With the game's own resolution set higher than the screen the dots are small enough already
            finer = smooth && !slow && (long)view[2] * view[3] <= 6_000_000 ? Finer : 1;
            Clock(0);
            Prepare(view[2] * finer, view[3] * finer, smooth ? Looks : 1);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
            GL.Viewport(0, 0, width, height);
            GL.Disable(EnableCap.ScissorTest);
            GL.DepthMask(true);
            GL.ColorMask(true, true, true, true);
            GL.ClearBuffer(ClearBuffer.Color, 0, new float[4]);
            GL.ClearBuffer(ClearBuffer.Depth, 0, new[] { 1f });
            return true;
        }
        catch (InvalidOperationException e)
        {
            Back();
            if (finer > 1)
            {
                slow = true;
                log.Notification("[vsglobe] No room for a finer picture of far land: {0}", e.Message);
                return false;
            }
            GiveUp(e.Message);
            return false;
        }
    }

    /// <summary>What is drawn after this is always behind what is drawn after calling it again with false, however far away it is.</summary>
    public void Behind(bool on)
    {
        layers = true;
        GL.DepthRange(on ? 0.5 : 0.0, on ? 1.0 : 0.49999);
    }
    bool layers;

    readonly System.Collections.Generic.Dictionary<string, int> places = new();

    int At(string name) => places.TryGetValue(name, out int place) ? place : places[name] = GL.GetUniformLocation(program, name);

    /// <summary>Puts it into the game's picture, where the sky already is.</summary>
    /// <param name="nearest">What the shader was told.</param>
    /// <param name="matrix">The game's projection.</param>
    /// <param name="behind">The colour behind the game's water, or null for none, with the shape of the sea and from the screen to the world.</param>
    public void End(float nearest, float[] matrix, Vec4f behind = null, Vec4f sea = null, float[] toWorld = null)
    {
        Back();
        if (ask)
        {
            var asking = Smoothness.Mark.Now;
            (array, used) = (GL.GetInteger(GetPName.VertexArrayBinding), GL.GetInteger(GetPName.CurrentProgram));
            asking.Part("waiting for the driver");
            unit = GL.GetInteger(GetPName.ActiveTexture);
            compare = GL.GetInteger(GetPName.DepthFunc);
            (cull, blend) = (GL.IsEnabled(EnableCap.CullFace), GL.IsEnabled(EnableCap.Blend));
            attached = GL.GetInteger(GetPName.MaxDrawBuffers);
            // These are asked for the first picture, the only one that changes
            (mix[0], mix[1]) = (GL.GetInteger(GetPName.BlendSrcRgb), GL.GetInteger(GetPName.BlendDstRgb));
            (mix[2], mix[3]) = (GL.GetInteger(GetPName.BlendSrcAlpha), GL.GetInteger(GetPName.BlendDstAlpha));
        }
        // Without this unit two of the game's textures would be missing afterwards
        GL.ActiveTexture(TextureUnit.Texture0);
        if (ask) first = GL.GetInteger(GetPName.TextureBinding2DMultisample);
        GL.BindTexture(TextureTarget.Texture2DMultisample, colours);
        GL.ActiveTexture(TextureUnit.Texture1);
        if (ask) second = GL.GetInteger(GetPName.TextureBinding2DMultisample);
        GL.BindTexture(TextureTarget.Texture2DMultisample, depths);
        GL.UseProgram(program);
        GL.Uniform1(At("colours"), 0);
        GL.Uniform1(At("depths"), 1);
        GL.Uniform1(At("samples"), samples);
        GL.Uniform1(At("finer"), finer);
        GL.Uniform2(At("corner"), view[0], view[1]);
        GL.Uniform1(At("nearest"), nearest);
        GL.Uniform1(At("layers"), layers ? 1 : 0);
        GL.Uniform2(At("projection"), matrix[10], matrix[14]);
        GL.Uniform4(At("behind"), behind?.R ?? 0, behind?.G ?? 0, behind?.B ?? 0, behind?.A ?? 0);
        if (behind != null)
        {
            GL.Uniform4(At("sea"), sea.X, sea.Y, sea.Z, sea.W);
            GL.UniformMatrix4(At("toWorld"), 1, false, toWorld);
            GL.Uniform2(At("dots"), (float)view[2], (float)view[3]);
        }
        GL.BindVertexArray(points);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.DepthMask(true);
        // Where land covers only a part of a dot the sky is seen through it. The other pictures can't be half of something
        GL.Enable(IndexedEnableCap.Blend, 0);
        for (int i = 1; i < Math.Min(attached, 6); i++) GL.Disable(IndexedEnableCap.Blend, i);
        GL.BlendFuncSeparate(0, BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha, BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        if (blend) GL.Enable(EnableCap.Blend);
        else GL.Disable(EnableCap.Blend);
        GL.BlendFuncSeparate(0, (BlendingFactorSrc)mix[0], (BlendingFactorDest)mix[1], (BlendingFactorSrc)mix[2], (BlendingFactorDest)mix[3]);
        GL.DepthFunc((DepthFunction)compare);
        if (cull) GL.Enable(EnableCap.CullFace);
        GL.BindTexture(TextureTarget.Texture2DMultisample, second);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2DMultisample, first);
        GL.ActiveTexture((TextureUnit)unit);
        GL.BindVertexArray(array);
        GL.UseProgram(used);
        Clock(1);
        if (told) return;
        told = true;
        if (GL.GetError() is var error && error != ErrorCode.NoError) GiveUp(error.ToString());
        else log.Notification("[vsglobe] Far land has a picture of its own, {0} x {1}, {2} looks for each dot", width, height, samples * finer * finer);
    }

    // When the graphics card started and finished one of the pictures. It is asked much later, or the game would have to wait for it
    readonly int[] clocks = new int[2];
    int asked, measured;
    double took;
    bool slow;

    void Clock(int which)
    {
        if (finer == 1) return;
        if (which == 0 && ++asked < 20 || which == 1 && asked != 20) return;
        if (which == 1) GL.QueryCounter(clocks[1], QueryCounterTarget.Timestamp);
        else if (asked == 20)
        {
            if (clocks[0] == 0) GL.GenQueries(2, clocks);
            GL.QueryCounter(clocks[0], QueryCounterTarget.Timestamp);
        }
        else if (asked >= 40)
        {
            asked = 0;
            GL.GetQueryObject(clocks[1], GetQueryObjectParam.QueryResultAvailable, out int ready);
            if (ready == 0) return;
            GL.GetQueryObject(clocks[0], GetQueryObjectParam.QueryResult, out long from);
            GL.GetQueryObject(clocks[1], GetQueryObjectParam.QueryResult, out long to);
            took += (to - from) / 1e6;
            if (++measured < 15) return;
            slow = took / measured > Patience;
            if (slow || !shown) log.Notification("[vsglobe] The finer picture of far land takes the graphics card {0:0.0} ms{1}", took / measured, slow ? ", so it gets coarser" : "");
            shown = true;
            (took, measured) = (0, 0);
        }
    }
    bool shown;

    void Back()
    {
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, before);
        GL.Viewport(view[0], view[1], view[2], view[3]);
        if (layers) GL.DepthRange(0.0, 1.0);
    }

    int widest, mostSamples;

    void Prepare(int wide, int tall, int wanted)
    {
        if (program == 0)
        {
            places.Clear();
            program = Link(Everywhere, Together);
        }
        if (points == 0) points = GL.GenVertexArray();
        if (mostSamples == 0)
        {
            widest = GL.GetInteger(GetPName.MaxTextureSize);
            mostSamples = Math.Min(GL.GetInteger(GetPName.MaxColorTextureSamples), GL.GetInteger(GetPName.MaxDepthTextureSamples));
        }
        if (wide > widest || tall > widest) throw new InvalidOperationException("too big");
        wanted = Math.Min(wanted, mostSamples);
        if (buffer != 0 && (width, height, samples) == (wide, tall, wanted)) return;
        FreePicture();
        (width, height, samples) = (wide, tall, wanted);
        int bound = GL.GetInteger(GetPName.TextureBinding2DMultisample);
        colours = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2DMultisample, colours);
        GL.TexImage2DMultisample(TextureTargetMultisample.Texture2DMultisample, samples, PixelInternalFormat.Rgba8, width, height, true);
        depths = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2DMultisample, depths);
        GL.TexImage2DMultisample(TextureTargetMultisample.Texture2DMultisample, samples, PixelInternalFormat.DepthComponent32f, width, height, true);
        GL.BindTexture(TextureTarget.Texture2DMultisample, bound);
        buffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2DMultisample, colours, 0);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2DMultisample, depths, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        if (GL.GetError() is ErrorCode.OutOfMemory) throw new InvalidOperationException("out of memory");
        var state = GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer);
        if (state != FramebufferErrorCode.FramebufferComplete) throw new InvalidOperationException(state.ToString());
        told = false;
    }

    internal static int Link(string top, string bottom)
    {
        int Compile(ShaderType type, string code)
        {
            int shader = GL.CreateShader(type);
            GL.ShaderSource(shader, code);
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int fine);
            if (fine == 0) throw new InvalidOperationException(GL.GetShaderInfoLog(shader));
            return shader;
        }
        int vertex = Compile(ShaderType.VertexShader, top), fragment = Compile(ShaderType.FragmentShader, bottom), result = GL.CreateProgram();
        GL.AttachShader(result, vertex);
        GL.AttachShader(result, fragment);
        GL.LinkProgram(result);
        GL.DeleteShader(vertex);
        GL.DeleteShader(fragment);
        GL.GetProgram(result, GetProgramParameterName.LinkStatus, out int linked);
        if (linked == 0) throw new InvalidOperationException(GL.GetProgramInfoLog(result));
        return result;
    }

    void GiveUp(string why)
    {
        broken = true;
        Free();
        log.Warning("[vsglobe] Far land can't have a picture of its own, so it can flicker a bit: {0}", why);
    }

    void FreePicture()
    {
        if (buffer != 0) GL.DeleteFramebuffer(buffer);
        if (colours != 0) GL.DeleteTexture(colours);
        if (depths != 0) GL.DeleteTexture(depths);
        buffer = colours = depths = 0;
    }

    public void Free()
    {
        FreePicture();
        if (program != 0) GL.DeleteProgram(program);
        if (points != 0) GL.DeleteVertexArray(points);
        if (clocks[0] != 0) GL.DeleteQueries(2, clocks);
        program = points = clocks[0] = clocks[1] = 0;
    }
}
