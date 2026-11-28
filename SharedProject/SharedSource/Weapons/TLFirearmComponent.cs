using Barotrauma.Items.Components;

namespace TeraDeepOcean
{
    /// <summary>决定枪械通过哪条路径发射。</summary>
    internal enum TLFirearmFiringPath
    {
        /// <summary>由插件接收逐发请求并在服务端结算。</summary>
        PerShotSync,

        /// <summary>由原版角色输入和 RangedWeapon 发射。</summary>
        Native
    }

    /// <summary>保存手持枪械的发射路径和弹匣槽配置。</summary>
    public sealed class TLFirearmComponent : ItemComponent
    {
        // 按枪上 ItemContainer 出现的顺序计数，从 0 开始。
        private readonly int magazineContainerIndex;
        // 上述容器里用来存放弹匣的格子，从 0 开始。
        internal int MagazineSlot { get; }

        // 启用竖直路径后，carry 和 align 改为相对入匣点的世界方向偏移。
        internal bool ReloadAnimationEnabled { get; }
        internal bool ReloadVerticalPath { get; }
        internal float ReloadReachSeconds { get; }
        internal float ReloadStowSeconds { get; }
        internal float ReloadInsertSeconds { get; }
        // 与 Holdable 的 holdpos、holdangle 同单位，仅在换匣动作期间使用。
        internal Vector2? ReloadHoldPosition { get; }
        internal float ReloadHoldAngle { get; }
        internal Vector2 ReloadRest { get; }
        internal Vector2 ReloadCarry { get; }
        internal Vector2 ReloadAlign { get; }
        internal Vector2 ReloadSeat { get; }
        internal Vector2 ReloadGrip { get; }

        /// <summary>从武器 XML 的 firingpath 属性读取，旧配置默认使用 PerShotSync。</summary>
        internal TLFirearmFiringPath FiringPath { get; }

        // 逐发路径的下一次开火时间，由单机或专服维护。
        internal double NextShotTime { get; set; }

#if CLIENT
        // 本机根据最近一次请求估算的冷却，权威端仍以 NextShotTime 为准。
        internal double NextLocalShotTime { get; set; }
#endif

        /// <summary>从枪械预制体读取弹匣槽和发射路径。</summary>
        public TLFirearmComponent(Item item, ContentXElement element) : base(item, element)
        {
            magazineContainerIndex = element.GetAttributeInt("magazinecontainerindex", 0);
            MagazineSlot = element.GetAttributeInt("magazineslot", 0);
            ReloadAnimationEnabled = element.GetAttributeBool("reloadanimation", false);
            ReloadVerticalPath = element.GetAttributeBool("reloadverticalpath", false);
            ReloadReachSeconds = ReadReloadSeconds(element, "reloadreachseconds", 0.20f, 0.10f);
            ReloadStowSeconds = ReadReloadSeconds(element, "reloadstowseconds", 0.32f, 0.10f);
            ReloadInsertSeconds = ReadReloadSeconds(element, "reloadinsertseconds", 0.70f, 0.25f);
            if (element.GetAttribute("reloadholdpos") is not null)
            {
                Vector2 position = element.GetAttributeVector2("reloadholdpos", Vector2.Zero);
                if (MathUtils.IsValid(position) && position != Vector2.Zero) { ReloadHoldPosition = position; }
            }
            float holdAngle = element.GetAttributeFloat("reloadholdangle", 0f);
            ReloadHoldAngle = float.IsFinite(holdAngle) ? MathHelper.ToRadians(holdAngle) : 0f;
            ReloadRest = element.GetAttributeVector2("reloadrest", new Vector2(1f, 5f));
            ReloadCarry = element.GetAttributeVector2("reloadcarry", new Vector2(-16f, -24f));
            ReloadAlign = element.GetAttributeVector2("reloadalign", new Vector2(-1f, -18f));
            ReloadSeat = element.GetAttributeVector2("reloadseat", new Vector2(-1f, -6f));
            ReloadGrip = element.GetAttributeVector2("reloadgrip", new Vector2(0f, -5f));

            TLFirearmFiringPath path = element.GetAttributeEnum("firingpath", TLFirearmFiringPath.PerShotSync);
            FiringPath = Enum.IsDefined(path) ? path : TLFirearmFiringPath.PerShotSync;
        }

        // 防止错误的秒数使动作无法推进或瞬间完成。
        private static float ReadReloadSeconds(ContentXElement element, string attribute, float fallback, float minimum)
        {
            float seconds = element.GetAttributeFloat(attribute, fallback);
            return float.IsFinite(seconds) ? Math.Clamp(seconds, minimum, 5f) : fallback;
        }

        /// <summary>返回当前槽中的弹匣物品。空槽或无效下标返回 null。</summary>
        internal Item? GetMagazine() => GetMagazineInventory()?.GetItemAt(MagazineSlot);

        internal Inventory? GetMagazineInventory()
        {
            if (magazineContainerIndex < 0 || MagazineSlot < 0) { return null; }
            // containerIndex 只计算 ItemContainer，其他物品组件不会影响编号。
            ItemContainer? container = Item.GetComponents<ItemContainer>().ElementAtOrDefault(magazineContainerIndex);
            // inventory 是待检查的枪内物品栏。读取前确认格子存在。
            return container?.Inventory is { } inventory && MagazineSlot < inventory.Capacity ? inventory : null;
        }
    }
}
