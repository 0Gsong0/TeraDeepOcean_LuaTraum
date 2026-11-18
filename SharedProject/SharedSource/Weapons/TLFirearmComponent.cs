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
        private readonly int magazineSlot;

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
            magazineSlot = element.GetAttributeInt("magazineslot", 0);

            TLFirearmFiringPath path = element.GetAttributeEnum("firingpath", TLFirearmFiringPath.PerShotSync);
            FiringPath = Enum.IsDefined(path) ? path : TLFirearmFiringPath.PerShotSync;
        }

        /// <summary>返回当前槽中的弹匣物品。空槽或无效下标返回 null。</summary>
        internal Item? GetMagazine()
        {
            if (magazineContainerIndex < 0 || magazineSlot < 0) { return null; }
            // containerIndex 只计算 ItemContainer，其他物品组件不会影响编号。
            ItemContainer? container = Item.GetComponents<ItemContainer>().ElementAtOrDefault(magazineContainerIndex);
            // inventory 是待检查的枪内物品栏。读取前确认格子存在。
            return container?.Inventory is { } inventory && magazineSlot < inventory.Capacity ? inventory.GetItemAt(magazineSlot) : null;
        }
    }
}
