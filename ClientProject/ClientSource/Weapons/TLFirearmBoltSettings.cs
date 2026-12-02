using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    /// <summary>保存一把枪的客户端枪机配置，并管理这把枪持有的贴图引用。</summary>
    internal sealed class TLFirearmBoltSettings : IDisposable
    {
        /// <param name="Sprite">从贴图子节点读取的裁切区域和绘制原点。</param>
        /// <param name="Position">该原点相对枪身原点的偏移，单位为原始贴图像素。</param>
        internal sealed record Layer(Sprite Sprite, Vector2 Position);
        // 枪机后移的距离，单位为原始贴图像素。
        internal float Travel { get; }
        // 随枪机移动的必填图层。
        internal Layer MovingLayer { get; }
        // 固定在枪身上的可选遮挡图层。
        internal Layer? CoverLayer { get; }
        // 弹壳飞出的固定位置。null 表示只有枪机运动。
        internal Vector2? CaseEjectPosition { get; }
        // travel、movingLayer、coverLayer 和 caseEjectPosition 都是已经解析好的配置。
        private TLFirearmBoltSettings(float travel, Layer movingLayer, Layer? coverLayer, Vector2? caseEjectPosition)
        {
            Travel = travel;
            MovingLayer = movingLayer;
            CoverLayer = coverLayer;
            CaseEjectPosition = caseEjectPosition;
        }
        /// <summary>从 TLFirearmComponent 的直接子节点读取枪机配置。</summary>
        /// <param name="componentElement">当前武器的 TLFirearmComponent 节点。</param>
        internal static TLFirearmBoltSettings? Read(ContentXElement componentElement)
        {
            // boltElement 对应整个 <BoltAnimation>，包含属性和它自己的子节点。
            ContentXElement? boltElement = componentElement.GetChildElement("BoltAnimation");
            if (boltElement is null) { return null; }
            // travel 读取的是 BoltAnimation 自身的属性。
            float travel = boltElement.GetAttributeFloat("travel", 0f);
            if (!float.IsFinite(travel) || travel <= 0f) { return null; }
            // movingLayer 来自 BoltAnimation 下的 MovingSprite。缺少它就跳过动画。
            Layer? movingLayer = ReadLayer(boltElement.GetChildElement("MovingSprite"));
            if (movingLayer is null) { return null; }
            // coverLayer 来自同一级的 CoverSprite，可以省略。
            Layer? coverLayer = ReadLayer(boltElement.GetChildElement("CoverSprite"));
            // ejectElement 是可选的抛壳子节点。
            ContentXElement? ejectElement = boltElement.GetChildElement("CaseEjection");
            // caseEjectPosition 保存通过校验的抛壳点。
            Vector2? caseEjectPosition = null;
            if (ejectElement is not null && ejectElement.GetAttribute("position") is not null)
            {
                // position 是从抛壳节点读取的枪身局部坐标。
                Vector2 position = ejectElement.GetAttributeVector2("position", Vector2.Zero);
                if (MathUtils.IsValid(position)) { caseEjectPosition = position; }
            }
            return new TLFirearmBoltSettings(travel, movingLayer, coverLayer, caseEjectPosition);
        }

        /// <summary>把一个贴图子节点转换成可绘制图层。</summary>
        /// <param name="layerElement">MovingSprite 或 CoverSprite 节点。</param>
        private static Layer? ReadLayer(ContentXElement? layerElement)
        {
            if(layerElement is null||string.IsNullOrWhiteSpace(layerElement.GetAttributeString("texture",""))) { return null; }
            // position 是本模组定义的属性，表示图层锚点在枪身上的位置。
            Vector2 position = layerElement.GetAttributeVector2("position", Vector2.Zero);
            if (!MathUtils.IsValid(position)) { return null; }
            // sprite 由原版解析 texture、sourcerect 和 origin，首次绘制时再加载纹理。
            var sprite = new Sprite(layerElement, lazyLoad: true);
            return new Layer(sprite, position);
        }
        public void Dispose()
        {
            MovingLayer.Sprite.Remove();
            CoverLayer?.Sprite.Remove();
        }
    }
}
