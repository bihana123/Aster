using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using EFT;
using EFT.Dialogs;
using EFT.Interactive;
using EFT.UI.Chat;
using ChatShared;
using DialogSystem;

namespace AsterVisit;

[BepInPlugin("com.hibanaaaaaa.aster", "AsterVisit", "1.0.1")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource LogSrc;
    private static StreamWriter _logFile;
    internal static bool LogToFile = false;

    private Harmony _harmony;
    private static string _pluginDir;

    public static string PluginDir => _pluginDir;

    public override void Load()
    {
        LogSrc = Log;

        // 插件目录（dll 所在目录）
        try
        {
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            // v4.3.0：Mods 目录整合——插件数据（config/rules/media/logs）以 dll 所在目录为根
            _pluginDir = string.IsNullOrEmpty(asmDir)
                ? Path.Combine(BepInEx.Paths.PluginPath, "Mods")
                : asmDir;
        }
        catch
        {
            _pluginDir = Path.Combine(BepInEx.Paths.PluginPath, "Mods");
        }

        // 配置
        var cfg = VisitConfig.Load(_pluginDir);
        LogToFile = cfg.LogToFile;
        VisitDirector.Cfg = cfg;
        VisitDirector.PluginDir = _pluginDir;

        if (LogToFile)
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(_pluginDir, "logs"));
                string logPath = Path.Combine(Path.Combine(_pluginDir, "logs"), "astervisit.log");
                _logFile = new StreamWriter(logPath, true) { AutoFlush = true };
            }
            catch { }
        }

        LogInfo("====================================================");
        LogInfo("[AsterVisit] v4.7.4-bundle 加载（基于 12-24 最新 bundle/媒体逐行源码；新增邀请点击/访问按钮一次性入口意图与借壳类型校验，音乐走 AudioClip/AssetBundle）  插件目录=" + _pluginDir);
        LogInfo("[AsterVisit] AsterId=" + cfg.AsterTraderId + "  借壳商人=" + cfg.ShellTraderId + " type=" + cfg.ShellTraderType);
        LogInfo("[AsterVisit] HideShellNpc=" + cfg.HideShellNpc + " HideShellEnvironment=" + cfg.HideShellEnvironment
            + " 背景色=" + cfg.BackgroundColor + " 视频音量=" + cfg.VideoVolume
            + " 加载名=" + cfg.AsterDisplayName);
        if (!string.IsNullOrEmpty(cfg.BgmFile))
            AudioBundleLoader.ValidateMusicRef(Path.Combine(_pluginDir, cfg.MediaDir), cfg.BgmFile, "config\\astervisit.json BgmFile");

        // 注册并挂载持久 Director（零后台轮询）
        ClassInjector.RegisterTypeInIl2Cpp<VisitDirector>();
        var host = new GameObject("AsterVisitHost");
        UnityEngine.Object.DontDestroyOnLoad(host);
        host.AddComponent<VisitDirector>();
        host.hideFlags = HideFlags.HideAndDontSave;

        // Harmony 补丁
        _harmony = new Harmony("com.hibanaaaaaa.aster");
        try
        {
            Type tMainMenu = typeof(MainMenuShowOperation);
            Type tNarrate = typeof(TarkovApplication.NarrateController);
            Type tDialog = typeof(ClientBackendDialogController);
            Type tDialogBase = typeof(BaseTraderDialogController);
            Type tMongo = typeof(MongoID);
            Type tTraderType = typeof(Profile.ETraderType);
            Type tNpc = typeof(NPCObject);
            Type tNullableMongo = typeof(Il2CppSystem.Nullable<MongoID>);
            Type tAnim = typeof(ITraderAnimationController);

            // 对话数据三参数签名：traderId, entryDialogId?, animationController?
            Type[] dialogArgs = { tMongo, tNullableMongo, tAnim };

            // 真实访问链路（已由日志证实）：
            // 1) NarrateController.Show(vendor, dialogId) —— 权威激活点（prefix）
            BindPatch(tNarrate, "Show",
                new[] { tTraderType, tNullableMongo }, null, nameof(VisitPatches.ShowPrefix), false);

            // 2) NarrateController.ShowDialogScreen(source, npc, dialogId) —— 对话 UI 即将显示
            BindPatch(tNarrate, "ShowDialogScreen",
                new[] { tTraderType, tNpc, tNullableMongo }, null, nameof(VisitPatches.ShowDialogScreenPrefix), false);

            // 3) 对话数据按 traderId 拉取的入口：发现借壳 id 泄漏即改写回 AsterId
            BindPatch(tMainMenu, "ShowTraderDialogScreen",
                dialogArgs, null, nameof(VisitPatches.ShowTraderDialogScreenPrefix), false);

            BindPatch(tDialog, "StartDialog",
                dialogArgs, null, nameof(VisitPatches.StartDialogPrefix), false);

            BindPatch(tDialog, "StartDialogAsync",
                dialogArgs, null, nameof(VisitPatches.StartDialogAsyncPrefix), false);

            // 3.1) 对话级媒体：v4.1.0 不再补丁 SetCurrentDialog（47888 上 Harmony 报 IL Compile Error），
            //      改为在 StartDialog postfix 捕获控制器，订阅原生 OnDialogChanged 事件。
            BindPatch(tDialog, "StartDialog",
                dialogArgs, nameof(VisitPatches.StartDialogPostfix), null, true);

            // 4) 退出/清理（Hide/Unload/FinishNarrate：47888 quit 内联状态机可能绕过，保留作兜底触发）
            BindPatch(tNarrate, "Hide",
                new[] { typeof(bool) }, null, nameof(VisitPatches.HidePrefix), false);

            BindPatch(tNarrate, "Unload",
                Type.EmptyTypes, null, nameof(VisitPatches.UnloadPrefix), false);

            BindPatch(tMainMenu, "FinishNarrate",
                Type.EmptyTypes, null, nameof(VisitPatches.FinishNarratePrefix), false);

            // 5) LoadNarrateScene 本版本不被调用，仅记录（不替换参数）
            BindPatch(tMainMenu, "LoadNarrateScene",
                new[] { tMongo }, null, nameof(VisitPatches.LoadNarrateScenePrefix), false);

            // 5.1) 加载界面（"正在前往 XXX"）显示的商人名字 + 退出开始判定：
            //      借壳时改为 Aster；若对话 UI 已显示过则是退出那次 Show（驱动 OnNarrateEnding）。
            Type tLoading = typeof(NarrateLoadingScreen);
            BindPatch(tLoading, "Show",
                new[] { typeof(string) }, null, nameof(VisitPatches.LoadingScreenShowPrefix), false);

            // 5.2) 加载界面关闭：进入那次 Close 跳过（保持背景），退出那次 Close = 场景切换完成信号（清理）。
            BindPatch(tLoading, "Close",
                Type.EmptyTypes, null, nameof(VisitPatches.LoadingScreenClosePostfix), true);

            // 6) 选中商人（记录是否 Aster）；SelectTrader 唯一重载，按名字匹配
            Type tGroup = typeof(EFT.UI.TraderScreensGroup);
            BindPatch(tGroup, "SelectTrader",
                null, null, nameof(VisitPatches.SelectTraderPostfix), true);

            // 7) 访问按钮可点性：选中 Aster 时强制 interactable=true
            Type tBtn = typeof(EFT.UI.DialogStartButton);
            BindPatch(tBtn, "Init",
                new[] { typeof(bool), typeof(bool) }, null, nameof(VisitPatches.DialogButtonInitPrefix), false);

            // 7.2) v4.2.2：点击"访问"按钮的最早托管入口——点击处理前自愈借壳映射
            BindPatch(tBtn, "OnClickHandler",
                Type.EmptyTypes, null, nameof(VisitPatches.OnClickHandlerPrefix), false);

            // 7.3) 邀请消息点击：按 DialogInvitationMessageData.TraderId 武装/清除一次性入口意图
            BindPatch(typeof(ChatScreen), "_DialogueSelected_b__56_0",
                new[] { typeof(ChatShared.DialogInvitationMessageData) }, null, nameof(VisitPatches.InviteClickPrefix), false);

            LogInfo("[AsterVisit] Harmony 补丁全部绑定完成");
        }
        catch (Exception e)
        {
            LogError("[AsterVisit] 补丁绑定失败: " + e);
        }
    }

    private void BindPatch(Type type, string method, Type[] argTypes,
        string postfix, string prefix, bool isPostfix)
    {
        try
        {
            var m = AccessTools.Method(type, method, argTypes);
            if (m == null)
            {
                LogError("[AsterVisit] 找不到方法: " + type.FullName + "::" + method);
                return;
            }
            var hm = new HarmonyMethod(typeof(VisitPatches), prefix ?? postfix);
            if (isPostfix)
                _harmony.Patch(m, postfix: hm);
            else
                _harmony.Patch(m, prefix: hm);
            LogInfo("[AsterVisit] 已补丁 " + (isPostfix ? "postfix" : "prefix") + " -> " + type.Name + "::" + method);
        }
        catch (Exception e)
        {
            // 单个补丁失败只记录，不中断后续补丁绑定
            LogError("[AsterVisit] 补丁失败(已跳过) " + type.Name + "::" + method + " : " + e.Message);
        }
    }

    public static void LogInfo(string msg)
    {
        LogSrc?.LogInfo(msg);
        FileLog(msg);
    }

    public static void LogError(string msg)
    {
        LogSrc?.LogError(msg);
        FileLog("[ERROR] " + msg);
    }

    private static void FileLog(string msg)
    {
        if (!LogToFile || _logFile == null) return;
        try
        {
            _logFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg);
        }
        catch { }
    }
}
