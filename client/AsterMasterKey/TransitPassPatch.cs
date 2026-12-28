using System;
using EFT;
using EFT.Interactive;
using HarmonyLib;

namespace AsterMasterKey;

/// <summary>
/// v2.4.0：海岸线俄军封锁线门禁（转移点02 -> 终点站，「使用专属门禁卡进入疏散区域」）。
///
/// 机制（已查明）：该门禁是场景里序列化在 TransitPoint.Requirements 中的
/// ConditionalItemRequirement（检查原版主线任务「获得逃离塔科夫的门票」给出的
/// 克鲁格洛夫钥匙卡 q_card_fid_krug，IsSpecialSlotOnly 专用槽物品）。
/// 它不走 Base.access 门票字典（服务端 GrantUniversalMapAccess 覆盖不到），
/// 也不是 KeycardDoor / CardReader（客户端旧补丁覆盖不到），所以此前生物卡刷不开。
///
/// 修复：对 ConditionalItemRequirement.Met(Player) 做后置——原生不满足且玩家
/// 持有仍可用的生物识别卡时放行。转移点的可见性（hideIfNoKey）与互动校验
/// 都走同一 Met，因此无票玩家装上生物卡后也能看到并通过该转移点。
/// </summary>
public static class TransitPassPatch
{
    private static bool _loggedGrant;
    private static bool _loggedDeny;

    // Harmony Postfix：ConditionalItemRequirement.Met(Player)
    public static void MetPostfix(ConditionalItemRequirement __instance, Player __0, ref bool __result)
    {
        if (__result) return;
        try
        {
            if (__0 == null || ReferenceEquals(__0, null)) return;

            string idA = "?", idB = "?";
            try { idA = __instance.IdA ?? "?"; } catch { }
            try { idB = __instance.IdB ?? "?"; } catch { }

            if (KeycardMasterPatch.FindMasterKey(__0) == null)
            {
                if (!_loggedDeny)
                {
                    _loggedDeny = true;
                    Plugin.LogInfo($"[TransitPass] 首次观察门禁要求(IdA={idA}, IdB={idB})：未持生物卡，保持原生拒绝");
                }
                return;
            }

            __result = true;
            if (!_loggedGrant)
            {
                _loggedGrant = true;
                Plugin.LogInfo($"[TransitPass] 门禁(IdA={idA}, IdB={idB}) 由生物识别卡放行");
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[TransitPass] MetPostfix 异常: " + e);
        }
    }
}
