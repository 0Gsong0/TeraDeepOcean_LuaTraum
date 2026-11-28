using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;

namespace TeraDeepOcean;

[NetworkSerialize]
internal readonly record struct TLFirearmReloadRequest(ushort GunId, ushort IncomingId, int StorageSlot)
    : INetSerializableStruct;

[NetworkSerialize]
internal readonly record struct TLFirearmReloadState(
    ushort PlayerId, ushort GunId, ushort HandMagazineId, byte Phase) : INetSerializableStruct;

/// <summary>管理换匣的实际物品转移，并向客户端同步动作阶段。</summary>
internal static class TLFirearmReload
{
    internal enum Phase : byte
    {
        Stopped,
        ReachOld,
        StowOld,
        InsertNew,
        Inserted,
        ReachNew
    }

    /// <summary>只有权威端修改这些实际库存引用。</summary>
    private sealed record Job(
        Character Player, TLFirearmComponent Firearm, ItemInventory GunInventory,
        CharacterInventory PlayerInventory, Item? Old, Item? Incoming, int StorageSlot)
    {
        internal float Elapsed;
        internal Phase Stage = Old is null ? Phase.ReachNew : Phase.ReachOld;
        internal Item? HandMagazine => Stage switch
        {
            Phase.StowOld => Old,
            Phase.InsertNew => Incoming,
            _ => null
        };
    }

    internal readonly record struct Pose(
        TLFirearmComponent Firearm, Item? HandMagazine, Phase Stage, float Progress);

    private static readonly Dictionary<Character, Job> Jobs = new();
#if CLIENT
    private sealed record RemotePose(TLFirearmComponent Firearm, Item? Magazine, Phase Stage, double StartedAt);

    private static readonly Dictionary<Character, RemotePose> RemotePoses = new();
#endif

    private static bool RoundActive => GameMain.GameSession is { IsRunning: true, RoundEnding: false };

    internal static void Init(Harmony harmony)
    {
#if SERVER
        Plugin.Network.RegisterHandler<TLNetworkHeader, TLFirearmReloadRequest>(
            TLNetworkHeader.FirearmReloadRequest, OnRequest);
#elif CLIENT
        Plugin.Network.RegisterHandler<TLNetworkHeader, TLFirearmReloadState>(
            TLNetworkHeader.FirearmReloadState, OnState);
#endif

        // 原版 Holdable 仍驱动持枪手。仅替换左手的原版 IK 目标。
        harmony.Patch(AccessTools.DeclaredMethod(typeof(AnimController), nameof(AnimController.HandIK),
                [typeof(Limb), typeof(Vector2), typeof(float), typeof(float), typeof(float)]),
            prefix: new HarmonyMethod(typeof(TLFirearmReload), nameof(BeforeHandIK)));
        // 在原版应用持枪姿势时，把正在换匣的枪收近肩部。
        harmony.Patch(AccessTools.DeclaredMethod(typeof(AnimController), "DoHoldItem",
                [typeof(float), typeof(Item), typeof(Vector2[]), typeof(Vector2), typeof(bool),
                    typeof(float), typeof(float), typeof(bool), typeof(Vector2?)]),
            prefix: new HarmonyMethod(typeof(TLFirearmReload), nameof(BeforeHoldItem)));
    }

    internal static void Clear()
    {
        Jobs.Clear();
#if CLIENT
        RemotePoses.Clear();
#endif
    }

    private static float Duration(TLFirearmComponent firearm, Phase phase) => phase switch
    {
        Phase.ReachOld or Phase.ReachNew => firearm.ReloadReachSeconds,
        Phase.StowOld => firearm.ReloadStowSeconds,
        _ => firearm.ReloadInsertSeconds
    };

    private static bool IsHeld(Character player, Item gun) =>
        !gun.Removed && !gun.IsInRemoveQueue && gun.ParentInventory == player.Inventory &&
        player.Inventory is { } inventory &&
        inventory.GetItemInLimbSlot(InvSlotType.RightHand) == gun &&
        inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == gun;

    private static bool LostControl(Character player, Item gun) =>
        player.Removed || player.IsRagdolled || player.IsDead || player.IsIncapacitated ||
        gun.Removed || gun.IsInRemoveQueue || gun.GetRootInventoryOwner() != player ||
        player.AnimController.GetLimb(LimbType.LeftHand) is not { Removed: false, IsSevered: false } ||
        player.AnimController.GetLimb(LimbType.RightHand) is not { Removed: false, IsSevered: false };

    private static bool CanAnimate(Character player, Item gun) =>
        IsHeld(player, gun) && !LostControl(player, gun) && gun.body is { Removed: false } &&
        player.AnimController is HumanoidAnimController { Frozen: false } &&
        player.CanInteract && !player.IsHandcuffed && !player.IsClimbing && player.Stun <= 0f &&
        player.SelectedBy is null &&
        player.SelectedItem?.GetComponent<Controller>() is not { ControlCharacterPose: true } &&
        player.SelectedSecondaryItem?.GetComponent<Controller>() is not { ControlCharacterPose: true };

    private static bool CanStow(CharacterInventory inventory, int slot, Item magazine) =>
        slot >= 0 && slot < inventory.Capacity && inventory.SlotTypes[slot] == InvSlotType.Any &&
        inventory.IsSlotEmpty(slot) && inventory.CanBePutInSlot(magazine, slot);

    private static bool IsUsableMagazine(Item? item) =>
        item is { Removed: false, IsInRemoveQueue: false, IsStuckInHandSlot: false } &&
        item.GetComponent<TLMagazineComponent>() is { IsAmmoBusy: false };

    /// <summary>客户端预检和权威端开始使用同一套槽位与持枪检查。</summary>
    private static Job? Prepare(Character player, TLFirearmReloadRequest request)
    {
        if (!RoundActive || Jobs.ContainsKey(player) ||
            player.Inventory is not { } playerInventory ||
            Entity.FindEntityByID(request.GunId) is not Item gun ||
            gun.GetComponent<TLFirearmComponent>() is not { ReloadAnimationEnabled: true } firearm ||
            !CanAnimate(player, gun) || !player.CanInteractWith(gun) ||
            firearm.GetMagazineInventory() is not ItemInventory gunInventory ||
            !gunInventory.Container.AllowDragAndDrop)
        {
            return null;
        }

        Item? old = firearm.GetMagazine();
        Item? incoming = null;
        if (request.IncomingId != Entity.NullEntityID)
        {
            incoming = Entity.FindEntityByID(request.IncomingId) as Item;
            if (incoming is null || !IsUsableMagazine(incoming) || incoming.ParentInventory != playerInventory ||
                !player.CanInteractWith(incoming) ||
                !gunInventory.Container.CanBeContained(incoming, firearm.MagazineSlot) ||
                (old is null && !gunInventory.CanBePutInSlot(incoming, firearm.MagazineSlot)))
            {
                return null;
            }
        }
        else if (old is null || request.StorageSlot < 0)
        {
            return null;
        }

        int storageSlot = request.StorageSlot;
        if (old is not null)
        {
            if (!IsUsableMagazine(old) || !player.CanInteractWith(old)) { return null; }

            // 换下旧匣时，先预留一个普通格。显式拔匣则用玩家拖放选中的格子。
            if (incoming is not null)
            {
                storageSlot = -1;
                for (int i = 0; i < playerInventory.Capacity; i++)
                {
                    if (!CanStow(playerInventory, i, old)) { continue; }
                    storageSlot = i;
                    break;
                }
            }
            if (!CanStow(playerInventory, storageSlot, old)) { return null; }
        }

        return new Job(player, firearm, gunInventory, playerInventory, old, incoming, storageSlot);
    }

    private static bool TryStart(Character player, TLFirearmReloadRequest request)
    {
        if (GameMain.NetworkMember is { IsClient: true } || Prepare(player, request) is not { } job)
        {
            return false;
        }
        Jobs.Add(player, job);
        SendPhase(job, job.Stage);
        return true;
    }

#if SERVER
    private static void OnRequest(TLFirearmReloadRequest request, Client sender)
    {
        if (sender is { InGame: true, NeedsMidRoundSync: false, Character: { } player })
        {
            TryStart(player, request);
        }
    }
#elif CLIENT
    internal static bool Submit(Character player, TLFirearmReloadRequest request)
    {
        if (GameMain.Client is { connected: true })
        {
            if (RemotePoses.ContainsKey(player) || Prepare(player, request) is null) { return false; }
            Plugin.Network.Send(TLNetworkHeader.FirearmReloadRequest, request);
            return true;
        }
        return GameMain.NetworkMember is null && TryStart(player, request);
    }

    private static void OnState(TLFirearmReloadState state)
    {
        if (!RoundActive || Entity.FindEntityByID(state.PlayerId) is not Character player) { return; }
        Phase stage = (Phase)state.Phase;
        if (stage == Phase.Stopped)
        {
            if (RemotePoses.TryGetValue(player, out var old) && old.Firearm.Item.ID == state.GunId)
            {
                RemotePoses.Remove(player);
            }
            return;
        }
        if (stage is not (Phase.ReachOld or Phase.StowOld or Phase.InsertNew or Phase.Inserted or Phase.ReachNew) ||
            Entity.FindEntityByID(state.GunId) is not Item gun ||
            gun.GetComponent<TLFirearmComponent>() is not { ReloadAnimationEnabled: true } firearm)
        {
            return;
        }

        Item? magazine = state.HandMagazineId == Entity.NullEntityID
            ? null
            : Entity.FindEntityByID(state.HandMagazineId) as Item;
        RemotePoses[player] = new RemotePose(firearm, magazine, stage, Timing.TotalTime);
    }
#endif

    private static void SendPhase(Job job, Phase phase)
    {
#if SERVER
        if (GameMain.Server is not { } server) { return; }
        var state = new TLFirearmReloadState(job.Player.ID, job.Firearm.Item.ID,
            phase == Phase.Stopped ? Entity.NullEntityID : job.HandMagazine?.ID ?? Entity.NullEntityID,
            (byte)phase);
        foreach (Client client in server.ConnectedClients)
        {
            if (client.InGame && !client.NeedsMidRoundSync)
            {
                Plugin.Network.SendToClient(client, TLNetworkHeader.FirearmReloadState, state);
            }
        }
#endif
    }

    private static void Stop(Job job, Phase result = Phase.Stopped)
    {
        Jobs.Remove(job.Player);
        SendPhase(job, result);
    }

    private static void DropHandMagazine(Job job)
    {
        // 只掉落该阶段正在手中的实际弹匣。若已经被移走，由原版库存变动决定去向。
        if (job.Player.Removed ||
            job.HandMagazine is not { Removed: false, IsInRemoveQueue: false, IsStuckInHandSlot: false } magazine ||
            magazine.ParentInventory != job.PlayerInventory)
        {
            return;
        }

        magazine.Drop(job.Player);
        if (magazine.ParentInventory is null && magazine.Submarine == job.Player.Submarine &&
            job.Player.AnimController.GetLimb(LimbType.LeftHand) is { Removed: false, IsSevered: false } hand)
        {
            magazine.SetTransform(hand.SimPosition, job.Firearm.Item.body?.Rotation ?? 0f);
        }
    }

    internal static void Update(float deltaTime)
    {
        if (!RoundActive)
        {
            Clear();
            return;
        }
#if CLIENT
        if (GameMain.NetworkMember is { IsClient: true })
        {
            foreach (var (player, pose) in RemotePoses)
            {
                if (player.Removed || pose.Firearm.Item.Removed ||
                    (pose.Stage == Phase.Inserted && pose.Firearm.GetMagazine() == pose.Magazine) ||
                    Timing.TotalTime - pose.StartedAt > Duration(pose.Firearm, pose.Stage) + 1.5f)
                {
                    RemotePoses.Remove(player);
                }
            }
            return;
        }
#endif

        foreach (Job job in Jobs.Values)
        {
            Item gun = job.Firearm.Item;
            if (LostControl(job.Player, gun))
            {
                Stop(job);
                DropHandMagazine(job);
                continue;
            }

            // 武器仍属于角色但已经收起，视为正常切枪。手上的弹匣留在自己的格子里。
            if (!CanAnimate(job.Player, gun) || job.Player.Inventory != job.PlayerInventory ||
                (job.Incoming is { } incoming && (!IsUsableMagazine(incoming) || incoming.ParentInventory != job.PlayerInventory)) ||
                (job.Stage == Phase.StowOld && job.Old?.ParentInventory != job.PlayerInventory) ||
                job.Firearm.GetMagazine() != (job.Stage == Phase.ReachOld ? job.Old : null))
            {
                Stop(job);
                continue;
            }

            job.Elapsed += deltaTime;
            if (job.Elapsed < Duration(job.Firearm, job.Stage)) { continue; }
            Advance(job);
        }
    }

    private static void Advance(Job job)
    {
        if (job.Stage == Phase.ReachNew)
        {
            // 空枪装填时，先让空手到达取匣位置，再显示手里的弹匣。
            job.Stage = Phase.InsertNew;
        }
        else if (job.Stage == Phase.ReachOld)
        {
            // 手到达匣口后实际拔出，原版 OnRemoved 在这次转移中触发。
            if (job.Old is not { } old || !IsUsableMagazine(old) ||
                !CanStow(job.PlayerInventory, job.StorageSlot, old) ||
                !job.PlayerInventory.TryPutItem(old, job.StorageSlot, allowSwapping: false, allowCombine: false, user: job.Player))
            {
                Stop(job);
                return;
            }
            job.Stage = Phase.StowOld;
        }
        else if (job.Stage == Phase.StowOld && job.Incoming is not null)
        {
            job.Stage = Phase.InsertNew;
        }
        else
        {
            // 插到底时才提交真实库存变动，由原版 OnInserted 播放到位声。
            bool inserted = job.Stage == Phase.InsertNew && job.Incoming is { } incoming &&
                job.GunInventory.TryPutItem(incoming, job.Firearm.MagazineSlot,
                    allowSwapping: false, allowCombine: false, user: job.Player);
            Stop(job, inserted ? Phase.Inserted : Phase.Stopped);
            return;
        }

        job.Elapsed = 0f;
        SendPhase(job, job.Stage);
    }

    internal static bool IsBusy(Character player, Item gun)
    {
        if (Jobs.TryGetValue(player, out Job? job)) { return job.Firearm.Item == gun; }
#if CLIENT
        return RemotePoses.TryGetValue(player, out var remote) &&
            remote.Stage != Phase.Inserted && remote.Firearm.Item == gun && CanAnimate(player, gun);
#else
        return false;
#endif
    }

    internal static Pose? GetPose(Character player)
    {
        if (!RoundActive) { return null; }
        if (Jobs.TryGetValue(player, out Job? job) && CanAnimate(player, job.Firearm.Item))
        {
            return new Pose(job.Firearm, job.HandMagazine, job.Stage,
                Math.Clamp(job.Elapsed / Duration(job.Firearm, job.Stage), 0f, 1f));
        }
#if CLIENT
        if (RemotePoses.TryGetValue(player, out var remote) && CanAnimate(player, remote.Firearm.Item))
        {
            // 阶段消息可能早于原版库存同步。弹匣入槽前，贴图留在插入终点。
            if (remote.Stage == Phase.Inserted)
            {
                return remote.Magazine is { } magazine && magazine.ParentInventory == player.Inventory &&
                    remote.Firearm.GetMagazine() != magazine
                    ? new Pose(remote.Firearm, magazine, Phase.InsertNew, 1f)
                    : null;
            }
            float elapsed = (float)(Timing.TotalTime - remote.StartedAt);
            return new Pose(remote.Firearm, remote.Magazine, remote.Stage,
                Math.Clamp(elapsed / Duration(remote.Firearm, remote.Stage), 0f, 1f));
        }
#endif
        return null;
    }

    /// <summary>计算相对枪体中心的偏移，供手部 IK 和贴图共同使用。</summary>
    internal static Vector2 GetMagazineOffset(Pose pose, float direction, float angle)
    {
        TLFirearmComponent firearm = pose.Firearm;
        Vector2 seat = RotateOffset(firearm.ReloadSeat, direction, angle);
        Vector2 carry = ResolvePathPoint(firearm, firearm.ReloadCarry, seat, direction, angle);
        Vector2 align = ResolvePathPoint(firearm, firearm.ReloadAlign, seat, direction, angle);

        if (pose.Stage == Phase.StowOld)
        {
            return SamplePath(seat, align, carry, pose.Progress, 0.42f);
        }

        // 拿到新匣后在最低点稍作停留，再抬手插入。
        float holdUntil = firearm.ReloadVerticalPath ? Math.Min(0.14f / firearm.ReloadInsertSeconds, 0.25f) : 0f;
        float progress = Math.Clamp((pose.Progress - holdUntil) / (1f - holdUntil), 0f, 1f);
        return SamplePath(carry, align, seat, progress, 0.58f);
    }

    private static Vector2 ResolvePathPoint(
        TLFirearmComponent firearm, Vector2 point, Vector2 seat, float direction, float angle) =>
        firearm.ReloadVerticalPath
            ? seat + new Vector2(point.X * direction, point.Y)
            : RotateOffset(point, direction, angle);

    // turnAt 是经过中间点时的阶段进度。
    private static Vector2 SamplePath(Vector2 start, Vector2 middle, Vector2 end, float progress, float turnAt) =>
        progress < turnAt
            ? Vector2.SmoothStep(start, middle, progress / turnAt)
            : Vector2.SmoothStep(middle, end, (progress - turnAt) / (1f - turnAt));

    internal static Vector2 RotateOffset(Vector2 offset, float direction, float angle)
    {
        offset.X *= direction;
        return Vector2.Transform(offset, Matrix.CreateRotationZ(angle));
    }

    // __3 是肩部相对持枪位置，__4 是瞄准姿势开关，__5 是持枪角度。
    private static void BeforeHoldItem(AnimController __instance, Item __1, ref Vector2 __3, ref bool __4, ref float __5)
    {
        if (GetPose(__instance.Character) is not { } pose || pose.Firearm.Item != __1 ||
            pose.Firearm.ReloadHoldPosition is not { } position)
        {
            return;
        }

        __3 = ConvertUnits.ToSimUnits(position);
        __4 = false;
        __5 = pose.Firearm.ReloadHoldAngle;
    }

    private static void BeforeHandIK(
        AnimController __instance, Limb __0, ref Vector2 __1, ref float __2, ref float __3)
    {
        if (__0.type != LimbType.LeftHand || GetPose(__instance.Character) is not { } pose ||
            pose.Firearm.Item.body is not { } body)
        {
            return;
        }

        TLFirearmComponent firearm = pose.Firearm;
        Vector2 rest = RotateOffset(firearm.ReloadRest, body.Dir, body.Rotation);
        Vector2 seat = RotateOffset(firearm.ReloadSeat, body.Dir, body.Rotation);
        Vector2 grip = RotateOffset(firearm.ReloadGrip, body.Dir, body.Rotation);
        Vector2 offset = pose.Stage switch
        {
            Phase.ReachOld => Vector2.SmoothStep(rest, seat + grip, pose.Progress),
            Phase.ReachNew => Vector2.SmoothStep(rest,
                ResolvePathPoint(firearm, firearm.ReloadCarry, seat, body.Dir, body.Rotation) + grip, pose.Progress),
            _ => GetMagazineOffset(pose, body.Dir, body.Rotation) + grip
        };
        __1 = body.SimPosition + ConvertUnits.ToSimUnits(offset);
        // 与压弹 IK 的力度一致，加快操作手跟随长行程目标。
        __2 = Math.Max(__2, 3f);
        __3 = Math.Max(__3, 10f);
    }
}
