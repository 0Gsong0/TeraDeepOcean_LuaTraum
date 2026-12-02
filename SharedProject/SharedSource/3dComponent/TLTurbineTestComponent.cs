using Barotrauma.Items.Components;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
#if CLIENT
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
#endif
namespace TeraDeepOcean
{
    /// <summary>固定安装的涡轮机测试物品。每台涡轮有自己的转速和转子角度。</summary>
    public class TLTurbineTestComponent : ItemComponent, IDrawableComponent
    {
        /// <summary>相对模组根目录的 GLB 路径，由物品 XML 配置。</summary>
        [Serialize("Content/3dComponent/Turbine.glb", IsPropertySaveable.No)]
        public string ModelPath { get; set; } = "Content/3dComponent/Turbine.glb";
        /// <summary>GLB 里的转子节点名，区分大小写。</summary>
        [Serialize("Rotor", IsPropertySaveable.No)]
        public string RotorNode { get; set; } = "Rotor";
        /// <summary>由潜渊症加载 XML 时调用。基类读取 GuiFrame 和交互属性。</summary>
        public TLTurbineTestComponent(Item item, ContentXElement element) : base(item, element)
        {
#if CLIENT
            IsActive = true; // 让原版在面板关闭后也继续调用 Update。
            CreateGUI();
#endif
        }
#if CLIENT
        private const float MaxRpm = 180f;    // 滑块最高转速，单位为转/分钟。
        private const float RpmStep = 5f;     // 滑块每一格增加的 RPM。
        private const int MinTargetSize = 256; // 缩小时保留的最低离屏分辨率。
        private const int MaxTargetSize = 1024; // 限制单台涡轮的纹理大小。
        private const float RenderPixelRatio = 1.25f; // 每个屏幕像素预留的离屏像素数。

        private float rpm;                       // 这台涡轮当前设定的转速。
        private float rotorAngle;                // 转子当前角度，单位为弧度。
        private float renderedAngle = float.NaN; // 上一次画进纹理的角度。NaN 让首帧必定绘制。
        private bool renderFailed;               // 加载或绘制失败后，避免每帧重复报错。
        private GUILayoutGroup? panelContent;    // 自建 GUI 的根容器，重建时整体移除。
        private GUITextBlock? rpmLabel;           // 显示当前 RPM 的文字。
        private TLGlbPreviewModel? model;         // 这台物品自己的模型实例。
        private RenderTarget2D? target;          // 这台物品复用的透明纹理。
        private BasicEffect? effect;             // 绘制模型所用的材质和照明效果。
        /// <summary>实时画面和原版备用贴图使用相同的世界绘制范围。</summary>
        public Vector2 DrawSize => item.Prefab.Sprite.size * item.Scale;
        /// <summary>分辨率改变时，让原版重新建立面板布局。</summary>
        public override bool RecreateGUIOnResolutionChange => true;
        /// <summary>在 XML 提供的 GuiFrame 内创建转速文字和滑块。</summary>
        public override void CreateGUI()
        {
            if (panelContent != null) { panelContent.RectTransform.Parent = null; }
            panelContent = null;
            rpmLabel = null;
            if (GuiFrame == null) { return; }
            panelContent = new GUILayoutGroup(new RectTransform(new Vector2(0.85f, 0.68f), GuiFrame.RectTransform, Anchor.Center))
            {
                RelativeSpacing = 0.08f
            };
            rpmLabel = new GUITextBlock(new RectTransform(new Vector2(1f, 0.35f), panelContent.RectTransform), $"转速  {rpm:0} RPM", textAlignment: Alignment.Center);
            // slider 是调速控件。BarScrollValue 是实际 RPM，回调参数则是 0～1 的比例。
            var slider = new GUIScrollBar(new RectTransform(new Vector2(1f, 0.22f), panelContent.RectTransform), barSize: 0.12f, style: "GUISlider", isHorizontal: true)
            {
                Range = new Vector2(0f, MaxRpm),
                StepValue = RpmStep,
                BarScrollValue = rpm
            };
            slider.OnMoved = OnRpmSliderMoved;
        }
        /// <summary>滑块移动时，将实际 RPM 写入当前物品，再更新文字。</summary>
        /// <param name="slider">触发回调的调速滑块。</param>
        /// <param name="normalizedPosition">滑块的标准化位置，本实现直接读取实际 RPM。</param>
        private bool OnRpmSliderMoved(GUIScrollBar slider, float normalizedPosition)
        {
            rpm = Math.Clamp(slider.BarScrollValue, 0f, MaxRpm);
            if (rpmLabel != null) { rpmLabel.Text = $"转速  {rpm:0} RPM"; }
            return true;
        }
        /// <summary>按 RPM 推进转子角度。deltaTime 是本次更新经过的秒数。</summary>
        public override void Update(float deltaTime, Camera cam)
        {
            base.Update(deltaTime, cam); // 保留 ItemComponent 的原版更新逻辑。

            // RPM ÷ 60 得到每秒圈数，再乘 2π 得到每秒弧度。
            float radiansPerSecond = rpm / 60f * MathHelper.TwoPi;
            rotorAngle = MathHelper.WrapAngle(rotorAngle + radiansPerSecond * deltaTime);
        }
        /// <summary>注册离屏纹理准备，以及绘制实时画面时临时隐藏备用贴图的钩子。</summary>
        internal static void Init(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap)),
                prefix: new HarmonyMethod(typeof(TLTurbineTestComponent), nameof(RenderVisibleTurbines)));
            harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.Draw), new[]
                {
                    typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?)
                }),
                prefix: new HarmonyMethod(typeof(TLTurbineTestComponent), nameof(HideFallbackSprite)),
                finalizer: new HarmonyMethod(typeof(TLTurbineTestComponent), nameof(RestoreFallbackSprite)));
        }

        /// <summary>只在回合内已有实时画面时，临时隐藏这台涡轮的原版贴图。</summary>
        private static void HideFallbackSprite(Item __instance, bool editing, Color? overrideColor, out Color? __state)
        {
            __state = null;
            var turbine = __instance.GetComponent<TLTurbineTestComponent>();
            if (turbine?.GetModelTexture(editing, overrideColor) == null) { return; }

            __state = __instance.SpriteColor;
            __instance.SpriteColor = Color.Transparent;
        }

        /// <summary>绘制结束后恢复原版贴图颜色，避免把临时透明色写进存档。</summary>
        private static void RestoreFallbackSprite(Item __instance, Color? __state)
        {
            if (__state is Color originalColor) { __instance.SpriteColor = originalColor; }
        }

        /// <summary>普通物品绘制可用实时画面，编辑器和原版的特殊着色绘制使用静态贴图。</summary>
        private RenderTarget2D? GetModelTexture(bool editing, Color? overrideColor) =>
            !editing && !overrideColor.HasValue && Screen.Selected is GameScreen &&
            item.ParentInventory == null && target is { IsDisposed: false } ? target : null;

        /// <summary>在原版地图绘制前，为当前可见的测试涡轮准备纹理。</summary>
        private static void RenderVisibleTurbines(GameScreen __instance, GraphicsDevice graphics)
        {
            var visibleEntities = Submarine.VisibleEntities; // 原版按相机范围筛选过的实体。
            if (visibleEntities == null) { return; }

            // 使用原版这一帧的相机变换，长度同时适用于相机旋转和缩放插值。
            Matrix cameraTransform = __instance.Cam.Transform;
            float screenZoom = new Vector2(cameraTransform.M11, cameraTransform.M12).Length();
            foreach (var entity in visibleEntities) // entity 是当前遍历的地图实体。
            {
                // visibleItem 是还留在地图上且允许显示的物品。
                if (entity is not Item
                    {
                        Removed: false, Visible: true, IsHidden: false, ParentInventory: null
                    } visibleItem)
                {
                    continue;
                }

                visibleItem.GetComponent<TLTurbineTestComponent>()?.RenderModel(graphics, screenZoom);
            }
        }

        /// <summary>按物品当前的屏幕像素尺寸选择离屏纹理档位。</summary>
        private int GetTargetSize(float screenZoom)
        {
            Vector2 worldSize = DrawSize;
            float requiredPixels = Math.Max(worldSize.X, worldSize.Y) * screenZoom * RenderPixelRatio;
            int size = target?.Width ?? MinTargetSize;
            while (size < MaxTargetSize && size < requiredPixels) { size *= 2; }

            // 缩小到低于下一档容量一段距离时再降档，避免变焦时在档位边界反复分配。
            while (size > MinTargetSize && requiredPixels <= size * 0.4f) { size /= 2; }
            return size;
        }

        /// <summary>首次可见时创建 GPU 资源。角度或离屏分辨率变化时重新绘制。</summary>
        private void RenderModel(GraphicsDevice graphics, float screenZoom)
        {
            if (renderFailed) { return; }

            int targetSize = GetTargetSize(screenZoom);
            bool resizeTarget = target == null || target.IsDisposed || target.Width != targetSize;
            if (!resizeTarget && renderedAngle == rotorAngle) { return; }

            try
            {
                if (model == null)
                {
                    string assetFile = Path.Combine(Plugin.ModDir, ModelPath); // GLB 的磁盘路径。
                    model = TLGlbPreviewModel.Load(graphics, assetFile);
                    effect = new BasicEffect(graphics);
                    effect.EnableDefaultLighting();
                }

                if (resizeTarget)
                {
                    var resizedTarget = new RenderTarget2D(graphics, targetSize, targetSize,
                        false, SurfaceFormat.Color, DepthFormat.Depth24);
                    if (target != null && graphics.Textures[0] == target) { graphics.Textures[0] = null; }
                    target?.Dispose();
                    target = resizedTarget;
                }

                // 以模型导出姿势为基准，绕 Rotor 自己的局部 X 轴转动。
                model.SetNodeRotation(RotorNode, Vector3.UnitX, rotorAngle);
                model.RenderToTexture(target!, effect!);
                renderedAngle = rotorAngle;
            }
            catch (Exception error)
            {
                // error 是首次加载或绘制故障。清理已创建的资源并打印一次。
                renderFailed = true;
                ReleaseModel();
                Plugin.DebugConsole.NewMessage(
                    $"涡轮机测试渲染失败（{item.ID}）：{error.Message}", Color.Red);
            }
        }
        /// <summary>原版绘制物品时调用。使用已经开启的 SpriteBatch 提交纹理。</summary>
        public void Draw(SpriteBatch spriteBatch, bool editing,float itemDepth = -1f, Color? overrideColor = null)
        {
            // 实时画面不可用时，由原版 Item.Draw 绘制 XML 中的静态贴图。
            var modelTexture = GetModelTexture(editing, overrideColor);
            if (modelTexture == null) { return; }

            Vector2 drawPosition = item.DrawPosition; // 物品在世界中的绘制位置。
            float depth = itemDepth >= 0f ? itemDepth : 0.8f; // 优先沿用原版物品的深度。
            SpriteEffects flip = SpriteEffects.None;        // 沿用物品允许的 X、Y 翻转。
            drawPosition.Y = -drawPosition.Y;        // 世界坐标 Y 向上，绘图坐标 Y 向下。
            // 把整张离屏纹理映射到备用贴图的世界宽高。
            Vector2 targetSize = new Vector2(modelTexture.Width, modelTexture.Height);
            
            if (item.FlippedX && item.Prefab.CanSpriteFlipX) { flip |= SpriteEffects.FlipHorizontally; }
            if (item.FlippedY && item.Prefab.CanSpriteFlipY) { flip |= SpriteEffects.FlipVertically; }
            // 离屏绘制已提前完成，这里只向原版批次提交一张普通纹理。
            spriteBatch.Draw(modelTexture, drawPosition, null, Color.White, item.RotationRad,
                targetSize * 0.5f, DrawSize / targetSize, flip, depth);
        }
        /// <summary>释放这台物品的模型、离屏纹理和绘制效果。</summary>
        private void ReleaseModel()
        {
            model?.Dispose();
            model = null;
            target?.Dispose();
            target = null;
            effect?.Dispose();
            effect = null;
            renderedAngle = float.NaN;
        }
        /// <summary>原版移除物品组件时，释放渲染资源和面板控件。</summary>
        public override void RemoveComponentSpecific()
        {
            ReleaseModel();
            if (panelContent != null) { panelContent.RectTransform.Parent = null; }
            panelContent = null;
            rpmLabel = null;
            base.RemoveComponentSpecific();
        }
#endif
    }
}
