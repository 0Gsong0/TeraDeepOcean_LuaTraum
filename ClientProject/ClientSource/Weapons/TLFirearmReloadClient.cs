using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;

namespace TeraDeepOcean;

/// <summary>接管测试枪的原版弹匣拖放，并把弹匣贴图画在操作手上。</summary>
internal static class TLFirearmReloadClient
{
    internal static void Init(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Inventory), nameof(Inventory.UpdateDragging)),
            prefix: new HarmonyMethod(typeof(TLFirearmReloadClient), nameof(BeforeUpdateDragging)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), nameof(Character.Draw),
                [typeof(SpriteBatch), typeof(Camera)]),
            postfix: new HarmonyMethod(typeof(TLFirearmReloadClient), nameof(AfterCharacterDraw)));
    }

    private static void BeforeUpdateDragging()
    {
        if (Screen.Selected != GameMain.GameScreen || GUI.PauseMenuOpen ||
            !PlayerInput.PrimaryMouseButtonClicked() ||
            Character.Controlled is not { Inventory: { } inventory } player ||
            Inventory.DraggingItems.Count != 1 ||
            Inventory.SelectedSlot is not { } target ||
            target.Slot.Disabled || !target.Slot.MouseOn() || !Inventory.IsMouseOnInventory)
        {
            return;
        }

        Item dragged = Inventory.DraggingItems[0];
        if (dragged.GetComponent<TLMagazineComponent>() is null) { return; }

        // 接受拖到已装备枪械的图标或其指定的弹匣槽。
        Item? gun = target.ParentInventory is ItemInventory targetInventory
            ? targetInventory.Container.Item
            : target.ParentInventory == inventory ? inventory.GetItemAt(target.SlotIndex) : null;
        TLFirearmReloadRequest request;
        if (dragged.ParentInventory == inventory && gun is not null &&
            gun.GetComponent<TLFirearmComponent>() is { Reload: { Enabled: true } } targetFirearm &&
            IsEquipped(inventory, gun) &&
            (target.ParentInventory == inventory ||
             (targetFirearm.GetMagazineInventory() == target.ParentInventory && targetFirearm.MagazineSlot == target.SlotIndex)))
        {
            request = new TLFirearmReloadRequest(gun.ID, dragged.ID, -1);
        }
        else if (dragged.ParentInventory is ItemInventory sourceInventory &&
                 target.ParentInventory == inventory &&
                 target.SlotIndex >= 0 && target.SlotIndex < inventory.Capacity &&
                 inventory.SlotTypes[target.SlotIndex] == InvSlotType.Any &&
                 sourceInventory.Container.Item.GetComponent<TLFirearmComponent>() is { Reload: { Enabled: true } } sourceFirearm &&
                 IsEquipped(inventory, sourceFirearm.Item) && sourceFirearm.GetMagazine() == dragged)
        {
            request = new TLFirearmReloadRequest(sourceFirearm.Item.ID, Entity.NullEntityID, target.SlotIndex);
        }
        else
        {
            return;
        }

        // 结束原版拖放，把实际物品转移留给动作的拔出点或插入点。
        Inventory.DraggingItems.Clear();
        Inventory.DraggingSlot = null;
        Inventory.doubleClickedItems.Clear();
        if (TLFirearmReload.Submit(player, request))
        {
            player.ClearInputs();
        }
        else
        {
            GUI.AddMessage("无法换匣。请确认弹匣可用，并为旧弹匣留一个空的普通物品格。", Color.Orange);
        }
    }

    private static bool IsEquipped(CharacterInventory inventory, Item gun) =>
        inventory.GetItemInLimbSlot(InvSlotType.RightHand) == gun &&
        inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == gun;

    private static void AfterCharacterDraw(Character __instance, SpriteBatch __0)
    {
        Character player = __instance;
        if (player.InvisibleTimer > 0f || TLFirearmReload.GetPose(player) is not { } pose ||
            pose.HandMagazine is not { Removed: false, IsInRemoveQueue: false, Sprite: { } sprite } magazine ||
            magazine.ParentInventory != player.Inventory ||
            player.AnimController.GetLimb(LimbType.LeftHand) is not { body: { Removed: false } hand } limb ||
            pose.Firearm.Item.body is not { Removed: false } gunBody)
        {
            return;
        }

        // 插拔时允许微调位置和角度，手离路径太远时让贴图继续跟随握点。
        const float seatTolerance = 4f;
        float gunAngle = gunBody.DrawRotation;
        float handAngle = gunAngle + Math.Clamp(MathHelper.WrapAngle(hand.DrawRotation - gunAngle), -0.45f, 0.45f);
        float seatBlend = pose.Stage == TLFirearmReload.Phase.StowOld
            ? Math.Clamp(1f - pose.Progress / 0.15f, 0f, 1f)
            : Math.Clamp((pose.Progress - 0.82f) / 0.18f, 0f, 1f);
        Vector2 handAnchor = hand.DrawPosition + Vector2.Transform(
            ConvertUnits.ToDisplayUnits(limb.PullJointLocalAnchorA), Matrix.CreateRotationZ(hand.DrawRotation));
        Vector2 onPath = gunBody.DrawPosition + TLFirearmReload.GetMagazineOffset(pose, gunBody.Dir, gunAngle);
        // 两次对位共用配置中的握点，保持贴图和 IK 使用同一个位置。
        Vector2 grip = pose.Firearm.Reload.Grip;
        Vector2 alignedGrip = onPath + TLFirearmReload.RotateOffset(grip, gunBody.Dir, gunAngle);
        float gripDistance = Vector2.Distance(handAnchor, alignedGrip);
        float alignWeight = seatBlend * (1f - MathHelper.SmoothStep(0f, 1f,
            Math.Clamp((gripDistance - seatTolerance) / seatTolerance, 0f, 1f)));
        float drawAngle = MathHelper.SmoothStep(handAngle, gunAngle, alignWeight);
        Vector2 inHand = handAnchor - TLFirearmReload.RotateOffset(grip, gunBody.Dir, drawAngle);
        Vector2 position = Vector2.SmoothStep(inHand, onPath, alignWeight);
        SpriteEffects effects = gunBody.Dir < 0f && magazine.Prefab.CanSpriteFlipX
            ? SpriteEffects.FlipHorizontally
            : SpriteEffects.None;

        sprite.Draw(__0, new Vector2(position.X, -position.Y), magazine.GetSpriteColor(),
            rotate: -drawAngle, scale: magazine.Scale, spriteEffect: effects,
            depth: Math.Clamp(pose.Firearm.Item.GetDrawDepth() - 0.0001f, 0f, 1f));
    }
}
