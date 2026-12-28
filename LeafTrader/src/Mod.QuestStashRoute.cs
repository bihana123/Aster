using System.Reflection;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Helpers.Profile;

namespace LeafTrader;

/// <summary>
/// 任务物品栏路由补丁。
/// 原生 BelongsInQuestStash 在 QuestItem=false 时只把笔记/磁带类归入任务栏；
/// 伊森信物是疫苗/医疗基底，QI=false 后默认会落进普通背包。这里对本批收集物兜底返回 true，
/// 使信物拾取后同样进入任务物品栏（与死亡保留补丁互不依赖）。
/// </summary>
public class LeafQuestStashRoutePatch : AbstractPatch
{
    public LeafQuestStashRoutePatch() : base("leaf.queststash.route")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return AccessTools.Method(typeof(InventoryHelper), "BelongsInQuestStash", new[] { typeof(MongoId) });
    }

    [PatchPostfix]
    private static void Postfix(MongoId templateId, ref bool __result)
    {
        try
        {
            if (!__result && LeafTraderLoad.EthanCollectibleIds.Contains(templateId))
            {
                __result = true;
            }
        }
        catch (System.Exception ex)
        {
            LeafTraderLoad.Logger?.Error("[Leaf] 任务栏路由补丁失败: " + ex.Message);
        }
    }
}
