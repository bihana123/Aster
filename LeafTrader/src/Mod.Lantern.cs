using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Utils.Cloners;

namespace LeafTrader;

/// <summary>
/// Lantern（无线电台商人，v2.3.2）：与原版 trader_radio（68fe15990f29ba3fdbba9d55）完全同构的最小商人样板。
/// 恢复全量下发（HideLanternTraderPatch 已删除）：mod 商人客户端本地没有烘焙档案，只能从
/// /client/trading/api/traderSettings 拿档案——被剔除后客户端无 Lantern 可渲染，藏身处无线电直接报错。
/// base 覆写为 trader_radio 同款形状（无货架、无收购、无修理/保险、单级忠诚、availableInRaid），
/// 客户端按原版无线电台商人处理，不会渲染成普通商人卡。
/// 仅作为 q232 无线电对话（Quest232DialogueId）的挂载宿主：base.mainDialogue 指向
/// templateTable.Dialogue.Elements 里真实存在的对话元素 id（IsStart=true，原版 6a0ef… 口径），
/// 否则客户端取 /client/dialogue/{id} 得到 404，打开藏身处无线电直接报错。
/// UnlockedByDefault=false，档案侧 TraderInfo 由原版 GetAllTraders→GetTrader 的常规流程补建。
/// </summary>
internal static class LanternSetup
{
    internal const string LanternTraderId = "65a0000000000000000000ec";
    /// <summary>Lantern 主对话 = q232 的对话元素（Mod.QuestDialogs.cs Quest232DialogueId，必须与 Elements 注册的 id 一致）</summary>
    internal const string LanternMainDialogueId = "65a00000000000000000f4e0";
    /// <summary>Lantern 专属头像（v2.3.5 起，OnLoad 把 data/questimages/lantern_avatar.png 挂到该路由；不再复用遗弃者图标）</summary>
    internal const string LanternAvatarRoute = "/files/quest/icon/leaf/lantern_avatar";
    /// <summary>原版 trader_radio 的修理币种（RUB）</summary>
    private const string RadioRepairCurrency = "5449016a4bdc2d6f028b456f";

    internal static void Register(
        TraderBase leafBase,
        TradersTable tradersTable,
        ICloner cloner)
    {
        TraderBase b = cloner.Clone<TraderBase>(leafBase)!;
        b.Id = new MongoId(LanternTraderId);
        b.Name = "Lantern";
        b.Surname = "Lantern";
        b.Nickname = "Lantern";
        b.Avatar = LanternAvatarRoute;
        b.MainDialogue = new MongoId(LanternMainDialogueId);
        b.UnlockedByDefault = false;

        // ---- 与原版 trader_radio base.json 同构（SPT_Data\database\traders\68fe…\base.json）----
        // 无收购/无上架：客户端不渲染普通商人卡
        b.CustomizationSeller = false;
        b.BuyerUp = false;
        b.Medic = false;
        b.BalanceRub = 7000000;
        b.AvailableInRaid = true;
        b.ItemsSell = new Dictionary<string, ItemSellData>();
        b.ItemsBuy = new ItemBuyData
        {
            IdList = new HashSet<MongoId>(),
            Category = new HashSet<MongoId>()
        };
        b.Repair = new TraderRepair
        {
            Availability = false,
            Quality = 0,
            ExcludedIdList = new List<string>(),
            ExcludedCategory = new List<MongoId>(),
            Currency = RadioRepairCurrency,
            CurrencyCoefficient = 1.0
        };
        b.Insurance = new TraderInsurance
        {
            Availability = false,
            MinPayment = 0,
            MinReturnHour = 0,
            MaxReturnHour = 0,
            MaxStorageTime = 48,
            ExcludedCategory = new List<MongoId>()
        };
        // 单级忠诚（minLevel=1 / minSalesSum=0 / minStanding=0 / 全部系数 0），与原版无线电台一致
        b.LoyaltyLevels = new List<TraderLoyaltyLevel>
        {
            new TraderLoyaltyLevel
            {
                MinLevel = 1,
                MinSalesSum = 0,
                MinStanding = 0.0,
                BuyPriceCoefficient = 0,
                RepairPriceCoefficient = 0,
                InsurancePriceCoefficient = 0,
                ExchangePriceCoefficient = 0,
                HealPriceCoefficient = 0
            }
        };
        b.TransferableItems = new ItemBuyData
        {
            IdList = new HashSet<MongoId>(),
            Category = new HashSet<MongoId>()
        };
        b.ProhibitedTransferableItems = new ItemBuyData
        {
            IdList = new HashSet<MongoId>(),
            Category = new HashSet<MongoId>()
        };

        Trader trader = new Trader
        {
            Base = b,
            Assort = new TraderAssort
            {
                Items = new List<Item>(),
                BarterScheme = new Dictionary<MongoId, List<List<BarterScheme>>>(),
                LoyalLevelItems = new Dictionary<MongoId, int>()
            },
            Dialogue = new Dictionary<string, List<string>?>
            {
                [LanternMainDialogueId] = new List<string>()
            },
            QuestAssort = new Dictionary<string, Dictionary<MongoId, MongoId>>
            {
                ["started"] = new Dictionary<MongoId, MongoId>(),
                ["success"] = new Dictionary<MongoId, MongoId>(),
                ["fail"] = new Dictionary<MongoId, MongoId>()
            }
        };

        if (!tradersTable.TryAdd(b.Id, trader))
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] Lantern trader already exists, replacing: " + (string)b.Id);
            tradersTable[b.Id] = trader;
        }
        else
        {
            LeafTraderLoad.Logger?.Info("[Leaf] Lantern trader registered (trader_radio 同构): " + (string)b.Id);
        }
    }

    /// <summary>三语面板文本（复用 LeafTraderLoad.LocaleTable 变压器，与 AddLeafLocales 同款）</summary>
    internal static void AddLocales(string traderId)
    {
        var localeTable = LeafTraderLoad.LocaleTable;
        if (localeTable?.Global == null)
        {
            return;
        }
        foreach (var item in localeTable.Global)
        {
            string langCapture = item.Key;
            item.Value.AddTransformer(locale =>
            {
                if (locale == null)
                {
                    return locale;
                }
                locale[traderId + " FullName"] = "Lantern";
                locale[traderId + " FirstName"] = "Lantern";
                locale[traderId + " Nickname"] = "Lantern";
                locale[traderId + " Location"] = LeafTraderLoad.GetLeafLanternLocaleText(langCapture, false) ?? "未知";
                locale[traderId + " Description"] = LeafTraderLoad.GetLeafLanternLocaleText(langCapture, true) ?? "只有无尽的杂音在回响。";
                return locale;
            });
        }
    }
}

/// <summary>
/// 2型血清条件刷点（Leaf.txt 12-04：q232 完成后，中心区图书馆地板上出现 LambsBane.serum_2）。
/// 挂点 GenerateLocationAndLoot 后缀：地图 ∈ sandbox 三图 且 q232 Success 且 q233 未 Success
/// 且身上没有任一血清 → 注入固定坐标 ForcePos 刷点；否则原样返回。
/// </summary>
public class LeafSerumSpawnPatch : AbstractPatch
{
    public LeafSerumSpawnPatch() : base("leaf.serum.spawn")
    {
    }

    private static readonly HashSet<string> SandboxMaps = new(StringComparer.OrdinalIgnoreCase)
    {
        "sandbox", "sandbox_start", "sandbox_high"
    };

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(LocationLifecycleService).GetMethod("GenerateLocationAndLoot", new[]
        {
            typeof(MongoId),
            typeof(string),
            typeof(bool)
        });
    }

    [PatchPostfix]
    private static void Postfix(LocationBase __result, string name, MongoId sessionId)
    {
        try
        {
            if (__result?.Loot == null)
            {
                return;
            }
            PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionId);
            if (pmc == null)
            {
                return;
            }

            // v2.6.4：任务物品父类（QuestItem）不再由客户端 CompletableItems 抑制刷新，
            // 改为服务端生成战利品后按“已获得”过滤：先收敛隐藏任务状态，再移除已持有/已完成目标的刷点。
            LeafQuestSync.Converge(pmc);
            FilterAcquiredLeafSpawns(__result, pmc, name);

            // 2型血清自己的条件注入仍只处理中心区三图
            if (!SandboxMaps.Contains(name) || pmc.Quests == null)
            {
                return;
            }

            // q232 完成 且 章节二阶段4尚未完成 才刷（阶段4完成后停刷）
            int s232 = GetQuestStatus(pmc, LeafTraderLoad.Quest232Id);
            int sStage4 = GetQuestStatus(pmc, LeafTraderLoad.Chapter2Stage4QuestId);
            if (s232 < (int)QuestStatusEnum.Success || sStage4 >= (int)QuestStatusEnum.Success)
            {
                return;
            }

            // 身上（背包+任务栏）已有2型血清则不刷；破碎者的遗产不影响刷点
            if (HasItem(pmc, LeafTraderLoad.SerumType2Tpl))
            {
                return;
            }

            AddForcedSpawn(__result, LeafTraderLoad.SerumType2Tpl, 57.35371f, 24.24042f, 170.3945f);
            LeafTraderLoad.Logger?.Info("[Leaf] 2型血清刷点已注入（中心区图书馆）");
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] LeafSerumSpawnPatch.Postfix error: " + e.Message);
        }
    }

    private static bool HasItem(PmcData pmc, string tpl)
    {
        return pmc.Inventory?.Items != null
            && pmc.Inventory.Items.Any(i => (string)i.Template == tpl);
    }

    private static readonly string[] RelicSpawnTpls =
    {
        LeafTraderLoad.LeafRelicEyeTpl,
        LeafTraderLoad.LeafRelicHeartTpl,
        LeafTraderLoad.LeafRelicTearTpl,
        LeafTraderLoad.LeafRelicScaleTpl,
        LeafTraderLoad.LeafRelicHornTpl
    };

    private static int GetProfileVar(PmcData pmc, string id)
    {
        if (pmc.Variables != null && pmc.Variables.TryGetValue(new MongoId(id), out int value))
        {
            return value;
        }
        return 0;
    }

    /// <summary>
    /// v2.6.6：剥掉已获得目标的固定刷点。
    /// 五信物：库存持有，或已合成/交出破碎者的遗产（旧档迁移兜底，避免已消耗信物重新刷出）；
    /// 4型血清：阶段7 Success 或库存持有。2型血清沿用下方既有门控。
    /// </summary>
    private static void FilterAcquiredLeafSpawns(LocationBase locationBase, PmcData pmc, string mapName)
    {
        HashSet<string> blocked = new HashSet<string>();
        bool relicLegacyDone = HasItem(pmc, LeafTraderLoad.SerumLegacyTpl)
            || GetProfileVar(pmc, "65a00000000000000000f094") == 1;
        foreach (string tpl in RelicSpawnTpls)
        {
            if (relicLegacyDone || HasItem(pmc, tpl))
            {
                blocked.Add(tpl);
            }
        }
        if (GetQuestStatus(pmc, LeafTraderLoad.Stage7QuestId) >= (int)QuestStatusEnum.Success
            || HasItem(pmc, LeafTraderLoad.Serum4Tpl))
        {
            blocked.Add(LeafTraderLoad.Serum4Tpl);
        }
        if (blocked.Count == 0)
        {
            return;
        }

        List<SpawnpointTemplate> loot = locationBase.Loot?.ToList() ?? new List<SpawnpointTemplate>();
        int removed = loot.RemoveAll(sp => sp?.Items != null
            && sp.Items.Any(it => it != null && blocked.Contains((string)it.Template)));
        if (removed > 0)
        {
            locationBase.Loot = loot;
            LeafTraderLoad.Logger?.Info("[Leaf] 已获得的任务物品刷点已过滤: map=" + mapName
                + ", removed=" + removed + ", blocked=" + string.Join(",", blocked));
        }
    }

    private static int GetQuestStatus(PmcData pmc, string id)
    {
        foreach (QuestStatus q in pmc.Quests)
        {
            if ((string)q.QId == id)
            {
                return (int)q.Status;
            }
        }
        return 0;
    }

    /// <summary>固定坐标刷点（LocationBase.Loot = IEnumerable&lt;SpawnpointTemplate&gt;，整体替换为新列表）</summary>
    private static void AddForcedSpawn(LocationBase locationBase, string tpl, float x, float y, float z)
    {
        MongoId newItemId = new MongoId();
        var newTpl = new SpawnpointTemplate
        {
            Id = "leaf_force_serum2",
            IsContainer = false,
            UseGravity = false,
            RandomRotation = false,
            Position = new Vector3(x, y, z),
            Rotation = new Vector3(0, 0, 0),
            IsAlwaysSpawn = true,
            IsGroupPosition = false,
            GroupPositions = new List<GroupPosition>(),
            Root = (string)newItemId,
            Items = new List<SptLootItem>
            {
                new SptLootItem
                {
                    Id = newItemId,
                    Template = new MongoId(tpl),
                    Upd = new Upd { StackObjectsCount = 1.0 }
                }
            }
        };
        List<SpawnpointTemplate> loot = locationBase.Loot?.ToList() ?? new List<SpawnpointTemplate>();
        loot.Add(newTpl);
        locationBase.Loot = loot;
    }
}
