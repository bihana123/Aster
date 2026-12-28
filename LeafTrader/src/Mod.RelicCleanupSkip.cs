using System.Reflection;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;

namespace LeafTrader;

/// <summary>
/// v2.6.5：五件信物为世界刷点档（TAPES 基底 + QI=false），SPT 原版
/// ProfileHelper.RemoveFoundCompletableItems 会把任务栏/任务背包里所有 TAPES 类且
/// CompletableItems 有条目的非 QuestItem 物品清掉（会导致信物撤离/死亡后消失）。
/// 这里只豁免五件信物：让 IsCompletableItem 对它们返回 false，
/// 其余字条/录音带仍保持原版清理逻辑不动。
/// </summary>
public class LeafRelicCompletableSkipPatch : AbstractPatch
{
    public LeafRelicCompletableSkipPatch() : base("leaf.relic.cleanupskip")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return AccessTools.Method(typeof(ProfileHelper), "IsCompletableItem", new[] { typeof(MongoId) });
    }

    [PatchPrefix]
    private static bool Prefix(MongoId templateId, ref bool __result)
    {
        if (LeafTraderLoad.RelicOnlyIds.Contains(templateId))
        {
            __result = false;
            return false;
        }
        return true;
    }
}