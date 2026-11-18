using Barotrauma;
using Microsoft.Xna.Framework;
using System.Globalization;
#if CLIENT
using Barotrauma.Items.Components;
using Barotrauma.Particles;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace TeraDeepOcean;

/// <summary>专服实际结算的射线起点和终点，使用世界坐标。</summary>
internal readonly record struct TLFirearmTracerSegment(Vector2 Start, Vector2 End);

/// <summary>跟随原版弹丸事件回放权威弹道，并沿用弹丸配置的曳光素材。</summary>
internal static class TLFirearmTracer
{
    // 原版生成事件会同步实例标签。用十六进制保留四个浮点数的原始位，避免分隔符和语言设置影响数据。
    private const string RayTagPrefix = "tl_ray_";
    private const int FloatHexLength = 8;

#if SERVER
    /// <summary>在原版生成事件序列化前，把本次实际结算的弹道写到短生命周期的弹丸实例。</summary>
    internal static void Store(Item projectile, List<TLFirearmTracerSegment> rays)
    {
        foreach (TLFirearmTracerSegment ray in rays)
        {
            string tag = string.Create(CultureInfo.InvariantCulture,
                $"{RayTagPrefix}{BitConverter.SingleToUInt32Bits(ray.Start.X):x8}{BitConverter.SingleToUInt32Bits(ray.Start.Y):x8}{BitConverter.SingleToUInt32Bits(ray.End.X):x8}{BitConverter.SingleToUInt32Bits(ray.End.Y):x8}");
            projectile.AddTag(tag.ToIdentifier());
        }
    }
#elif CLIENT
    /// <summary>直接用原版曳光粒子的贴图、大小和颜色绘制这一条射线。</summary>
    private sealed class VisibleTracer(
        TLFirearmTracerSegment segment, Sprite sprite, Vector4 tint, Color startColor,
        Color endColor, float thicknessScale, float duration)
    {
        internal TLFirearmTracerSegment Segment { get; } = segment;
        internal Sprite Sprite { get; } = sprite;
        internal Vector4 Tint { get; } = tint;
        internal Color StartColor { get; } = startColor;
        internal Color EndColor { get; } = endColor;
        internal float ThicknessScale { get; } = thicknessScale;
        internal float Duration { get; } = duration;
        internal double? FirstDrawTime;
    }

    // 弹道只属于接收它的回合。表现由客户端在后续绘制时按寿命清理。
    private static readonly List<VisibleTracer> VisibleTracers = [];
    private static GameSession? tracerSession;

    /// <summary>连接原版弹丸曳光和世界粒子绘制阶段。</summary>
    internal static void Init(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.LaunchProjSpecific),
                [typeof(Vector2), typeof(Vector2)]),
            prefix: new HarmonyMethod(typeof(TLFirearmTracer), nameof(BeforeNativeTracer)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(ParticleManager), nameof(ParticleManager.Draw),
                [typeof(SpriteBatch), typeof(bool), typeof(bool?), typeof(ParticleBlendState), typeof(bool?)]),
            postfix: new HarmonyMethod(typeof(TLFirearmTracer), nameof(DrawWorldTracers)));
    }

    /// <summary>只在可替换全部发射粒子时跳过原版曳光，保留服从原版的非曳光粒子。</summary>
    private static bool BeforeNativeTracer(Projectile __instance) =>
        __instance.particleEmitters.Any(emitter => !emitter.Prefab.Properties.UseTracerPoints) ||
        !__instance.Item.GetTags().Any(tag => TryReadRay(tag, out _));

    /// <summary>从实际回放的弹丸读取权威弹道及原版已加载的曳光发射器。</summary>
    internal static void Play(Projectile projectile)
    {
        if (GameMain.GameSession is not { } session || projectile.particleEmitters.Count == 0) { return; }

        if (tracerSession != session)
        {
            VisibleTracers.Clear();
            tracerSession = session;
        }

        foreach (Identifier tag in projectile.Item.GetTags())
        {
            if (!TryReadRay(tag, out TLFirearmTracerSegment ray)) { continue; }

            foreach (ParticleEmitter emitter in projectile.particleEmitters)
            {
                ParticleEmitterProperties properties = emitter.Prefab.Properties;
                if (!properties.UseTracerPoints || properties.ParticleAmount <= 0 ||
                    emitter.Prefab.ParticlePrefab is not { } particle || particle.Sprites.FirstOrDefault() is not { } sprite)
                {
                    continue;
                }

                float thicknessScale = (particle.StartSizeMin.Y + particle.StartSizeMax.Y) * 0.5f * properties.ScaleMultiplier.Y;
                float duration = particle.LifeTime * properties.LifeTimeMultiplier;
                if (!float.IsFinite(thicknessScale) || thicknessScale <= 0f || !float.IsFinite(duration) || duration <= 0f)
                {
                    continue;
                }

                VisibleTracers.Add(new VisibleTracer(ray, sprite, properties.ColorMultiplier.ToVector4(), particle.StartColor,
                    particle.EndColor, thicknessScale, duration));
            }
        }
    }

    /// <summary>只接受格式完整、有限且具有可绘制长度的弹道坐标。</summary>
    private static bool TryReadRay(Identifier tag, out TLFirearmTracerSegment ray)
    {
        ray = default;
        if (!tag.Value.StartsWith(RayTagPrefix, StringComparison.Ordinal) ||
            tag.Value.Length != RayTagPrefix.Length + 4 * FloatHexLength)
        {
            return false;
        }

        ReadOnlySpan<char> encoded = tag.Value.AsSpan(RayTagPrefix.Length);
        Span<float> coordinates = stackalloc float[4];
        for (int i = 0; i < coordinates.Length; i++)
        {
            if (!uint.TryParse(encoded.Slice(i * FloatHexLength, FloatHexLength),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint bits))
            {
                return false;
            }
            coordinates[i] = BitConverter.UInt32BitsToSingle(bits);
            if (!float.IsFinite(coordinates[i])) { return false; }
        }

        ray = new TLFirearmTracerSegment(new Vector2(coordinates[0], coordinates[1]),
            new Vector2(coordinates[2], coordinates[3]));
        return ray.Start != ray.End;
    }

    /// <summary>在原版前景加色粒子阶段绘制，沿用场景坐标、光照和视线遮挡。</summary>
    private static void DrawWorldTracers(
        SpriteBatch spriteBatch, bool inWater, bool? inSub, ParticleBlendState blendState, bool? background)
    {
        // 这一阶段在水和空气合成之后调用一次，且视线遮挡尚未绘制。
        if (VisibleTracers.Count == 0 || Screen.Selected != GameMain.GameScreen ||
            !inWater || inSub != true || blendState != ParticleBlendState.Additive || background != false)
        {
            return;
        }

        if (GameMain.GameSession != tracerSession || GameMain.Client is not { MidRoundSyncing: false })
        {
            VisibleTracers.Clear();
            tracerSession = null;
            return;
        }

        double now = Timing.TotalTime;
        for (int i = VisibleTracers.Count - 1; i >= 0; i--)
        {
            VisibleTracer tracer = VisibleTracers[i];
            // 从首次绘制开始计时，避免掉帧时还未显示就过期。
            double firstDrawTime = tracer.FirstDrawTime ??= now;
            float progress = (float)(now - firstDrawTime) / tracer.Duration;
            if (progress >= 1f)
            {
                VisibleTracers.RemoveAt(i);
                continue;
            }

            Vector2 start = new(tracer.Segment.Start.X, -tracer.Segment.Start.Y);
            Vector2 end = new(tracer.Segment.End.X, -tracer.Segment.End.Y);
            Vector2 direction = end - start;
            float rotation = MathF.Atan2(direction.Y, direction.X);
            Color color = new(Color.Lerp(tracer.StartColor, tracer.EndColor, progress).ToVector4() * tracer.Tint);
            Rectangle source = tracer.Sprite.SourceRect;
            var origin = new Vector2(0, source.Height * 0.5f);
            var scale = new Vector2(direction.Length() / source.Width, tracer.ThicknessScale);
            spriteBatch.Draw(tracer.Sprite.Texture, start, source, color, rotation, origin, scale,
                SpriteEffects.None, 0f);
        }

        if (VisibleTracers.Count == 0) { tracerSession = null; }
    }
#endif
}
