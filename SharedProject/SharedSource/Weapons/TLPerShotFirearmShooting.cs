using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Globalization;
using System.Runtime.CompilerServices;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace TeraDeepOcean;

/// <summary>单次扣扳机时的物品身份及瞄准方向。实际弹种由服务端读取。</summary>
/// <param name="Sequence">同一连接内递增的射击序号。</param>
/// <param name="ShooterId">扣扳机时控制的角色 ID。</param>
/// <param name="GunId">扣扳机时手持的枪械 ID。</param>
/// <param name="MagazineId">扣扳机时安装的弹匣 ID。</param>
/// <param name="AimRadians">从瞄准起点指向光标的角度，单位为弧度。</param>
[NetworkSerialize]
internal readonly record struct TLFirearmShotRequest(
    uint Sequence, ushort ShooterId, ushort GunId, ushort MagazineId, float AimRadians)
    : INetSerializableStruct;

/// <summary>专服发给射手的逐发结果。</summary>
/// <param name="Sequence">对应的射击序号。</param>
/// <param name="Outcome">发射结果或拒绝原因。</param>
/// <param name="AmmoType">实际发射的散弹类型。</param>
/// <param name="VictimId">首个命中的角色 ID，0 表示未命中角色。</param>
/// <param name="VitalityLost">该角色在这发射击中损失的活力。</param>
[NetworkSerialize]
internal readonly record struct TLFirearmShotReply(
    uint Sequence, byte Outcome, Identifier AmmoType, ushort VictimId, float VitalityLost)
    : INetSerializableStruct;

/// <summary>为使用 PerShotSync 发射路径的手持枪械提供逐发确认。</summary>
/// <remarks>
/// 客户端预检开火输入并提交请求。服务端校验射手、装备、冷却和弹匣，按序号去重，
/// 根据匣顶弹种扣弹并调用原版弹丸逻辑结算。射手接收逐发回执，各客户端使用原版弹丸事件回放曳光和枪口效果。
/// 选用 Native 路径的枪械由原版 RangedWeapon.Use 处理。
/// </remarks>
internal static class TLPerShotFirearmShooting
{
    // 原版物品生成事件同步实例标签。相同预制体的原版弹丸实例不受影响。
    private static readonly Identifier ServerProjectileTag = "tl_server_fired_projectile".ToIdentifier();

    // 原版弹丸的发射事件只带射手 ID。用实例标签一并同步实际发射枪械的 ID。
    private const string ShotWeaponTagPrefix = "tl_firearm_gun_";

    // Fired 表示确实发射，是否命中角色由 VictimId 区分。
    private enum Outcome : byte
    {
        Fired,
        Unavailable,
        BadAim,
        Cooldown,
        Empty,
        InvalidProjectile,
        Stale,
        Error
    }

    private sealed class ShotObservation(Item projectile)
    {
        // 当前原版伤害调用的弹丸来源，以及首个命中角色的结算结果。
        internal Item Projectile { get; } = projectile;
        internal ushort VictimId;
        internal float VitalityLost;

#if SERVER
        // 每条射线的权威起止点。远处地形也会截断射线。
        internal List<TLFirearmTracerSegment> TracerRays { get; } = [];
#endif
    }

    // 仅在当前游戏线程同步执行该发 hitscan 时设置。
    private static ShotObservation? activeShot;

#if SERVER
    private sealed class ConnectionShots
    {
        // 最新已处理序号及其回执。较旧序号只能收到过期结果。
        internal uint LastSequence;
        internal TLFirearmShotReply LastReply;
    }

    // 各连接独立维护去重状态。断开并释放连接后记录可回收。
    private static readonly ConditionalWeakTable<Client, ConnectionShots> Received = new();
#elif CLIENT
    // 本地选中其他枪械或更换弹匣时，序号继续递增。
    private static uint nextSequence;

    // 最近一次射击的序号、射手和枪械，用于恢复本地冷却并限定回执的显示对象。
    private static (uint Sequence, Character Shooter, TLFirearmComponent Gun)? lastLocalShot;

    /// <summary>一条短暂显示在原版准星上方的权威射击反馈。</summary>
    /// <param name="Shooter">发起这次射击的本地角色。</param>
    /// <param name="Gun">发起这次射击的枪械，切换武器后隐藏反馈。</param>
    /// <param name="Text">命中结果或服务器拒绝原因。</param>
    /// <param name="Color">命中、未命中和拒绝结果对应的文字颜色。</param>
    /// <param name="HideAt">文字消失的游戏时间。</param>
    private sealed record ShotFeedback(Character Shooter, Item Gun, string Text, Color Color, double HideAt);

    // 每次有效回执替换上一条反馈，绘制时按 HideAt 清理。
    private static ShotFeedback? shotFeedback;

    // 当前是否在回放服务端已经结算的弹丸实例。
    private static int replicaDepth;
#endif

    /// <summary>安装逐发枪的开火拦截、原版伤害观察及该端的消息入口。</summary>
    internal static void Init(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(RangedWeapon), nameof(RangedWeapon.Use),
                [typeof(float), typeof(Character)]),
            prefix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(BeforeWeaponUse)));

        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.DamageLimb)),
            prefix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(BeforeDamageLimb)),
            postfix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(AfterDamageLimb)));

#if SERVER
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.DoHitscan), [typeof(Vector2)]),
            prefix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(CaptureRayStart)),
            postfix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(RecordTracerRay)));

        Plugin.Network.RegisterHandler<TLNetworkHeader, TLFirearmShotRequest>(
            TLNetworkHeader.FirearmShotRequest, OnServerRequest);
#elif CLIENT
        TLFirearmTracer.Init(harmony);

        // 紧跟原版准星绘制，使用同一批屏幕坐标绘制回执文字。
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(RangedWeapon), nameof(RangedWeapon.DrawHUD),
                [typeof(SpriteBatch), typeof(Character)]),
            postfix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(DrawShotFeedback)));

        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Character), nameof(Character.Control),
                [typeof(float), typeof(Camera)]),
            prefix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(BeforeCharacterControl)));

        // 同时覆盖弹丸发射和该实例的原版命中效果事件。
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Item), nameof(Item.ClientEventRead),
                [typeof(IReadMessage), typeof(float)]),
            prefix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(BeforeProjectileReplay)),
            finalizer: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(AfterProjectileReplay)));

        // 原版解析发射事件后会调用 Launch，联机时射手和旁观者共用这一入口。
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch),
                [typeof(Character), typeof(Vector2), typeof(float), typeof(float), typeof(float)]),
            postfix: new HarmonyMethod(typeof(TLPerShotFirearmShooting), nameof(PlayReplicatedShotEffects)));

        Plugin.Network.RegisterHandler<TLNetworkHeader, TLFirearmShotReply>(
            TLNetworkHeader.FirearmShotReply, OnShotReply);
#endif
    }

    /// <summary>逐发枪由插件接管发射，避免再通过原版 Use 发射或触发其 OnUse。</summary>
    private static bool BeforeWeaponUse(RangedWeapon __instance, ref bool __result)
    {
        if (__instance.Item.GetComponent<TLFirearmComponent>() is not { FiringPath: TLFirearmFiringPath.PerShotSync })
        {
            return true;
        }

        __result = false;
        return false;
    }

#if SERVER
    /// <summary>在原版射线移动弹丸前，保存该条射线的世界坐标起点。</summary>
    private static void CaptureRayStart(Projectile __instance, out Vector2? __state)
    {
        __state = activeShot?.Projectile == __instance.Item ? __instance.Item.WorldPosition : null;
    }

    /// <summary>记录原版最终结算的射线。命中到停止条件时，由原版实际撞点截断。</summary>
    private static void RecordTracerRay(Projectile __instance, Vector2 __0, Vector2? __state)
    {
        if (__state is not { } start || activeShot is not { } shot) { return; }

        // 原版将 HitScanMaxRange 限制在 50000 游戏单位以内。__0 是本次射线的单位方向。
        float range = Math.Min(__instance.HitScanMaxRange, 50_000f);
        Vector2 end = __instance.MaxTargetsToHitReached(__instance.hits)
            ? __instance.Item.WorldPosition
            : start + __0 * range;
        if (range <= 0f || !MathUtils.IsValid(start) || !MathUtils.IsValid(end) || start == end) { return; }

        shot.TracerRays.Add(new TLFirearmTracerSegment(start, end));
    }

    /// <summary>使用实际连接获取射手并执行每个新序号，重复最近的请求则返回原结果。</summary>
    private static void OnServerRequest(TLFirearmShotRequest request, Client sender)
    {
        ConnectionShots history = Received.GetValue(sender, static _ => new ConnectionShots());
        TLFirearmShotReply reply;
        if (request.Sequence == 0 || request.Sequence < history.LastSequence)
        {
            reply = Rejected(request, Outcome.Stale);
        }
        else if (request.Sequence == history.LastSequence)
        {
            reply = history.LastReply;
        }
        else
        {
            // 发射前登记序号，避免意外异常后的同一请求重放。
            history.LastSequence = request.Sequence;
            history.LastReply = Rejected(request, Outcome.Error);
            reply = sender is { InGame: true, NeedsMidRoundSync: false, Character: { } player }
                ? ProcessShot(player, request)
                : Rejected(request, Outcome.Unavailable);
            history.LastReply = reply;
        }

        Plugin.Network.SendToClient(sender, TLNetworkHeader.FirearmShotReply, reply);
    }
#elif CLIENT
    /// <summary>只读取本地玩家的射击键按下沿，并在联机发包前过滤明显无效的点击。</summary>
    private static void BeforeCharacterControl(Character __instance)
    {
        Character player = __instance;
        if (player != Character.Controlled || Screen.Selected != GameMain.GameScreen ||
            GUI.PauseMenuOpen || Character.IsMouseOnUI || !player.CanInteract ||
            !player.IsKeyHit(InputType.Shoot))
        {
            return;
        }

        // HeldItems 按右手、左手枚举，双手持握同一物品只枚举一次。
        TLFirearmComponent? firearm = player.HeldItems
            .Select(item => item.GetComponent<TLFirearmComponent>())
            .FirstOrDefault(component => component is { FiringPath: TLFirearmFiringPath.PerShotSync });
        if (firearm is null) { return; }

        Item gun = firearm.Item;
        if (gun.RequireAimToUse && (!player.CanAim || !player.IsKeyDown(InputType.Aim))) { return; }

        // 光标与瞄准起点使用同一潜艇坐标系。服务器自行取得枪口位置。
        Vector2 aim = player.CursorPosition - player.AnimController.AimSourcePos;
        if (!MathUtils.IsValid(aim) || aim.LengthSquared() < 1f) { return; }

        float angle = MathF.Atan2(aim.Y, aim.X);
        Item? magazineItem = firearm.GetMagazine();
        if (GameMain.Client is { connected: true })
        {
            // 未同步完的弹匣仍交给服务器核对。明确空匣和本地冷却可直接过滤。
            if (GetUsableWeapon(player, gun) is not { } weapon ||
                magazineItem is not { Removed: false, IsInRemoveQueue: false } ||
                magazineItem.GetComponent<TLMagazineComponent>() is not { IsKnownEmpty: false } ||
                Timing.TotalTime < firearm.NextLocalShotTime)
            {
                return;
            }

            // 只有通过预检才占用序号并开始估算本地冷却。
            var request = new TLFirearmShotRequest(
                ++nextSequence, player.ID, gun.ID, magazineItem.ID, angle);
            firearm.NextLocalShotTime = Timing.TotalTime + weapon.Reload;
            lastLocalShot = (request.Sequence, player, firearm);
            Plugin.Network.Send(TLNetworkHeader.FirearmShotRequest, request);
        }
        else if (GameMain.NetworkMember is null)
        {
            // 单机直接走权威校验，保留空匣等调试反馈。
            ushort magazineId = magazineItem?.ID ?? Entity.NullEntityID;
            var request = new TLFirearmShotRequest(++nextSequence, player.ID, gun.ID, magazineId, angle);
            lastLocalShot = (request.Sequence, player, firearm);
            TLFirearmShotReply reply = ProcessShot(player, request);
            if ((Outcome)reply.Outcome == Outcome.Fired) { PlayShotEffects(gun, player); }
            OnShotReply(reply);
        }
    }

    /// <summary>进入带标记的原版物品事件时记录回放，供伤害入口识别。</summary>
    private static void BeforeProjectileReplay(Item __instance, out int __state)
    {
        // 保存旧深度，原版事件嵌套或抛异常时也能恢复。
        __state = replicaDepth;
        if (__instance.HasTag(ServerProjectileTag)) { replicaDepth++; }
    }

    /// <summary>恢复进入物品事件前的回放深度。</summary>
    private static void AfterProjectileReplay(int __state) => replicaDepth = __state;

    /// <summary>客户端回放发射后，按服务端同步的枪械 ID 播放表现。</summary>
    private static void PlayReplicatedShotEffects(Projectile __instance)
    {
        Item projectileItem = __instance.Item;
        if (replicaDepth == 0 || GameMain.Client is not { MidRoundSyncing: false } ||
            !projectileItem.HasTag(ServerProjectileTag))
        {
            return;
        }

        // 和枪口表现使用同一次原版发射回放。弹道坐标已经随该弹丸的生成事件到达。
        TLFirearmTracer.Play(__instance);

        foreach (Identifier tag in projectileItem.GetTags())
        {
            if (!tag.Value.StartsWith(ShotWeaponTagPrefix, StringComparison.Ordinal) ||
                !ushort.TryParse(tag.Value.AsSpan(ShotWeaponTagPrefix.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out ushort gunId))
            {
                continue;
            }

            if (Entity.FindEntityByID(gunId) is Item gun) { PlayShotEffects(gun, __instance.User); }
            return;
        }
    }

    /// <summary>仅播放 RangedWeapon 直接配置的单发枪声和枪口粒子。</summary>
    private static void PlayShotEffects(Item gun, Character? shooter)
    {
        if (gun.Removed || gun.body is null ||
            gun.GetComponent<TLFirearmComponent>() is not { FiringPath: TLFirearmFiringPath.PerShotSync } ||
            gun.GetComponent<RangedWeapon>() is not { } weapon)
        {
            return;
        }

        // 两个原版表现入口都可以独立于 Use 调用，不会触发状态效果或再次发射。
        weapon.PlaySound(ActionType.OnUse, shooter);
        weapon.LaunchProjSpecific();
    }

    /// <summary>对最近一枪的发射前拒绝撤销本地估算，再显示回执。</summary>
    private static void OnShotReply(TLFirearmShotReply reply)
    {
        // 在清理请求记录前保存显示内容，避免旧回执覆盖后来一枪的结果。
        ShowReply(reply);

        if (lastLocalShot is { } sent && sent.Sequence == reply.Sequence)
        {
            lastLocalShot = null;
            if ((Outcome)reply.Outcome is Outcome.Unavailable or Outcome.BadAim
                or Outcome.Empty or Outcome.InvalidProjectile)
            {
                sent.Gun.NextLocalShotTime = 0;
            }
        }
    }

    /// <summary>把最近一次射击的权威回执保存为准星文字。</summary>
    private static void ShowReply(TLFirearmShotReply reply)
    {
        if (lastLocalShot is not { } sent || sent.Sequence != reply.Sequence ||
            sent.Shooter != Character.Controlled)
        {
            return;
        }

        string description = (Outcome)reply.Outcome switch
        {
            Outcome.Fired when reply.VictimId != Entity.NullEntityID => "命中",
            Outcome.Fired => "未命中",
            Outcome.Unavailable => "当前无法开火",
            Outcome.BadAim => "瞄准角度无效",
            Outcome.Cooldown => "武器冷却中",
            Outcome.Empty => "弹匣已空",
            Outcome.InvalidProjectile => "弹丸配置无效",
            Outcome.Stale => "射击请求已过期",
            _ => "射击结算异常"
        };

        // 命中仍沿用服务端的角色命中记录。墙体等场景碰撞显示为未命中。
        Color color = (Outcome)reply.Outcome != Outcome.Fired ? Color.OrangeRed
            : reply.VictimId != Entity.NullEntityID ? Color.LimeGreen : Color.LightGray;
        shotFeedback = new ShotFeedback(sent.Shooter, sent.Gun.Item, description, color, Timing.TotalTime + 0.75);
    }

    /// <summary>在原版准星上方居中绘制反馈，收枪或切换角色时隐藏。</summary>
    private static void DrawShotFeedback(RangedWeapon __instance, SpriteBatch spriteBatch, Character character)
    {
        if (shotFeedback is not { } feedback) { return; }
        if (Timing.TotalTime >= feedback.HideAt || feedback.Gun.Removed || feedback.Shooter.Removed ||
            GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            shotFeedback = null;
            return;
        }

        // 和原版准星使用相同的瞄准、手持及界面条件。
        if (__instance.Item != feedback.Gun || character != feedback.Shooter ||
            character != Character.Controlled || !character.IsKeyDown(InputType.Aim) || !character.CanAim ||
            !character.HeldItems.Contains(feedback.Gun) || !GUI.HideCursor ||
            GameMain.Instance.Paused || character.AnimController.IsHoldingToRope ||
            character.ViewTarget is Item { Prefab.FocusOnSelected: true })
        {
            return;
        }

        // 枪口方向准星暂时隐藏时，跟随原版仍在显示的光标指针。
        Vector2 crosshairPosition;
        if (__instance.crosshairSprite is not null && __instance.crossHairPosDirtyTimer <= 0f)
        {
            crosshairPosition = __instance.crosshairPos;
        }
        else if (__instance.crosshairPointerSprite is not null)
        {
            crosshairPosition = __instance.crosshairPointerPos;
        }
        else
        {
            return;
        }

        // 使用界面字体和缩放。屏幕边缘处把整段文字保持在可见区域内。
        Vector2 textSize = GUIStyle.SmallFont.MeasureString(feedback.Text);
        Vector2 position = crosshairPosition - new Vector2(textSize.X * 0.5f, textSize.Y + 28f * GUI.Scale);
        position.X = MathHelper.Clamp(position.X, 0f, Math.Max(0f, GameMain.GraphicsWidth - textSize.X));
        position.Y = MathHelper.Clamp(position.Y, 0f, Math.Max(0f, GameMain.GraphicsHeight - textSize.Y));
        GUIStyle.SmallFont.DrawString(spriteBatch, feedback.Text, position + Vector2.One, Color.Black);
        GUIStyle.SmallFont.DrawString(spriteBatch, feedback.Text, position, feedback.Color);
    }
#endif

    /// <summary>检查枪械和角色的基本可用性，联机预检和权威端共用。</summary>
    private static RangedWeapon? GetUsableWeapon(Character player, Item gun)
    {
        if (TLFirearmReload.IsBusy(player, gun) ||
            !player.CanInteract || player.IsRagdolled || gun.Removed || gun.IsInRemoveQueue ||
            gun.Condition <= 0f || gun.body is null || gun.Submarine != player.Submarine ||
            !player.CanInteractWith(gun) || (gun.RequireAimToUse && !player.CanAim))
        {
            return null;
        }

        // 这版支持无蓄力的手持武器。
        return gun.GetComponent<RangedWeapon>() is { MaxChargeTime: 0f } weapon ? weapon : null;
    }

    /// <summary>在客户端回放时阻止本地角色伤害，在权威端记录本发扣血前的活力。</summary>
    private static bool BeforeDamageLimb(
        Character __instance, ref AttackResult __result, out float? __state)
    {
        // null 表示这次伤害与当前逐发结算无关。
        __state = null;
#if CLIENT
        if (replicaDepth > 0 && GameMain.NetworkMember is { IsClient: true })
        {
            __result = new AttackResult();
            return false;
        }
#endif
        if (activeShot is { } shot && __instance.LastDamageSource == shot.Projectile)
        {
            __state = __instance.CharacterHealth.VitalityDisregardingDeath;
        }

        return true;
    }

    /// <summary>读取原版结算后的实际活力变化，供首个命中角色的回执使用。</summary>
    private static void AfterDamageLimb(Character __instance, float? __state)
    {
        if (__state is not { } before || activeShot is not { } shot) { return; }
        if (shot.VictimId == Entity.NullEntityID) { shot.VictimId = __instance.ID; }

        if (shot.VictimId == __instance.ID)
        {
            shot.VitalityLost += Math.Max(0f, before - __instance.CharacterHealth.VitalityDisregardingDeath);
        }
    }

    /// <summary>构造明确的拒绝回执，拒绝时弹种和命中数据为空。</summary>
    private static TLFirearmShotReply Rejected(TLFirearmShotRequest request, Outcome reason) =>
        new(request.Sequence, (byte)reason, Identifier.Empty, Entity.NullEntityID, 0f);

    /// <summary>执行一次权威结算，并提供可供诊断的异常回执。</summary>
    private static TLFirearmShotReply ProcessShot(Character player, TLFirearmShotRequest request)
    {
        try
        {
            return TryFire(player, request);
        }
        catch (Exception error)
        {
            Plugin.DebugConsole.NewMessage($"逐发武器 #{request.Sequence} 结算异常：{error}", Color.Red);
            return Rejected(request, Outcome.Error);
        }
    }

    /// <summary>按实际装备、当前弹匣和服务端冷却校验，并在同一次更新中发射。</summary>
    private static TLFirearmShotReply TryFire(Character player, TLFirearmShotRequest request)
    {
        // 射手、枪和弹匣必须仍匹配请求。服务端重新检查客户端预检过的条件。
        if (GameMain.NetworkMember is { IsClient: true } ||
            GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
            Entity.Spawner is not { Removed: false } spawner ||
            player.ID != request.ShooterId ||
            Entity.FindEntityByID(request.GunId) is not Item gun ||
            !player.HeldItems.Contains(gun) ||
            gun.GetComponent<TLFirearmComponent>() is not { FiringPath: TLFirearmFiringPath.PerShotSync } firearm ||
            GetUsableWeapon(player, gun) is not { } weapon ||
            firearm.GetMagazine() is not { Removed: false, IsInRemoveQueue: false } magazineItem ||
            magazineItem.ID != request.MagazineId ||
            magazineItem.GetComponent<TLMagazineComponent>() is not { } magazine)
        {
            return Rejected(request, Outcome.Unavailable);
        }

        if (!float.IsFinite(request.AimRadians) || MathF.Abs(request.AimRadians) > MathF.PI)
        {
            return Rejected(request, Outcome.BadAim);
        }

        if (Timing.TotalTime < firearm.NextShotTime) { return Rejected(request, Outcome.Cooldown); }

        // 弹匣保存散弹 ID。实际弹丸由该散弹预制体的 projectile 属性指定。
        Identifier ammoType = magazine.TopAmmoType;
        if (ammoType.IsEmpty) { return Rejected(request, Outcome.Empty); }
        if (TLAmmoStackComponent.FindProjectilePrefab(ammoType) is not { } prefab)
        {
            return Rejected(request, Outcome.InvalidProjectile);
        }

        // 原版从权威端的肩部和枪口发射，避免客户端自行指定射线起点。
        Vector2 shoulder = player.AnimController.AimSourceSimPos;
        Vector2 muzzle = gun.body.SimPosition + weapon.TransformedBarrelPos;
        var ignoredBodies = new List<Body> { gun.body.FarseerBody, player.AnimController.Collider.FarseerBody };
        foreach (Limb limb in player.AnimController.Limbs)
        {
            if (limb.IsSevered || limb.body is not { } limbBody) { continue; }
            ignoredBodies.Add(limbBody.FarseerBody);
#if SERVER
            if (limb.LagCompensatedBody is { } lagBody) { ignoredBodies.Add(lagBody.FarseerBody); }
#endif
        }

        // 只创建本次要发射的弹丸。尚未发布生成事件时直接清理失败的物品。
        var projectileItem = new Item(prefab, player.Position, player.Submarine);
        bool published = false;
        bool consumed = false;
        try
        {
            if (projectileItem.body is null ||
                projectileItem.GetComponent<Projectile>() is not { Hitscan: true } projectile)
            {
                return Rejected(request, Outcome.InvalidProjectile);
            }

            // 应用原版武器散布。角度或预制体无效时保留匣顶。
            float rotation = request.AimRadians + weapon.GetSpread(player) * projectile.GetSpreadFromPool();
            if (!float.IsFinite(rotation)) { return Rejected(request, Outcome.BadAim); }

            // 预检完成后立即扣取匣顶，再进行同步的原版发射。
            consumed = magazine.TryPopRound(out _, synchronize: false);
            if (!consumed) { return Rejected(request, Outcome.Empty); }

            firearm.NextShotTime = Timing.TotalTime + weapon.Reload;
            projectile.Launcher = gun;
            projectileItem.AddTag(ServerProjectileTag);
            // request 已经包含完整方向，弹丸自身保持默认朝向。
            projectileItem.body.Dir = 1f;

            var observation = new ShotObservation(projectileItem);
#if SERVER
            projectileItem.AddTag((ShotWeaponTagPrefix + gun.ID.ToString(CultureInfo.InvariantCulture)).ToIdentifier());
            // 生成事件排在原版伤害、发射和移除所产生的事件之前。
            spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(projectileItem));
            published = true;
#endif

            // 只在原版射击调用内记录伤害和打空的射线。
            ShotObservation? previous = activeShot;
            activeShot = observation;
            try
            {
                projectile.Shoot(player, shoulder, muzzle, rotation, ignoredBodies,
                    createNetworkEvent: true, damageMultiplier: weapon.WeaponDamageModifier);
            }
            finally { activeShot = previous; }

#if SERVER
            TLFirearmTracer.Store(projectileItem, observation.TracerRays);
#endif

            return new TLFirearmShotReply(request.Sequence, (byte)Outcome.Fired,
                ammoType, observation.VictimId, observation.VitalityLost);
        }
        catch
        {
            // 原版有可能已经写入伤害。保留扣弹和请求序号，禁止重放半途完成的一枪。
            if (published || consumed) { spawner.AddItemToRemoveQueue(projectileItem); }
            throw;
        }
        finally
        {
            if (!published && !consumed && !projectileItem.Removed) { projectileItem.Remove(); }

            // 每次扣弹后同步剩余发数和当前匣顶。
            if (consumed) { magazine.SyncAmmoState(); }
        }
    }
}
