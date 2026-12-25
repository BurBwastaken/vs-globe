using System;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// Draws meshes that nothing else draws. The game gets everything ready for a mesh and takes it away again each time, which for
/// hundreds of them in every frame costs more than the drawing. Here each mesh is made ready once.
/// </summary>
static class FastMesh
{
    /// <summary>Its name depends on the version of the game.</summary>
    static readonly Func<VAO, int> Corners = Find();

    static Func<VAO, int> Find()
    {
        if (AccessTools.PropertyGetter(typeof(VAO), "IndexBufferId") is { } getter) return getter.CreateDelegate<Func<VAO, int>>();
        var field = AccessTools.FieldRefAccess<VAO, int>("vboIdIndex");
        return mesh => field(mesh);
    }

    /// <param name="ready">Kept next to the mesh: which one was made ready.</param>
    public static void Draw(MeshRef mesh, ref MeshRef ready)
    {
        if (mesh is not VAO vao || vao.VaoId == 0 || vao.Disposed) return;
        GL.BindVertexArray(vao.VaoId);
        if (ready != mesh)
        {
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, Corners(vao));
            ready = mesh;
        }
        GL.DrawElements(PrimitiveType.Triangles, vao.IndicesCount, DrawElementsType.UnsignedInt, 0);
    }

    /// <summary>After the last one, or the next thing that is made would change it.</summary>
    public static void Done() => GL.BindVertexArray(0);
}
