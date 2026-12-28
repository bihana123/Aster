using System;
using System.Reflection;
using EFT;
using EFT.Interactive;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppSystem.Collections.Generic;

namespace AsterMasterKey;

/// <summary>
/// 门票显示修正（v2.3.0）：叠加生物识别卡后，客户端选图菜单/战局中转点的
/// "需要 X" 显示只认钥匙卡类物品——破冰船原门票（Sudak-Tudak 船用维修工具包，
/// 普通物品）会被跳过，错显示成生物识别卡；实验室原票（黄卡钥匙卡）显示正常。
///
/// 修复（只动显示，不动判定）：
/// 1) MatchmakerOperation.ShowAccessScreen（选图菜单"需要门票"弹窗，仅在未获通行资格时弹出）：
///    字典里有生物卡且还有其他原门票条目时，把生物卡从展示字典中移除；
/// 2) MatchmakerOperation.TryGetAccessToLocation / ClientTransitController.TryGetAccessToLocation
///    后置：未获通行资格（__result == false）且选中的展示 keyId 是生物卡时，
///    改回该图第一张原门票。
/// 玩家持有生物卡通过校验时（__result == true）不做任何改动，仍显示生物卡。
/// </summary>
public static class AccessDisplayPatch
{
    private const string BiometricTpl = KeycardMasterPatch.BiometricTpl;

    private static MethodInfo _protectedLocation;

    // ===== 1) 选图菜单"需要门票"弹窗：去掉生物卡条目（仅展示） =====
    // v2.4.0：参数名改用 __0（v2.3.0 用 accessKeyCountObj 按名绑定失败，
    // Harmony IL Compile Error 导致本补丁未生效，见 astermasterkey.log）
    public static void ShowAccessScreenPrefix(object __0)
    {
        try
        {
            if (__0 == null) return;
            var dict = (__0 as Il2CppObjectBase)
                ?.TryCast<Il2CppSystem.Collections.Generic.IDictionary<string, int>>();
            if (dict == null || dict.Count <= 1) return;
            if (!dict.ContainsKey(BiometricTpl)) return;

            // 展示字典移除生物卡：此弹窗只在玩家没有任何可用门票时弹出，
            // 此时按用户要求显示原门票；有生物卡时根本不会走到这里。
            dict.Remove(BiometricTpl);
            Plugin.LogInfo("[Access] 选图门票展示：移除生物识别卡条目，显示原门票");
        }
        catch (Exception e)
        {
            Plugin.LogError("[Access] ShowAccessScreen prefix 异常: " + e);
        }
    }

    // ===== 2a) 选图菜单权限/展示选择 =====
    public static void MatchmakerTryGetPostfix(bool __result,
        Il2CppSystem.Collections.Generic.IReadOnlyDictionary<string, int> __0, ref string __2)
    {
        try
        {
            if (__result || __2 != BiometricTpl) return;
            string replacement = FindOriginalTicket(__0);
            if (replacement != null)
            {
                Plugin.LogInfo($"[Access] 选图门票展示：{BiometricTpl} -> {replacement}");
                __2 = replacement;
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[Access] Matchmaker postfix 异常: " + e);
        }
    }

    // ===== 2b) 战局中转点权限/展示选择 =====
    public static void TransitTryGetPostfix(bool __result, ClientTransitController __instance,
        int __1, ref string __2)
    {
        try
        {
            if (__result || __2 != BiometricTpl || __instance == null) return;

            if (_protectedLocation == null)
            {
                _protectedLocation = AccessTools.Method(typeof(ClientTransitController), "ProtectedLocation");
            }
            if (_protectedLocation == null) return;

            object[] args = { __1, null };
            if ((bool)_protectedLocation.Invoke(__instance, args) != true) return;

            var dict = args[1] as Il2CppSystem.Collections.Generic.IReadOnlyDictionary<string, int>;
            string replacement = FindOriginalTicket(dict);
            if (replacement != null)
            {
                Plugin.LogInfo($"[Access] 中转点门票展示：{BiometricTpl} -> {replacement}");
                __2 = replacement;
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[Access] Transit postfix 异常: " + e);
        }
    }

    private static string FindOriginalTicket(IReadOnlyDictionary<string, int> dict)
    {
        try
        {
            if (dict == null || dict.Count == 0) return null;
            foreach (string key in dict.Keys)
            {
                if (key != BiometricTpl) return key;
            }
        }
        catch
        {
        }
        return null;
    }
}
