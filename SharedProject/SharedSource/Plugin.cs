namespace TeraDeepOcean;

using Barotrauma;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Net;

public partial class Plugin : IBarotraumaPlugin
{
    public static readonly IDebugConsole DebugConsole = PluginServiceProvider.GetService<IDebugConsole>();
    public static IHarmonyProvider HarmonyProvider = PluginServiceProvider.GetService<IHarmonyProvider>();
    public static IGameNetwork Network = PluginServiceProvider.GetService<IGameNetwork>();
    public static string ModDir { get; private set; } = string.Empty;
    private ContentPackage contentPackage = null!;
    public void Init()
    {
        DebugConsole.NewMessage("TeraDeepOcean Plugin Init loaded", Color.Lime);
        var packageService = PluginServiceProvider.GetService<IContentPackageRetrievalService>();
        contentPackage = packageService.ContentPackage;
        ModDir = contentPackage.Dir;

        PluginServiceProvider.GetService<IItemComponentRegistrar>().RegisterAllItemComponents();

        Network.RegisterNetworkHeaders<TLNetworkHeader>();
        TLConfigBridge.RegisterHandlers();
        TLLinkedMotionSystem.RegisterHandlers();
        TLCybNoticeBridge.RegisterHandlers();
        TLElevatorCallNetwork.RegisterHandlers();
        TLElevatorUiNetwork.RegisterHandlers();
        TLMagazineUnloading.RegisterHandlers();
#if SERVER
        // 服务器读取自己的配置文件。
        TLConfigService.LoadLocal();
#elif CLIENT
        // 单机读取本地配置；多人等待服务器下发。
        if (!GameMain.IsMultiplayer)
        {
            TLConfigService.LoadLocal();
        }
#endif

        Harmony harmony = HarmonyProvider.GetHarmony();
        TLLoadingSkill.Init(harmony);
        TLPerShotFirearmShooting.Init(harmony);
        TLNativeMagazineFeed.Init(harmony);
        TLCharacterControlSystem.Init(harmony);
        TLCybInstallSystem.Reset();
        TLCybDamageSystem.Reset();
        TLCybInstallSystem.Init(harmony);
        TLCybDamageSystem.Init(harmony);
        TLCybRepairSystem.Init(harmony);
        TLRtsSystem.Init(harmony);
        TLRtsFriendlyPolicy.Init(harmony);
        TLRtsNetwork.Init();
        TLRtsDeploymentCostSystem.Init();
        TLRtsDeploymentBridge.Init();
        TLMagazineLoadingSound.RegisterHandlers();
        TLMagazineLoadingIk.Init(harmony);
        TLMagazineHandling.Init(harmony);
        TLFirearmReload.Init(harmony);
        harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.Update), new[] { typeof(float) }),postfix: new HarmonyMethod(typeof(Plugin), nameof(TLUpdate)));

        InitProjectSpecific();
    }

    public partial void InitProjectSpecific();
    partial void DisposeProjectSpecific();

    private static void TLUpdate(float deltaTime)
    {
        TLLinkedMotionSystem.Update(deltaTime);
        TLRtsSystem.Update(deltaTime);
        TLRtsNetwork.Update(deltaTime);
        // UpdateRts：复用项目已有的 GameSession.Update 回调。
        TLMagazineHandLoading.Update(deltaTime);
        TLMagazineUnloading.Update(deltaTime);
        TLFirearmReload.Update(deltaTime);
    }

    public void Dispose()
    {
        DisposeProjectSpecific();
        TLNativeMagazineFeed.Clear();
        TLLinkedMotionSystem.Clear();
        TLCybInstallSystem.Reset();
        TLCybDamageSystem.Reset();
        TLRtsSystem.Dispose();
        TLRtsNetwork.Dispose();
        TLRtsDeploymentBridge.Dispose();
        TLRtsDeploymentCostSystem.Dispose();
        TLRtsDeploymentRegistry.Clear();
        TLElevatorCallNetwork.Dispose();
        TLElevatorUiNetwork.Dispose();
        TLElevatorPanelRegistry.Clear();
        TLMagazineHandLoading.Clear();
        TLMagazineUnloading.Clear();
        TLMagazineHandling.Clear();
        TLFirearmReload.Clear();
#if CLIENT
        TLRotationPivotPicker.Cancel();
#endif
        DebugConsole.NewMessage("TeraDeepOcean Plugin unloaded", Color.Red);
    }

    public void OnContentLoaded()
    {
        TLRtsDeploymentCatalog.RegisterDefaults(contentPackage);
        DebugConsole.NewMessage("TeraDeepOcean Plugin OnContentLoaded loaded", Color.Lime);
    }
}
