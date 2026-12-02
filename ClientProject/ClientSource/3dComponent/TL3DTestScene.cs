using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Globalization;
using BlendState = Microsoft.Xna.Framework.Graphics.BlendState;

namespace TeraDeepOcean;

internal static class TL3DTestScene
{
    private const int PreviewSize = 256;
    private const float KnobSpeed = MathHelper.Pi;
    private const string HatchClip = "HatchCycle";
    private const string KnobNode = "Knob";
    private const string Help = "tl_3dtest on | off | reload | play | pause | seek <秒> | knob <角度> [x|y|z] | status";

    private static bool loadRequested;
    private static bool playing = true;
    private static float clipTime;
    private static float clipDuration;
    private static float knobAngle;
    private static float knobTarget;
    private static Vector3 knobAxis = Vector3.UnitZ;

    private static TLGlbPreviewModel? model;
    private static RenderTarget2D? target;
    private static BasicEffect? effect;

    private static string ModelPath => Path.Combine(Plugin.ModDir, "Content", "3dComponent", "DeviceTest.glb");

    internal static void Init(Harmony harmony)
    {
        Plugin.DebugConsole.RegisterCommand("tl_3dtest", Help, CommandFlags.None, ExecuteCommand);

        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Update), new[] { typeof(double) }),
            postfix: new HarmonyMethod(typeof(TL3DTestScene), nameof(UpdatePose)));
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.DrawMap)),
            prefix: new HarmonyMethod(typeof(TL3DTestScene), nameof(RenderPreview)),
            postfix: new HarmonyMethod(typeof(TL3DTestScene), nameof(DrawPreview)));
        harmony.Patch(AccessTools.Method(typeof(GameScreen), nameof(GameScreen.Deselect)),
            postfix: new HarmonyMethod(typeof(TL3DTestScene), nameof(Dispose)));
    }

    internal static void Dispose()
    {
        loadRequested = false;
        playing = true;
        clipTime = 0f;
        clipDuration = 0f;
        knobAngle = 0f;
        knobTarget = 0f;
        knobAxis = Vector3.UnitZ;
        model?.Dispose();
        model = null;
        target?.Dispose();
        target = null;
        effect?.Dispose();
        effect = null;
    }

    private static void ExecuteCommand(string[] args)
    {
        switch (args.FirstOrDefault()?.ToLowerInvariant())
        {
            case "on":
            case "reload":
                if (Screen.Selected is not GameScreen)
                {
                    Plugin.DebugConsole.NewMessage("请进入游戏回合后再打开 3D 测试。");
                    return;
                }

                loadRequested = true;
                break;
            case "off":
                Dispose();
                Plugin.DebugConsole.NewMessage("3D 测试预览已关闭。");
                break;
            case "play" when model != null:
                if (clipTime >= clipDuration) { clipTime = 0f; }
                playing = true;
                break;
            case "pause" when model != null:
                playing = false;
                break;
            case "seek" when model != null && args.Length == 2 && TryReadNumber(args[1], out float time):
                clipTime = Math.Clamp(time, 0f, clipDuration);
                playing = false;
                break;
            case "knob" when model != null && args.Length is 2 or 3 && TryReadNumber(args[1], out float degrees):
                if (args.Length == 3)
                {
                    Vector3? axis = args[2].ToLowerInvariant() switch
                    {
                        "x" => Vector3.UnitX,
                        "y" => Vector3.UnitY,
                        "z" => Vector3.UnitZ,
                        _ => null
                    };
                    if (!axis.HasValue)
                    {
                        Plugin.DebugConsole.NewMessage("旋钮轴只接受 x、y 或 z。");
                        return;
                    }

                    knobAxis = axis.Value;
                }

                knobTarget = MathHelper.ToRadians(degrees % 360f);
                break;
            case "status":
                string status = model == null ? "未加载"
                    : $"{HatchClip} {clipTime:F2}/{clipDuration:F2} 秒，{(playing ? "播放中" : "暂停")}，旋钮 {MathHelper.ToDegrees(knobAngle):F0}°。";
                Plugin.DebugConsole.NewMessage($"{status} 模型路径 {ModelPath}");
                break;
            default:
                Plugin.DebugConsole.NewMessage(Help);
                break;
        }
    }

    private static bool TryReadNumber(string value, out float result) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && float.IsFinite(result);

    private static void UpdatePose(double deltaTime)
    {
        if (model == null || deltaTime <= 0) { return; }

        float elapsed = (float)deltaTime;
        if (playing)
        {
            clipTime = (clipTime + elapsed) % clipDuration;
        }

        float remaining = MathHelper.WrapAngle(knobTarget - knobAngle);
        float maxStep = elapsed * KnobSpeed;
        knobAngle = MathHelper.WrapAngle(knobAngle + Math.Clamp(remaining, -maxStep, maxStep));
    }

    private static void RenderPreview(GraphicsDevice graphics)
    {
        if (loadRequested)
        {
            loadRequested = false;
            TryLoadModel(graphics);
        }

        if (model == null) { return; }

        try
        {
            target ??= new RenderTarget2D(graphics, PreviewSize, PreviewSize, false, SurfaceFormat.Color, DepthFormat.Depth24);
            if (effect == null)
            {
                effect = new BasicEffect(graphics);
                effect.EnableDefaultLighting();
            }

            model.SampleAnimation(HatchClip, clipTime);
            model.SetNodeRotation(KnobNode, knobAxis, knobAngle);
            model.RenderToTexture(target, effect);
        }
        catch (Exception error)
        {
            Dispose();
            Plugin.DebugConsole.NewMessage($"3D 预览绘制失败：{error.Message}", Color.Red);
        }
    }

    private static void TryLoadModel(GraphicsDevice graphics)
    {
        string path = ModelPath;
        TLGlbPreviewModel? loaded = null;
        try
        {
            if (!File.Exists(path))
            {
                Plugin.DebugConsole.NewMessage($"找不到测试模型：{path}", Color.Red);
                return;
            }

            loaded = TLGlbPreviewModel.Load(graphics, path);
            float duration = loaded.GetAnimationDuration(HatchClip);
            if (!float.IsFinite(duration) || duration <= 0f)
            {
                throw new InvalidDataException($"{HatchClip} 动画时长必须大于 0 秒。");
            }
            loaded.GetNodeLocalTransform("Base");
            loaded.GetNodeLocalTransform("Hatch");
            loaded.GetNodeLocalTransform(KnobNode);

            model?.Dispose();
            model = loaded;
            loaded = null;
            clipDuration = duration;
            clipTime = Math.Min(clipTime, clipDuration);
            Plugin.DebugConsole.NewMessage($"3D 测试已加载 DeviceTest.glb，{HatchClip} 时长 {clipDuration:F2} 秒。");
        }
        catch (Exception error)
        {
            Plugin.DebugConsole.NewMessage($"3D 测试加载失败：{error.Message}", Color.Red);
        }
        finally
        {
            loaded?.Dispose();
        }
    }

    private static void DrawPreview(GraphicsDevice graphics, SpriteBatch spriteBatch)
    {
        if (target == null) { return; }

        int x = Math.Max(0, graphics.Viewport.Width - PreviewSize - 24);
        spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearClamp,
            DepthStencilState.None, RasterizerState.CullNone);
        spriteBatch.Draw(target, new Rectangle(x, 64, PreviewSize, PreviewSize), Color.White);
        spriteBatch.End();
    }
}
