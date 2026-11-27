using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System;
using System.Runtime.CompilerServices;

namespace TeraDeepOcean;

/// <summary>一发压弹或退弹动作的权威进度，随弹匣已有状态事件发送。</summary>
/// <param name="LoaderId">装填者的实体 ID。</param>
/// <param name="LeftHand">空手是否为左手，另一只手负责持匣。</param>
/// <param name="RecoverFirst">这一循环是否先从上一发的压下位置收回。</param>
/// <param name="Duration">这一发的完整装填耗时，单位为秒。</param>
/// <param name="TimeLeft">服务器发送快照时，这一发距离完成的剩余时间。</param>
internal readonly record struct TLMagazineLoadingPose(
    ushort LoaderId, bool LeftHand, bool RecoverFirst, float Duration, float TimeLeft);

/// <summary>在原版普通摆臂之前，为操作弹匣时的空手施加 IK。</summary>
internal static class TLMagazineLoadingIk
{
    // 最后一发完成后，空手从压下位置收回的时间。
    private const double ReturnDuration = 0.18;

    /// <summary>记住上一帧的动作位置，以便任务结束后平滑收手。</summary>
    private sealed class HandPose
    {
        // 当前动作对应的弹匣和空手槽位。
        internal Item Magazine = null!;
        internal InvSlotType HandSlot;
        // 上一帧相对弹匣中心的目标位置，单位为缩放前的像素。
        internal Vector2 LastOffset;
        // null 表示正在压弹，有值时表示已经进入收手阶段。
        internal double? ReturnStartedAt;
        internal Vector2 ReturnFrom;
    }

    // 控制器被角色释放后，其姿势记录可一起回收。
    private static readonly ConditionalWeakTable<HumanoidAnimController, HandPose> Poses = new();

    /// <summary>单机、客户端和服务器共用原版动画入口。</summary>
    internal static void Init(Harmony harmony)
    {
        // 此处设置 Disabled 后，原版本帧的普通摆臂会跳过这只手。
        // 原版 UpdateAnim 末尾会清除此标记，下帧重新决定是否接管。
        foreach (string method in new[] { "UpdateStanding", "UpdateSwimming" })
        {
            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(HumanoidAnimController), method, Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(TLMagazineLoadingIk), nameof(ApplyHandPose)));
        }
    }

    /// <summary>回合结束及插件卸载时释放姿势记录。</summary>
    internal static void Clear() => Poses.Clear();

    /// <summary>取得正在手持的弹匣，按装填进度驱动空闲手。</summary>
    private static void ApplyHandPose(HumanoidAnimController __instance)
    {
        Character player = __instance.Character;
        // 锁手、昏迷、攀爬和控制台专用姿势优先，停止接管空手。
        if (__instance.Frozen || player.Removed || player.IsDead || player.IsIncapacitated ||
            player.Stun > 0f || !player.CanInteract || player.IsHandcuffed || player.IsRagdolled ||
            player.IsClimbing || player.SelectedBy is not null ||
            player.SelectedItem?.GetComponent<Controller>() is { ControlCharacterPose: true } ||
            player.SelectedSecondaryItem?.GetComponent<Controller>() is { ControlCharacterPose: true } ||
            player.Inventory is not { } inventory)
        {
            Poses.Remove(__instance);
            return;
        }

        // 装填要求另一只手为空，因此同一时刻只会命中一个手持弹匣。
        TLMagazineComponent? magazine = inventory.GetItemInLimbSlot(InvSlotType.RightHand)
            ?.GetComponent<TLMagazineComponent>() ?? inventory.GetItemInLimbSlot(InvSlotType.LeftHand)
            ?.GetComponent<TLMagazineComponent>();
        if (magazine is null || magazine.Item.Removed || magazine.Item.IsInRemoveQueue ||
            !magazine.Item.CanBeUnheld || !player.CanInteractWith(magazine.Item))
        {
            Poses.Remove(__instance);
            return;
        }

        TLMagazineLoadingPose? snapshot = magazine.GetLoadingPose();
        Poses.TryGetValue(__instance, out HandPose? pose);
        if (snapshot is { } active && active.LoaderId == player.ID)
        {
            pose ??= Poses.GetValue(__instance, static _ => new HandPose());
            pose.Magazine = magazine.Item;
            pose.HandSlot = active.LeftHand ? InvSlotType.LeftHand : InvSlotType.RightHand;
            pose.ReturnStartedAt = null;
            float progress = Math.Clamp(1f - active.TimeLeft / active.Duration, 0f, 1f);
            pose.LastOffset = SampleCycle(magazine, progress, active.RecoverFirst);
        }
        else
        {
            // 最后一发结束后收手。弹匣已更换时直接释放原来的动作。
            if (pose is null) { return; }
            if (pose.Magazine != magazine.Item)
            {
                Poses.Remove(__instance);
                return;
            }
            if (!pose.ReturnStartedAt.HasValue)
            {
                pose.ReturnStartedAt = Timing.TotalTime;
                pose.ReturnFrom = pose.LastOffset;
            }
            float progress = (float)((Timing.TotalTime - pose.ReturnStartedAt.Value) / ReturnDuration);
            if (progress >= 1f || progress < 0f)
            {
                Poses.Remove(__instance);
                return;
            }
            pose.LastOffset = Vector2.SmoothStep(pose.ReturnFrom, magazine.LoadingHandReady, progress);
        }

        // 每帧确认空手仍为空，避免 IK 移动另一件物品或改变双手持握。
        InvSlotType holdingSlot = pose.HandSlot == InvSlotType.LeftHand
            ? InvSlotType.RightHand : InvSlotType.LeftHand;
        LimbType handType = pose.HandSlot == InvSlotType.LeftHand ? LimbType.LeftHand : LimbType.RightHand;
        if (inventory.GetItemInLimbSlot(holdingSlot) != magazine.Item ||
            inventory.GetItemInLimbSlot(pose.HandSlot) is not null ||
            magazine.Item.body is not { } body ||
            __instance.GetLimb(handType) is not { Removed: false, IsSevered: false, body: not null } hand ||
            hand.Disabled)
        {
            Poses.Remove(__instance);
            return;
        }

        // IK 使用当前物理空间的模拟坐标。局部偏移跟随弹匣缩放、翻转和旋转。
        Vector2 offset = pose.LastOffset * magazine.Item.Scale;
        offset.X *= body.Dir;
        if (magazine.Item.FlippedY) { offset.Y = -offset.Y; }
        Vector2 target = body.SimPosition + Vector2.Transform(
            ConvertUnits.ToSimUnits(offset), Matrix.CreateRotationZ(body.Rotation));
        if (!MathUtils.IsValid(target)) { return; }

        hand.Disabled = true;
        __instance.HandIK(hand, target, magazine.LoadingArmTorque, magazine.LoadingHandTorque);
    }

    /// <summary>循环末尾完成下压，下一循环先收手，保证连续压弹时目标位置连贯。</summary>
    private static Vector2 SampleCycle(TLMagazineComponent magazine, float progress, bool recoverFirst)
    {
        const float approachEndsAt = 0.72f;
        const float recoveryEndsAt = 0.22f;
        if (recoverFirst && progress < recoveryEndsAt)
        {
            return Vector2.SmoothStep(magazine.LoadingHandPressed, magazine.LoadingHandReady,
                progress / recoveryEndsAt);
        }
        if (progress < approachEndsAt)
        {
            float approachStartsAt = recoverFirst ? recoveryEndsAt : 0f;
            return Vector2.SmoothStep(magazine.LoadingHandReady, magazine.LoadingHandTarget,
                (progress - approachStartsAt) / (approachEndsAt - approachStartsAt));
        }
        return Vector2.SmoothStep(magazine.LoadingHandTarget, magazine.LoadingHandPressed,
            (progress - approachEndsAt) / (1f - approachEndsAt));
    }
}

public sealed partial class TLMagazineComponent
{
    // 与原版人类站立、游泳时的持物 IK 力度一致，帮助空手克服重力到达匣口。
    private const float DefaultLoadingArmTorque = 3f;
    private const float DefaultLoadingHandTorque = 10f;

    // XML 中的局部动作位置，单位均为缩放前的像素。
    internal Vector2 LoadingHandReady { get; private set; }
    internal Vector2 LoadingHandTarget { get; private set; }
    internal Vector2 LoadingHandPressed { get; private set; }
    // 原版 HandIK 的上臂、前臂及手掌转向力度倍率。
    internal float LoadingArmTorque { get; private set; }
    internal float LoadingHandTorque { get; private set; }

    /// <summary>各弹匣可以按自身图片尺寸和匣口位置调整动作。</summary>
    private void ReadLoadingIkSettings(ContentXElement element)
    {
        LoadingHandReady = element.GetAttributeVector2("loadinghandready", new Vector2(-110f, 200f));
        LoadingHandTarget = element.GetAttributeVector2("loadinghandtarget", new Vector2(0f, 155f));
        LoadingHandPressed = element.GetAttributeVector2("loadinghandpressed", new Vector2(0f, 100f));
        float armTorque = element.GetAttributeFloat("loadingarmtorque", DefaultLoadingArmTorque);
        float handTorque = element.GetAttributeFloat("loadinghandtorque", DefaultLoadingHandTorque);
        // 力度接受非负有限值，错误配置回退到默认力度。
        LoadingArmTorque = float.IsFinite(armTorque) && armTorque >= 0f ? armTorque : DefaultLoadingArmTorque;
        LoadingHandTorque = float.IsFinite(handTorque) && handTorque >= 0f ? handTorque : DefaultLoadingHandTorque;
    }

#if CLIENT
    // 客户端只持有动作快照，实际扣弹继续由原有装填任务执行。
    private TLMagazineLoadingPose? syncedLoadingPose;
    private double loadingPoseReceivedAt;
#endif

    /// <summary>权威端读取实际任务，联机客户端从最近快照推算这一发的进度。</summary>
    internal TLMagazineLoadingPose? GetLoadingPose()
    {
#if CLIENT
        if (GameMain.NetworkMember is { IsClient: true })
        {
            if (syncedLoadingPose is not { } pose) { return null; }
            float elapsed = (float)(Timing.TotalTime - loadingPoseReceivedAt);
            // 长时间没有新快照时释放动作，避免断线或回合切换后持续占用空手。
            if (elapsed < 0f || elapsed > pose.TimeLeft + 1f) { return null; }
            return pose with { TimeLeft = Math.Max(0f, pose.TimeLeft - elapsed) };
        }
#endif
        return TLMagazineHandLoading.GetLoadingPose(this) ?? TLMagazineUnloading.GetLoadingPose(this);
    }

#if SERVER
    /// <summary>将当前装填者、空手和进度附加到已有弹匣状态事件。</summary>
    private void WriteLoadingPose(IWriteMessage msg)
    {
        TLMagazineLoadingPose? snapshot = GetLoadingPose();
        msg.WriteBoolean(snapshot.HasValue);
        if (snapshot is not { } pose) { return; }
        msg.WriteUInt16(pose.LoaderId);
        msg.WriteBoolean(pose.LeftHand);
        msg.WriteBoolean(pose.RecoverFirst);
        msg.WriteSingle(pose.Duration);
        msg.WriteSingle(pose.TimeLeft);
    }
#elif CLIENT
    /// <summary>接收开始、逐发进度或停止快照，中途加入时也按当前状态恢复动作。</summary>
    private void ReadLoadingPose(IReadMessage msg)
    {
        syncedLoadingPose = null;
        if (!msg.ReadBoolean()) { return; }
        ushort loaderId = msg.ReadUInt16();
        bool leftHand = msg.ReadBoolean();
        bool recoverFirst = msg.ReadBoolean();
        float duration = msg.ReadSingle();
        float timeLeft = msg.ReadSingle();
        if (!float.IsFinite(duration) || duration <= 0f || !float.IsFinite(timeLeft)) { return; }

        syncedLoadingPose = new TLMagazineLoadingPose(
            loaderId, leftHand, recoverFirst, duration, Math.Clamp(timeLeft, 0f, duration));
        loadingPoseReceivedAt = Timing.TotalTime;
    }
#endif
}
