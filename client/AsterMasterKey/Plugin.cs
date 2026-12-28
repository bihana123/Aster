using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using UnityEngine;
using HarmonyLib;
using EFT;
using EFT.Ballistics;
using EFT.Interactive;
using EFT.InventoryLogic;

namespace AsterMasterKey;

[BepInPlugin("com.custom.astermasterkey", "AsterMasterKey", "2.10.0")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource LogSrc;
    private static StreamWriter _logFile;
    private static string _pluginDir;

    public override void Load()
    {
        LogSrc = Log;

        try
        {
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            // v2.11.0：Mods 目录整合——日志收进 logs\ 子目录
            _pluginDir = string.IsNullOrEmpty(asmDir)
                ? Path.Combine(BepInEx.Paths.PluginPath, "Mods")
                : asmDir;
        }
        catch
        {
            _pluginDir = Path.Combine(BepInEx.Paths.PluginPath, "Mods");
        }

        try
        {
            // 仅在出错时写日志；保留加载标记便于确认版本
            Directory.CreateDirectory(Path.Combine(_pluginDir, "logs"));
            _logFile = new StreamWriter(Path.Combine(Path.Combine(_pluginDir, "logs"), "astermasterkey.log"), false) { AutoFlush = true };
        }
        catch { }

        LogInfo("[AsterMasterKey] v2.11.0 加载");

        var harmony = new Harmony("com.custom.astermasterkey");

        // 1) 开锁按钮显示：原配钥匙缺失时返回万能开锁器
        var getKey = AccessTools.Method(typeof(PlayerOwner), "GetKey", new[] { typeof(WorldInteractiveObject) });
        if (getKey != null)
        {
            harmony.Patch(getKey,
                postfix: new HarmonyMethod(typeof(MasterKeyPatch), nameof(MasterKeyPatch.GetKeyPostfix)));
            LogInfo("[AsterMasterKey] 已补丁 PlayerOwner.GetKey");
        }
        else
        {
            LogError("[AsterMasterKey] 找不到 PlayerOwner.GetKey");
        }

        // 2) 实际开锁：UnlockOperation 内临时对齐 KeyId 通过二次校验，执行后恢复
        try
        {
            var unlockOp = AccessTools.Method(
                typeof(WorldInteractiveObject),
                "UnlockOperation",
                new[] { typeof(KeyComponent), typeof(Player), typeof(WorldInteractiveObject) });
            if (unlockOp != null)
            {
                harmony.Patch(unlockOp,
                    prefix: new HarmonyMethod(typeof(MasterKeyPatch), nameof(MasterKeyPatch.UnlockOpPrefix)),
                    postfix: new HarmonyMethod(typeof(MasterKeyPatch), nameof(MasterKeyPatch.UnlockOpPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 WorldInteractiveObject.UnlockOperation");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 UnlockOperation");
            }
        }
        catch (Exception e)
        {
            LogError("[AsterMasterKey] UnlockOperation 补丁失败: " + e);
        }

        // 4) 生物识别卡（万能钥匙卡）：
        //    a) KeycardDoor.UnlockOperation 独立重写，必须单独补丁（v2.0.0 漏掉导致刷卡被拒）
        try
        {
            var kdUnlock = AccessTools.Method(typeof(KeycardDoor), "UnlockOperation",
                new[] { typeof(KeyComponent), typeof(Player), typeof(WorldInteractiveObject) });
            if (kdUnlock != null)
            {
                harmony.Patch(kdUnlock,
                    prefix: new HarmonyMethod(typeof(KeycardDoorPatch), nameof(KeycardDoorPatch.UnlockPrefix)),
                    postfix: new HarmonyMethod(typeof(KeycardDoorPatch), nameof(KeycardDoorPatch.UnlockPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 KeycardDoor.UnlockOperation");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 KeycardDoor.UnlockOperation");
            }
        }
        catch (Exception e)
        {
            LogError("[AsterMasterKey] KeycardDoor.UnlockOperation 补丁失败: " + e);
        }

        //    b) CardReader：GetInteractionParameters / UnlockOperation 临时注入 _keyMap（v2.0.0 未接线）
        try
        {
            var crParams = AccessTools.Method(typeof(CardReader), "GetInteractionParameters",
                new[] { typeof(Vector3) });
            if (crParams != null)
            {
                harmony.Patch(crParams,
                    prefix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.GetParamsPrefix)),
                    postfix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.GetParamsPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 CardReader.GetInteractionParameters");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 CardReader.GetInteractionParameters");
            }

            var crUnlock = AccessTools.Method(typeof(CardReader), "UnlockOperation",
                new[] { typeof(KeyComponent), typeof(Player), typeof(WorldInteractiveObject) });
            if (crUnlock != null)
            {
                harmony.Patch(crUnlock,
                    prefix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.UnlockPrefix)),
                    postfix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.UnlockPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 CardReader.UnlockOperation");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 CardReader.UnlockOperation");
            }

            //    b2) v2.10.0（原生反汇编实锤的关键修复）：读卡器刷卡执行 CardReader.Interact
            //       内部直接调 ResolveReaction 做 keyMap 匹配，UnlockOperation 从不被调用。
            //       必须在 Interact 的调用栈内注入放行条目，否则生物卡必然"未能识别"。
            var crInteract = AccessTools.Method(typeof(CardReader), "Interact",
                new[] { typeof(InteractionResult) });
            if (crInteract != null)
            {
                harmony.Patch(crInteract,
                    prefix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.InteractPrefix)),
                    postfix: new HarmonyMethod(typeof(CardReaderPatch), nameof(CardReaderPatch.InteractPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 CardReader.Interact（刷卡执行·关键）");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 CardReader.Interact");
            }
        }
        catch (Exception e)
        {
            LogError("[AsterMasterKey] CardReader 补丁失败: " + e);
        }

        //    c) GetAvailableActions 诊断观察（v2.2.0 起不改写动作，保持原生刷卡判定）
        try
        {
            // KeycardDoor 重载
            var kdActions = AccessTools.Method(typeof(InteractionContextHelper), "GetAvailableActions",
                new[] { typeof(GamePlayerOwner), typeof(KeycardDoor), typeof(bool) });
            if (kdActions != null)
            {
                harmony.Patch(kdActions,
                    postfix: new HarmonyMethod(typeof(KeycardMasterPatch), nameof(KeycardMasterPatch.KeycardDoorPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 GetAvailableActions(KeycardDoor)");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 GetAvailableActions(KeycardDoor)");
            }

            // CardReader 重载
            var crActions = AccessTools.Method(typeof(InteractionContextHelper), "GetAvailableActions",
                new[] { typeof(GamePlayerOwner), typeof(CardReader), typeof(bool) });
            if (crActions != null)
            {
                harmony.Patch(crActions,
                    postfix: new HarmonyMethod(typeof(KeycardMasterPatch), nameof(KeycardMasterPatch.CardReaderPostfix)));
                LogInfo("[AsterMasterKey] 已补丁 GetAvailableActions(CardReader)");
            }
            else
            {
                LogError("[AsterMasterKey] 找不到 GetAvailableActions(CardReader)");
            }
        }
        catch (Exception e)
        {
            LogError("[AsterMasterKey] 钥匙卡补丁失败: " + e);
        }

        // 5) 门票显示修正（v2.3.0 引入；v2.10.0 修复 ShowAccessScreen 参数绑定失败，且改为逐个独立绑定，
        //    一个失败不再吞掉其余补丁）：未获通行资格时显示原门票而非生物识别卡
        BindIndependent(() =>
        {
            var showAccess = AccessTools.Method(typeof(MatchmakerOperation), "ShowAccessScreen");
            if (showAccess == null) { LogError("[AsterMasterKey] 找不到 ShowAccessScreen"); return; }
            harmony.Patch(showAccess,
                prefix: new HarmonyMethod(typeof(AccessDisplayPatch), nameof(AccessDisplayPatch.ShowAccessScreenPrefix)));
            LogInfo("[AsterMasterKey] 已补丁 MatchmakerOperation.ShowAccessScreen");
        }, "ShowAccessScreen");

        BindIndependent(() =>
        {
            var mmTryGet = AccessTools.Method(typeof(MatchmakerOperation), "TryGetAccessToLocation");
            if (mmTryGet == null) { LogError("[AsterMasterKey] 找不到 MatchmakerOperation.TryGetAccessToLocation"); return; }
            harmony.Patch(mmTryGet,
                postfix: new HarmonyMethod(typeof(AccessDisplayPatch), nameof(AccessDisplayPatch.MatchmakerTryGetPostfix)));
            LogInfo("[AsterMasterKey] 已补丁 MatchmakerOperation.TryGetAccessToLocation");
        }, "Matchmaker TryGetAccessToLocation");

        BindIndependent(() =>
        {
            var transitTryGet = AccessTools.Method(typeof(ClientTransitController), "TryGetAccessToLocation");
            if (transitTryGet == null) { LogError("[AsterMasterKey] 找不到 ClientTransitController.TryGetAccessToLocation"); return; }
            harmony.Patch(transitTryGet,
                postfix: new HarmonyMethod(typeof(AccessDisplayPatch), nameof(AccessDisplayPatch.TransitTryGetPostfix)));
            LogInfo("[AsterMasterKey] 已补丁 ClientTransitController.TryGetAccessToLocation");
        }, "Transit TryGetAccessToLocation");

        // 6) v2.10.0：转移点门禁（海岸线俄军封锁线 -> 终点站等）：
        //    ConditionalItemRequirement.Met 后置，持生物识别卡放行
        BindIndependent(() =>
        {
            var met = AccessTools.Method(typeof(ConditionalItemRequirement), "Met", new[] { typeof(Player) });
            if (met == null) { LogError("[AsterMasterKey] 找不到 ConditionalItemRequirement.Met"); return; }
            harmony.Patch(met,
                postfix: new HarmonyMethod(typeof(TransitPassPatch), nameof(TransitPassPatch.MetPostfix)));
            LogInfo("[AsterMasterKey] 已补丁 ConditionalItemRequirement.Met（转移点门禁通行）");
        }, "ConditionalItemRequirement.Met");
    }

    // v2.10.0：独立补丁绑定——单个失败只记录，不影响后续补丁
    private static void BindIndependent(Action bind, string name)
    {
        try
        {
            bind();
        }
        catch (Exception e)
        {
            LogError($"[AsterMasterKey] 补丁 {name} 失败(已跳过): {e.Message}");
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
        if (_logFile == null) return;
        try
        {
            _logFile.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg);
        }
        catch { }
    }
}
