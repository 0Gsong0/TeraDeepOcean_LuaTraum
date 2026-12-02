using System;
using System.Collections.Generic;
using System.Text;

namespace TeraDeepOcean
{
    internal sealed class TLFirearmReloadSettings
    {
        // 是否接管这把枪的弹匣拖放，启动换匣流程。
        internal bool Enabled { get; }
        // 开启时，Carry 和 Align 是以入匣点为原点的世界方向偏移。
        internal bool VerticalPath { get; }
        // 左手伸出去取新匣或抓旧匣的时间，单位为秒。
        internal float ReachSeconds { get; }
        // 拔出旧匣并收手的时间，单位为秒。
        internal float StowSeconds { get; }
        // 拿着新匣对准并插到底的时间，单位为秒。
        internal float InsertSeconds { get; }
        // 换匣时枪相对肩部的位置。null 表示沿用原版持枪姿势。
        internal Vector2? HoldPosition { get; }
        // 换匣时的持枪角度。XML 写度数，原版姿势接口使用弧度。
        internal float HoldAngle { get; }
        // 左手开始伸手前的枪身局部位置。
        internal Vector2 Rest { get; }
        // 弹匣离开枪身时的持匣点。
        internal Vector2 Carry { get; }
        // 弹匣开始最后一段推入前的对准点。
        internal Vector2 Align { get; }
        // 弹匣插到底的位置。应与枪槽的 Containable itempos 对齐。
        internal Vector2 Seat { get; }
        // 左手相对弹匣中心的握点。
        internal Vector2 Grip { get; }
        /// <param name="source">实际读取属性的位置，可以是子节点或组件根节点。</param>
        /// <param name="isNested">是否使用子节点格式。</param>
        private TLFirearmReloadSettings(ContentXElement source, bool isNested)
        {
            // prefix 让同一段代码同时支持新写法 holdpos 和旧写法 reloadholdpos。
            string prefix = isNested ? "" : "reload";
            // 新格式用子节点表达启用意图，旧格式沿用 reloadanimation 的默认值。
            Enabled = isNested
                ? source.GetAttributeBool("enabled", true)
                : source.GetAttributeBool("reloadanimation", false);
            VerticalPath = source.GetAttributeBool(prefix + "verticalpath", false);
            ReachSeconds = ReadSeconds(source, prefix + "reachseconds", 0.20f, 0.10f);
            StowSeconds = ReadSeconds(source, prefix + "stowseconds", 0.32f, 0.10f);
            InsertSeconds = ReadSeconds(source, prefix + "insertseconds", 0.70f, 0.25f);
            // holdPosition 为零或无效时，沿用原来「使用原版持枪姿势」的行为。
            Vector2 holdPosition = source.GetAttributeVector2(prefix + "holdpos", Vector2.Zero);
            if (MathUtils.IsValid(holdPosition) && holdPosition != Vector2.Zero)
            {
                HoldPosition = holdPosition;
            }
            // holdAngleDegrees 是 XML 中的度数，读完后转换给原版接口使用。
            float holdAngleDegrees = source.GetAttributeFloat(prefix + "holdangle", 0f);
            HoldAngle = float.IsFinite(holdAngleDegrees)
                ? MathHelper.ToRadians(holdAngleDegrees)
                : 0f;
            Rest = source.GetAttributeVector2(prefix + "rest", new Vector2(1f, 5f));
            Carry = source.GetAttributeVector2(prefix + "carry", new Vector2(-16f, -24f));
            Align = source.GetAttributeVector2(prefix + "align", new Vector2(-1f, -18f));
            Seat = source.GetAttributeVector2(prefix + "seat", new Vector2(-1f, -6f));
            Grip = source.GetAttributeVector2(prefix + "grip", new Vector2(0f, -5f));
        }
        /// <summary>优先读取 ReloadAnimation 子节点，旧武器则沿用根节点属性。</summary>
        /// <param name="componentElement">TLFirearmComponent 的完整 XML 节点。</param>
        internal static TLFirearmReloadSettings Read(ContentXElement componentElement)
        {
            // reloadElement 是直接子节点。找不到时，回退到组件根节点。
            ContentXElement? reloadElement = componentElement.GetChildElement("ReloadAnimation");

            return new TLFirearmReloadSettings(reloadElement ?? componentElement, isNested: reloadElement is not null);
        }
        /// <summary>沿用现有时间限制，避免无效或过短的时间影响任务推进。</summary>
        /// <param name="source">包含该时间属性的 XML 节点。</param>
        /// <param name="attribute">要读取的属性名。</param>
        /// <param name="fallback">缺省或数值无效时使用的秒数。</param>
        /// <param name="minimum">这一阶段允许的最短秒数。</param>
        private static float ReadSeconds(
            ContentXElement source, string attribute, float fallback, float minimum)
        {
            // seconds 是原始配置值。有效值继续限制在 minimum 到 5 秒之间。
            float seconds = source.GetAttributeFloat(attribute, fallback);
            return float.IsFinite(seconds) ? Math.Clamp(seconds, minimum, 5f) : fallback;
        }
    }
}
