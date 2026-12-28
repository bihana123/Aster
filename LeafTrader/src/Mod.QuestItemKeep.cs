using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace LeafTrader;

/// <summary>
/// 任务物品死亡保留补丁（照搬 Aster AsterQuestItemKeepPatch 同一挂点与语义）。
/// 需求：清单内的任务物品（f020/f021 字条）进入任务物品栏后不随死亡/撤离失败被清。
/// 本服 lostondeath.json questItems=true 会清掉它们；本补丁对清单内 tpl 强制 IsItemKeptAfterDeath=true。
/// 只对战后清单里仍存在的物品生效（任务物品栏/特殊槽等）；被搬进尸体的普通背包内容物不在此列。
/// </summary>
public class LeafQuestItemKeepPatch : AbstractPatch
{
    public LeafQuestItemKeepPatch() : base("leaf.questitem.keep")
    {
    }

    /// <summary>需要死亡保留的任务物品模板 id（CreateNoteItem 创建时登记）</summary>
    public static readonly HashSet<MongoId> QuestItemTpls = new();

    protected override MethodBase? GetTargetMethod()
    {
        return AccessTools.Method(typeof(SPTarkov.Server.Core.Helpers.InRaid.InRaidHelper), "IsItemKeptAfterDeath");
    }

    [PatchPostfix]
    private static void Postfix(Item itemToCheck, ref bool __result)
    {
        try
        {
            if (!__result && itemToCheck != null && QuestItemTpls.Contains(itemToCheck.Template))
            {
                __result = true;
                LeafTraderLoad.Logger?.Info("[Leaf] 任务物品死亡保留：" + itemToCheck.Template);
            }
        }
        catch (System.Exception ex)
        {
            LeafTraderLoad.Logger?.Error("[Leaf] 任务物品保留补丁失败: " + ex.Message);
        }
    }
}
