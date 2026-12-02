using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;

namespace TeraDeepOcean;

/// <summary>通过原版开火表现驱动枪机，并在枪机后移到位时生成弹壳粒子。</summary>
internal static class TLFirearmBoltAnimation
{
    private const float RearTime = 0.042f;
    private const float RearHoldTime = 0.020f;
    private const float ReturnTime = 0.048f;

    private sealed class Cycle
    {
        //elapsed 是这轮动画已经经过的秒数。
        internal float Elapsed;
        internal int PendingCasings = 1;
    }

    // 仅保留还没走完动作的枪，每把枪的进度相互独立。
    private static readonly Dictionary<Item, Cycle> Cycles = new();

    internal static void Init(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(RangedWeapon), nameof(RangedWeapon.LaunchProjSpecific), Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(TLFirearmBoltAnimation), nameof(AfterLaunch)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(GameSession), nameof(GameSession.Update), [typeof(float)]),
            postfix: new HarmonyMethod(typeof(TLFirearmBoltAnimation), nameof(AfterSessionUpdate)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Item), nameof(Item.DrawDecorativeSprites),
                [typeof(SpriteBatch), typeof(Vector2), typeof(bool), typeof(bool), typeof(float),
                    typeof(float), typeof(Color?), typeof(float?)]),
            postfix: new HarmonyMethod(typeof(TLFirearmBoltAnimation), nameof(AfterDrawItemLayers)));
    }

    internal static void Clear() => Cycles.Clear();

    private static void AfterLaunch(RangedWeapon __instance)
    {
        Item gun = __instance.Item;
        if (gun.Removed || gun.IsInRemoveQueue || gun.body is null ||
            GameMain.Client is { MidRoundSyncing: true } ||
            gun.GetComponent<TLFirearmComponent>() is not { BoltAnimation: not null } firearm ||
            (firearm.FiringPath == TLFirearmFiringPath.Native && __instance.LastProjectile is null))
        {
            return;
        }

        if (Cycles.TryGetValue(gun, out Cycle? cycle))
        {
            // 发射表现若在同一帧连续到达，保留待抛的弹壳，不让后来的枪声吞掉它。
            if (cycle.PendingCasings == 0) { cycle.Elapsed = 0f; }
            cycle.PendingCasings++;
        }
        else
        {
            Cycles.Add(gun, new Cycle());
        }
    }

    private static void AfterSessionUpdate(GameSession __instance, float __0)
    {
        if (Cycles.Count == 0 || GameMain.GameSession != __instance) { return; }
        if (!__instance.IsRunning || __instance.RoundEnding)
        {
            Clear();
            return;
        }

        foreach (var (gun, cycle) in Cycles)
        {
            if (gun.Removed || gun.IsInRemoveQueue || gun.body is null)
            {
                Cycles.Remove(gun);
                continue;
            }

            cycle.Elapsed += __0;
            if (cycle.PendingCasings > 0 && cycle.Elapsed >= RearTime)
            {
                // 跨过终点时先停在最大后移位置。即使更新跨过该时刻，也只抛一次每发的弹壳。
                cycle.Elapsed = RearTime;
                EmitCasings(gun, cycle.PendingCasings);
                cycle.PendingCasings = 0;
            }
            else if (cycle.Elapsed >= RearTime + RearHoldTime + ReturnTime)
            {
                Cycles.Remove(gun);
            }
        }
    }

    private static void EmitCasings(Item gun, int count)
    {
        if (gun.body is not { } body ||
            gun.GetComponent<TLFirearmComponent>()?.BoltAnimation?.CaseEjectPosition is not { } localPosition ||
            GameMain.ParticleManager is not { } particles)
        {
            return;
        }

        // 以枪机前位所在的枪身坐标为基准，弹壳起点不加上枪机的后移量。
        localPosition.X *= body.Dir;
        Matrix rotation = Matrix.CreateRotationZ(body.Rotation);
        Vector2 worldPosition = gun.WorldPosition + Vector2.Transform(localPosition * gun.Scale, rotation);
        for (int i = 0; i < count; i++)
        {
            Vector2 localVelocity = new(-Rand.Range(35f, 80f) * body.Dir, Rand.Range(115f, 165f));
            particles.CreateParticle("casingfirearm", worldPosition, Vector2.Transform(localVelocity, rotation),
                rotation: -body.Rotation, hullGuess: gun.CurrentHull);
        }
    }
    /// <summary>在原版枪身底图之上绘制枪机和遮挡层。</summary>
    /// <param name="__instance">正在绘制的物品。</param>
    /// <param name="__0">原版当前使用的 SpriteBatch。</param>
    /// <param name="__1">枪身原点的绘制坐标，Y 轴向上。</param>
    /// <param name="__2">枪身是否水平翻转。</param>
    /// <param name="__3">枪身是否垂直翻转。</param>
    /// <param name="__4">原版传来的旋转角度，单位为弧度。</param>
    /// <param name="__5">原版已经算好的枪身绘制深度，包括持枪时的调整。</param>
    /// <param name="__6">原版绘制时提供的可选覆盖颜色。</param>
    /// <param name="__7">原版高亮绘制时提供的可选模糊距离。</param>
    private static void AfterDrawItemLayers(
        Item __instance, SpriteBatch __0, Vector2 __1, bool __2, bool __3,
        float __4, float __5, Color? __6, float? __7)
    {
        // settings 是当前物品从 BoltAnimation 节点读出的配置。
        if (__instance.GetComponent<TLFirearmComponent>()?.BoltAnimation is not { } settings)
        {
            return;
        }
        // 动态枪身的物理体若未参与绘制，就也跳过这两层。
        if (__instance.body is { BodyType: not BodyType.Static, Enabled: false }) { return; }
        // rotation 在动态枪身上采用与底图一致的插值绘制角度。
        float rotation = __instance.body is { BodyType: not BodyType.Static } body ? body.DrawRotation : __4;
        // travel 是当前帧的后移量。静止时返回 0，仍会画出前位的枪机。
        float travel = GetTravel(__instance, settings.Travel);
        // color 沿用原版的覆盖颜色或枪身颜色。
        Color color = __6 ?? __instance.GetSpriteColor();
        // boltDepth 和 coverDepth 逐层往前移一点，沿用原版较小深度在前的顺序。
        float boltDepth = Math.Clamp(__5 - 0.0000002f, 0f, 1f);
        float coverDepth = Math.Clamp(__5 - 0.0000004f, 0f, 1f);
        DrawLayer(__0, settings.MovingLayer, __1, __instance.Scale, __2, __3, rotation, color, boltDepth, travel, __7);
        // cover 是固定遮挡层，传入的后移量为 0。
        if (settings.CoverLayer is { } cover)
        {
            DrawLayer(__0, cover, __1, __instance.Scale,__2, __3, rotation, color, coverDepth, 0f, __7);
        }
        // 恢复原版高亮绘制使用的模糊参数，避免影响随后绘制的其他物品。
        if (__7 is float blurDistance)
        {
            GameMain.LightManager.SolidColorEffect.Parameters["blurDistance"].SetValue(blurDistance);
        }
    }
    /// <summary>按现有的后移、停留和复位时间，计算本帧的枪机位移。</summary>
    /// <param name="gun">用来查找当前动画进度的枪械。</param>
    /// <param name="maxTravel">XML 配置的最大后移距离，单位为原始贴图像素。</param>
    private static float GetTravel(Item gun, float maxTravel)
    {
        // cycle 是这把枪尚未结束的动画记录。
        if (!Cycles.TryGetValue(gun, out Cycle? cycle)) { return 0f; }
        // elapsed 是这轮动画已经经过的秒数。
        float elapsed = cycle.Elapsed;
        if (elapsed < RearTime)
        {
            return MathHelper.SmoothStep(0f, maxTravel, elapsed / RearTime);
        }
        // returnProgress 是复位进度，在后位停留期间保持为 0。
        float returnProgress = Math.Clamp((elapsed - RearTime - RearHoldTime) / ReturnTime, 0f, 1f);
        return MathHelper.SmoothStep(maxTravel, 0f, returnProgress);
    }
    /// <summary>把单个贴图图层从枪身局部坐标变换到画面上。</summary>
    /// <param name="batch">当前绘制枪身的 SpriteBatch。</param>
    /// <param name="layer">要画的贴图及其固定锚点偏移。</param>
    /// <param name="gunPosition">枪身原点的绘制坐标，Y 轴向上。</param>
    /// <param name="scale">枪械当前的贴图缩放。</param>
    /// <param name="flipX">是否水平翻转。</param>
    /// <param name="flipY">是否垂直翻转。</param>
    /// <param name="rotation">枪身的绘制旋转角度。</param>
    /// <param name="color">图层颜色。</param>
    /// <param name="depth">图层在当前画布中的绘制深度。</param>
    /// <param name="travel">本帧向枪尾移动的原始贴图像素数。</param>
    /// <param name="highlightBlur">原版可选的高亮模糊距离。</param>
    private static void DrawLayer(
        SpriteBatch batch, TLFirearmBoltSettings.Layer layer, Vector2 gunPosition,
        float scale, bool flipX, bool flipY, float rotation, Color color,
        float depth, float travel, float? highlightBlur)
    {
        // sprite 是当前要画的那张图。先完成延迟加载，再读取裁切尺寸和原点。
        Sprite sprite = layer.Sprite;
        sprite.EnsureLazyLoaded();
        // origin 是当前裁切区域内的贴图锚点，单位为像素。
        Vector2 origin = sprite.Origin;
        // offset 先取 XML 的固定位置，再减去枪机后移量。
        Vector2 offset = layer.Position - new Vector2(travel, 0f);
        // effects 保存交给 SpriteBatch 的镜像方向。
        SpriteEffects effects = SpriteEffects.None;
        if (flipX)
        {
            offset.X = -offset.X;
            origin.X = sprite.SourceRect.Width - origin.X;
            effects |= SpriteEffects.FlipHorizontally;
        }
        if (flipY)
        {
            offset.Y = -offset.Y;
            origin.Y = sprite.SourceRect.Height - origin.Y;
            effects |= SpriteEffects.FlipVertically;
        }
        // worldPosition 是缩放并跟随枪身旋转后的图层锚点。
        Vector2 worldPosition = gunPosition + Vector2.Transform(offset * scale, Matrix.CreateRotationZ(rotation));
        // blurDistance 只在原版当前正在绘制高亮时有值。
        if (highlightBlur is float blurDistance)
        {
            GameMain.LightManager.SetHighlightBlurDistance(sprite, blurDistance);
        }
        // 游戏世界 Y 向上，SpriteBatch 的 Y 向下，因此这里翻转 Y 和旋转方向。
        sprite.Draw(batch, new Vector2(worldPosition.X, -worldPosition.Y), color,origin, -rotation, scale, effects, depth);
    }
}
