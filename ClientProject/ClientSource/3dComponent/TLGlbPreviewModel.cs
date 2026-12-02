using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SharpGLTF.Runtime;
using SharpGLTF.Schema2;
using SharpGLTF.Transforms;
using Numerics = System.Numerics;
using PrimitiveType = Microsoft.Xna.Framework.Graphics.PrimitiveType;

namespace TeraDeepOcean;

/// <summary>一个客户端 GLB 模型实例，保存自己的姿势，可与其他实例共享网格和贴图。</summary>
public sealed class TLGlbPreviewModel : IDisposable
{
    private readonly ModelAsset asset;
    private readonly SceneInstance scene;
    private readonly Dictionary<string, ModelNode[]> nodes;
    private bool disposed;

    /// <summary>模型导出姿势下的中心和包围半径，适合设置固定取景。</summary>
    public Vector3 Center => (asset.Bounds.Min + asset.Bounds.Max) * 0.5f;
    public float Radius => Math.Max(Vector3.Distance(asset.Bounds.Max, Center), 0.01f);
    public IReadOnlyCollection<string> NodeNames => nodes.Keys;
    /// <summary>按动画索引排列，未命名的动画也占用一个索引。</summary>
    public IReadOnlyList<string?> AnimationNames { get; }

    private TLGlbPreviewModel(ModelAsset asset)
    {
        this.asset = asset;
        scene = asset.Template.CreateInstance();
        nodes = scene.Armature.LogicalNodes
            .Where(node => !string.IsNullOrEmpty(node.Name))
            .GroupBy(node => node.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(node => new ModelNode(node, node.LocalMatrix)).ToArray(),
                StringComparer.Ordinal);
        AnimationNames = Array.AsReadOnly(scene.Armature.AnimationTracks.Select(track => track.Name).ToArray());
        asset.InstanceCount++;
    }

    /// <summary>在客户端图形线程加载模型的默认场景，并创建第一个实例。</summary>
    public static TLGlbPreviewModel Load(GraphicsDevice graphics, string path)
    {
        var model = ModelRoot.Load(path);
        var defaultScene = model.DefaultScene ?? throw new InvalidDataException("GLB 缺少默认场景。");
        var meshNodes = Node.Flatten(defaultScene).Where(node => node.Mesh != null).ToArray();
        if (meshNodes.Length == 0)
        {
            throw new InvalidDataException("GLB 默认场景没有可绘制网格。");
        }

        foreach (var node in meshNodes)
        {
            if (node.Skin != null || node.GetGpuInstancing() != null ||
                node.Mesh.Primitives.Any(primitive => primitive.MorphTargetsCount > 0))
            {
                throw new InvalidDataException($"GLB 节点 {node.Name ?? $"#{node.LogicalIndex}"} 使用了骨骼蒙皮、形态键或 GPU 实例化。当前渲染器支持刚性网格节点。");
            }
        }

        var resources = new List<IDisposable>();
        var textures = new Dictionary<int, Texture2D>();
        var meshes = new Dictionary<int, MeshPart[]>();
        try
        {
            foreach (var mesh in meshNodes.Select(node => node.Mesh).Distinct())
            {
                meshes.Add(mesh.LogicalIndex, mesh.Primitives
                    .Select(primitive => UploadPrimitive(graphics, primitive, textures, resources))
                    .ToArray());
            }

            var bounds = BoundingBox.CreateFromPoints(GetBoundsCorners(meshNodes, meshes));
            var asset = new ModelAsset(graphics, SceneTemplate.Create(defaultScene), meshes, resources, bounds);
            return new TLGlbPreviewModel(asset);
        }
        catch
        {
            foreach (var resource in resources) { resource.Dispose(); }
            throw;
        }
    }

    /// <summary>创建独立姿势的实例，共享当前模型的 GPU 资源。</summary>
    public TLGlbPreviewModel CreateInstance()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return new TLGlbPreviewModel(asset);
    }
    /// <summary>
    /// 取得动画时长，单位是秒。
    /// </summary>
    /// <param name="clipName"></param>
    /// <returns></returns>
    public float GetAnimationDuration(string clipName) => GetAnimationDuration(FindAnimation(clipName));
    /// <summary>
    /// 取得动画时长，单位是秒。
    /// </summary>
    /// <param name="clipIndex">索引</param>
    /// <returns></returns>
    public float GetAnimationDuration(int clipIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return scene.Armature.AnimationTracks[clipIndex].Duration;
    }

    /// <summary>
    /// 采样指定时刻的整套姿势。需要叠加程序控制时，在本方法之后修改节点。
    /// 把模型设为动画指定时刻的姿势。传 loop: true 时，时间会按动画长度循环。
    /// </summary>
    /// <param name="clipName"></param>
    /// <param name="timeSeconds"></param>
    /// <param name="loop"></param>
    public void SampleAnimation(string clipName, float timeSeconds, bool loop = false) =>
        SampleAnimation(FindAnimation(clipName), timeSeconds, loop);

    public void SampleAnimation(int clipIndex, float timeSeconds, bool loop = false)
    {
        float duration = GetAnimationDuration(clipIndex);
        if (!float.IsFinite(timeSeconds)) { throw new ArgumentOutOfRangeException(nameof(timeSeconds)); }

        if (loop && duration > 0f)
        {
            timeSeconds %= duration;
            if (timeSeconds < 0f) { timeSeconds += duration; }
        }
        else
        {
            timeSeconds = Math.Clamp(timeSeconds, 0f, duration);
        }

        scene.Armature.SetAnimationFrame(clipIndex, timeSeconds, false);
    }

    public void ResetPose()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        scene.Armature.SetPoseTransforms();
    }

    public Matrix GetNodeLocalTransform(string nodeName) => ToXna(FindNode(nodeName).Instance.LocalMatrix);

    public void SetNodeLocalTransform(string nodeName, Matrix transform) =>
        FindNode(nodeName).Instance.LocalMatrix = new Numerics.Matrix4x4(
            transform.M11, transform.M12, transform.M13, transform.M14,
            transform.M21, transform.M22, transform.M23, transform.M24,
            transform.M31, transform.M32, transform.M33, transform.M34,
            transform.M41, transform.M42, transform.M43, transform.M44);

    /// <summary>从导出姿势绕节点自身的轴旋转，保留原始位置和缩放。</summary>
    public void SetNodeRotation(string nodeName, Vector3 axis, float radians)
    {
        var node = FindNode(nodeName);
        float axisLength = axis.Length();
        if (!float.IsFinite(axisLength) || axisLength <= 0f) { throw new ArgumentOutOfRangeException(nameof(axis)); }
        if (!float.IsFinite(radians)) { throw new ArgumentOutOfRangeException(nameof(radians)); }
        if (!Numerics.Matrix4x4.Decompose(node.RestMatrix, out var scale, out var rotation, out var translation))
        {
            throw new InvalidOperationException($"无法分解 GLB 节点 {nodeName} 的初始变换。");
        }

        var localAxis = new Numerics.Vector3(axis.X, axis.Y, axis.Z) / axisLength;
        node.Instance.LocalMatrix = Numerics.Matrix4x4.CreateScale(scale)
            * Numerics.Matrix4x4.CreateFromAxisAngle(localAxis, radians)
            * Numerics.Matrix4x4.CreateFromQuaternion(rotation)
            * Numerics.Matrix4x4.CreateTranslation(translation);
    }

    /// <summary>使用调用方设置的相机和图形状态，将当前姿势画到已绑定的目标。</summary>
    public void Draw(BasicEffect effect, Matrix? modelTransform = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var graphics = asset.Graphics;
        if (effect.GraphicsDevice != graphics)
        {
            throw new ArgumentException("BasicEffect 必须与模型使用同一个 GraphicsDevice。", nameof(effect));
        }

        foreach (var drawable in scene)
        {
            var transform = (RigidTransform)drawable.Transform;
            Matrix world = ToXna(transform.WorldMatrix);
            effect.World = modelTransform is Matrix placement ? world * placement : world;
            foreach (var part in asset.Meshes[drawable.Template.LogicalMeshIndex])
            {
                effect.LightingEnabled = part.HasNormals;
                effect.DiffuseColor = part.Color;
                effect.Texture = part.Texture;
                effect.TextureEnabled = part.Texture != null;
                graphics.SetVertexBuffer(part.Vertices);
                graphics.Indices = part.Indices;
                effect.CurrentTechnique.Passes[0].Apply();
                graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, part.TriangleCount);
            }
        }
    }

    /// <summary>将当前姿势绘制到透明纹理。请在原版 SpriteBatch 的 Begin 和 End 之外调用。</summary>
    public void RenderToTexture(RenderTarget2D target, BasicEffect effect, Matrix? view = null, Matrix? projection = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var graphics = asset.Graphics;
        if (target.GraphicsDevice != graphics || effect.GraphicsDevice != graphics)
        {
            throw new ArgumentException("纹理、BasicEffect 和模型必须使用同一个 GraphicsDevice。");
        }
        if (target.DepthStencilFormat == DepthFormat.None)
        {
            throw new ArgumentException("模型渲染目标需要深度缓冲。", nameof(target));
        }

        var oldTargets = graphics.GetRenderTargets();
        if (oldTargets.Any(binding => binding.RenderTarget == target))
        {
            throw new ArgumentException("模型渲染目标必须与当前绑定的目标不同。", nameof(target));
        }

        var oldViewport = graphics.Viewport;
        var oldScissor = graphics.ScissorRectangle;
        var oldBlend = graphics.BlendState;
        var oldDepth = graphics.DepthStencilState;
        var oldRasterizer = graphics.RasterizerState;
        var oldSampler = graphics.SamplerStates[0];
        var oldTexture = graphics.Textures[0];
        var oldIndices = graphics.Indices;

        try
        {
            // 上一帧的 SpriteBatch 可能仍把这张目标纹理绑定为输入。
            graphics.Textures[0] = null;
            graphics.SetRenderTarget(target);
            graphics.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.Transparent, 1f, 0);
            graphics.BlendState = BlendState.Opaque;
            graphics.DepthStencilState = DepthStencilState.Default;
            graphics.RasterizerState = RasterizerState.CullNone;
            graphics.SamplerStates[0] = SamplerState.LinearWrap;

            float radius = Radius;
            float size = radius * 2.5f;
            float aspect = (float)target.Width / target.Height;
            effect.View = view ?? Matrix.CreateLookAt(Center + Vector3.UnitZ * (radius * 4f), Center, Vector3.Up);
            effect.Projection = projection ?? Matrix.CreateOrthographic(
                size * Math.Max(1f, aspect), size * Math.Max(1f, 1f / aspect), radius * 0.01f, radius * 8f);
            Draw(effect);
        }
        finally
        {
            graphics.SetRenderTargets(oldTargets);
            graphics.Viewport = oldViewport;
            graphics.ScissorRectangle = oldScissor;
            graphics.BlendState = oldBlend;
            graphics.DepthStencilState = oldDepth;
            graphics.RasterizerState = oldRasterizer;
            graphics.SamplerStates[0] = oldSampler;
            graphics.Textures[0] = oldTexture;
            graphics.SetVertexBuffer(null);
            graphics.Indices = oldIndices;
        }
    }

    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        if (--asset.InstanceCount != 0) { return; }

        foreach (var resource in asset.Resources) { resource.Dispose(); }
    }

    private ModelNode FindNode(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!nodes.TryGetValue(name, out var matches))
        {
            throw new KeyNotFoundException($"GLB 默认场景中找不到 {name} 节点。");
        }
        if (matches.Length != 1)
        {
            throw new InvalidOperationException($"GLB 默认场景中有多个名为 {name} 的节点，请给要控制的节点指定唯一名称。");
        }

        return matches[0];
    }

    private int FindAnimation(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(name);
        int match = -1;
        for (int i = 0; i < AnimationNames.Count; i++)
        {
            if (!string.Equals(AnimationNames[i], name, StringComparison.Ordinal)) { continue; }
            if (match >= 0)
            {
                throw new InvalidOperationException($"GLB 中有多个名为 {name} 的动画，请使用动画索引。");
            }

            match = i;
        }

        return match >= 0 ? match : throw new KeyNotFoundException($"GLB 中找不到 {name} 动画。");
    }

    private static IEnumerable<Vector3> GetBoundsCorners(IEnumerable<Node> meshNodes, Dictionary<int, MeshPart[]> meshes)
    {
        foreach (var node in meshNodes)
        {
            var world = ToXna(node.WorldMatrix);
            foreach (var part in meshes[node.Mesh.LogicalIndex])
            {
                foreach (var corner in part.Bounds.GetCorners())
                {
                    yield return Vector3.Transform(corner, world);
                }
            }
        }
    }

    private static MeshPart UploadPrimitive(GraphicsDevice graphics, MeshPrimitive primitive,
        Dictionary<int, Texture2D> textures, List<IDisposable> resources)
    {
        var positions = primitive.GetVertexAccessor("POSITION").AsVector3Array();
        var normals = primitive.GetVertexAccessor("NORMAL")?.AsVector3Array();
        var channel = primitive.Material?.FindChannel("BaseColor");
        var image = channel?.Texture?.PrimaryImage;
        var texcoords = image == null ? null
            : primitive.GetVertexAccessor($"TEXCOORD_{channel!.Value.TextureCoordinate}")?.AsVector2Array();
        if (image != null && texcoords == null)
        {
            throw new InvalidDataException("带贴图的 GLB 网格缺少材质要求的 UV。");
        }

        var triangles = primitive.GetTriangleIndices().ToArray();
        if (triangles.Length == 0 || positions.Count == 0 || positions.Count > ushort.MaxValue + 1)
        {
            throw new InvalidDataException("GLB 网格需要三角面，且每个图元最多支持 65536 个顶点。");
        }

        var vertices = new VertexPositionNormalTexture[positions.Count];
        for (int i = 0; i < vertices.Length; i++)
        {
            var uv = texcoords?[i] ?? Numerics.Vector2.Zero;
            vertices[i] = new VertexPositionNormalTexture(ToXna(positions[i]),
                ToXna(normals?[i] ?? Numerics.Vector3.UnitZ), new Vector2(uv.X, uv.Y));
        }

        var indices = new ushort[triangles.Length * 3];
        for (int i = 0; i < triangles.Length; i++)
        {
            var (a, b, c) = triangles[i];
            indices[i * 3] = checked((ushort)a);
            indices[i * 3 + 1] = checked((ushort)b);
            indices[i * 3 + 2] = checked((ushort)c);
        }

        var vertexBuffer = new VertexBuffer(graphics, VertexPositionNormalTexture.VertexDeclaration,
            vertices.Length, BufferUsage.WriteOnly);
        resources.Add(vertexBuffer);
        vertexBuffer.SetData(vertices);

        var indexBuffer = new IndexBuffer(graphics, IndexElementSize.SixteenBits, indices.Length, BufferUsage.WriteOnly);
        resources.Add(indexBuffer);
        indexBuffer.SetData(indices);

        Texture2D? texture = null;
        if (image != null && !textures.TryGetValue(image.LogicalIndex, out texture))
        {
            using var stream = image.Content.Open();
            texture = Texture2D.FromStream(graphics, stream);
            resources.Add(texture);
            textures.Add(image.LogicalIndex, texture);
        }

        var color = channel?.Color ?? Numerics.Vector4.One;
        return new MeshPart(vertexBuffer, indexBuffer, triangles.Length,
            BoundingBox.CreateFromPoints(vertices.Select(vertex => vertex.Position)), normals != null,
            new Vector3(color.X, color.Y, color.Z), texture);
    }

    private static Vector3 ToXna(Numerics.Vector3 value) => new(value.X, value.Y, value.Z);

    private static Matrix ToXna(Numerics.Matrix4x4 value) => new(
        value.M11, value.M12, value.M13, value.M14,
        value.M21, value.M22, value.M23, value.M24,
        value.M31, value.M32, value.M33, value.M34,
        value.M41, value.M42, value.M43, value.M44);

    private sealed record ModelAsset(GraphicsDevice Graphics, SceneTemplate Template,
        Dictionary<int, MeshPart[]> Meshes, List<IDisposable> Resources, BoundingBox Bounds)
    {
        internal int InstanceCount { get; set; }
    }

    private readonly record struct ModelNode(NodeInstance Instance, Numerics.Matrix4x4 RestMatrix);

    private sealed record MeshPart(VertexBuffer Vertices, IndexBuffer Indices, int TriangleCount,
        BoundingBox Bounds, bool HasNormals, Vector3 Color, Texture2D? Texture);
}
