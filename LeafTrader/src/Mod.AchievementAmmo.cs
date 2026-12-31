using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace LeafTrader;

/// <summary>
/// 成就奖励子弹（自定义材质）。
/// 做法对齐 Aster 的 .50 AE Irina 成功经验：
///   1) 不能直接改原版 M993 bundle：重打包时生成全新 CAB 名、重定向 Mesh/贴图流引用，_diff 主色贴图改为内嵌 512×512 DXT5（带花纹 alpha），材质/网格/UV 不动；
///   2) bundle 用独有的外部文件名（leaf_knight_762x51.bundle），并在 bundles.json 登记依赖；
///   3) 克隆基底子弹模板，Prefab.Path 指向该独有 bundle，属性/文案写入 items_trader.json；
///   4) 加入跳蚤黑名单 + 随机战利品排除，不污染原版掉落。
/// </summary>
public partial class LeafTraderLoad
{
    /// <summary>骑士：7.62x51mm M993 基底；f0a9 未被任何现有 Leaf/原版模板占用</summary>
    internal const string KnightAmmoTpl = LeafIdPrefix + "0a9";
    internal const string KnightAmmoBaseTpl = "5efb0c1bd79ff02a1f5e68d9"; // 7.62x51mm M993
    private const string KnightAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string KnightAmmoBundle = "leaf_knight_762x51.bundle";

    /// <summary>烈阳：9x19mm AP 6.3 基底；f0aa 未被任何现有 Leaf/原版模板占用</summary>
    internal const string SunAmmoTpl = LeafIdPrefix + "0aa";
    internal const string SunAmmoBaseTpl = "5c925fa22e221601da359b7b"; // 9x19mm AP 6.3
    private const string SunAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string SunAmmoBundle = "leaf_sun_9x19.bundle";

    /// <summary>零号：12/70 Piranha 基底；f0ab 未被任何现有 Leaf/原版模板占用</summary>
    internal const string ZeroAmmoTpl = LeafIdPrefix + "0ab";
    internal const string ZeroAmmoBaseTpl = "64b8ee384b75259c590fa89b"; // 12/70 Piranha
    private const string ZeroAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string ZeroAmmoBundle = "leaf_zero_12x70.bundle";

    /// <summary>繁花雨：5.56x45mm M995 基底；f0ac 未被任何现有 Leaf/原版模板占用</summary>
    internal const string FlowerRainAmmoTpl = LeafIdPrefix + "0ac";
    internal const string FlowerRainAmmoBaseTpl = "59e690b686f7746c9f75e848"; // 5.56x45mm M995
    private const string FlowerRainAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string FlowerRainAmmoBundle = "leaf_flowerrain_556x45.bundle";

    /// <summary>沫染尘：5.45x39mm 7N40 基底；f0ad 未被任何现有 Leaf/原版模板占用</summary>
    internal const string MoRanChenAmmoTpl = LeafIdPrefix + "0ad";
    internal const string MoRanChenAmmoBaseTpl = "61962b617c6c7b169525f168"; // 5.45x39mm 7N40
    private const string MoRanChenAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string MoRanChenAmmoBundle = "leaf_moranchen_545x39.bundle";

    /// <summary>景原：7.62x54mm R SNB gzh 基底；f0ae 未被任何现有 Leaf/原版模板占用</summary>
    internal const string JingYuanAmmoTpl = LeafIdPrefix + "0ae";
    internal const string JingYuanAmmoBaseTpl = "560d61e84bdc2da74d8b4571"; // 7.62x54mm R SNB gzh
    private const string JingYuanAmmoParentId = "5485a8684bdc2da71d8b4567"; // Ammo
    internal const string JingYuanAmmoBundle = "leaf_jingyuan_762x54r.bundle";

    /// <summary>当前已接入的成就奖励子弹模板（同步加入战利品/跳蚤黑名单）</summary>
    internal static readonly string[] LeafAchievementAmmoTpls =
    {
        KnightAmmoTpl,
        SunAmmoTpl,
        ZeroAmmoTpl,
        FlowerRainAmmoTpl,
        MoRanChenAmmoTpl,
        JingYuanAmmoTpl,
    };

    /// <summary>成就子弹模板 → 原版基底子弹模板（手册补登时按基底所在分类归档）</summary>
    internal static string? LeafAchievementAmmoBaseTpl(string tpl)
    {
        if (tpl == KnightAmmoTpl) return KnightAmmoBaseTpl;
        if (tpl == SunAmmoTpl) return SunAmmoBaseTpl;
        if (tpl == ZeroAmmoTpl) return ZeroAmmoBaseTpl;
        if (tpl == FlowerRainAmmoTpl) return FlowerRainAmmoBaseTpl;
        if (tpl == MoRanChenAmmoTpl) return MoRanChenAmmoBaseTpl;
        if (tpl == JingYuanAmmoTpl) return JingYuanAmmoBaseTpl;
        return null;
    }

    private void CreateLeafAchievementAmmoItems()
    {
        CreateKnightAmmo();
        CreateSunAmmo();
        CreateZeroAmmo();
        CreateFlowerRainAmmo();
        CreateMoRanChenAmmo();
        CreateJingYuanAmmo();
    }

    private void CreateKnightAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(KnightAmmoBaseTpl),
                NewId = new MongoId(KnightAmmoTpl),
                ParentId = new MongoId(KnightAmmoParentId),
                NewItemName = "item_ammo_762x51_knight_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(KnightAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“骑士”",
                        ShortName = "“骑士”",
                        Description = "以银白甲胄铸就的子弹，承载着一位独行骑士的决意。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 骑士子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(KnightAmmoBaseTpl, KnightAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(KnightAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = KnightAmmoBundle;
                // Leaf.txt 默认数值（其余属性保持 M993 原样）：
                // 伤害 95 / 穿甲 68 / 后坐力 -5（AmmoRec -5）/ 发热 +10（基底 1.5 → 11.5）
                item.Properties.Damage = 95.0;
                item.Properties.PenetrationPower = 68;
                item.Properties.AmmoRec = -5;
                item.Properties.HeatFactor = 11.5;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲/后坐力/发热，改完重启生效）
            ApplyLeafItemPropsOverrides(KnightAmmoTpl);

            // 把新子弹加进所有原本接受 M993 的枪膛/弹匣过滤表，否则无法装填
            int patched = PatchAmmoFiltersAccepting(KnightAmmoBaseTpl, KnightAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 骑士 " + KnightAmmoTpl + " (prefab " + KnightAmmoBundle + ", 过滤表新增 " + patched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateKnightAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateSunAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(SunAmmoBaseTpl),
                NewId = new MongoId(SunAmmoTpl),
                ParentId = new MongoId(SunAmmoParentId),
                NewItemName = "item_ammo_9x19_sun_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(SunAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“烈阳”",
                        ShortName = "“烈阳”",
                        Description = "用血与火铸就的子弹，承载着无数反抗者的牺牲。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 烈阳子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(SunAmmoBaseTpl, SunAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(SunAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = SunAmmoBundle;
                // Leaf.txt 数值（其余属性保持 9x19mm AP 6.3 原样）：伤害 75 / 穿甲 58
                item.Properties.Damage = 75.0;
                item.Properties.PenetrationPower = 58;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲等，改完重启生效）
            ApplyLeafItemPropsOverrides(SunAmmoTpl);

            // 把新子弹加进所有原本接受 9x19mm AP 6.3 的枪膛/弹匣过滤表，否则无法装填
            int patched = PatchAmmoFiltersAccepting(SunAmmoBaseTpl, SunAmmoTpl);
            // Leaf.txt 扩展：烈阳兼容所有冲锋枪与手枪（沙漠之鹰系列除外）
            int smgPistolPatched = PatchSmgPistolsAccepting(SunAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 烈阳 " + SunAmmoTpl + " (prefab " + SunAmmoBundle + ", 过滤表新增 " + patched + " 处, 冲锋枪/手枪新增 " + smgPistolPatched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateSunAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateZeroAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(ZeroAmmoBaseTpl),
                NewId = new MongoId(ZeroAmmoTpl),
                ParentId = new MongoId(ZeroAmmoParentId),
                NewItemName = "item_ammo_12x70_zero_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(ZeroAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“零号”",
                        ShortName = "“零号”",
                        Description = "以破碎的星辰铸就的子弹，遗失了它所携带的一切回忆。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 零号子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(ZeroAmmoBaseTpl, ZeroAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(ZeroAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = ZeroAmmoBundle;
                // Leaf.txt 数值（其余属性保持 12/70 Piranha 原样）：穿甲 49
                item.Properties.PenetrationPower = 49;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲等，改完重启生效）
            ApplyLeafItemPropsOverrides(ZeroAmmoTpl);

            // 把新子弹加进所有原本接受 12/70 Piranha 的枪膛/弹匣过滤表，否则无法装填
            int patched = PatchAmmoFiltersAccepting(ZeroAmmoBaseTpl, ZeroAmmoTpl);
            // Leaf.txt 扩展：零号兼容所有霰弹枪
            int shotgunPatched = PatchShotgunsAccepting(ZeroAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 零号 " + ZeroAmmoTpl + " (prefab " + ZeroAmmoBundle + ", 过滤表新增 " + patched + " 处, 霰弹枪新增 " + shotgunPatched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateZeroAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateFlowerRainAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(FlowerRainAmmoBaseTpl),
                NewId = new MongoId(FlowerRainAmmoTpl),
                ParentId = new MongoId(FlowerRainAmmoParentId),
                NewItemName = "item_ammo_556x45_flowerrain_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(FlowerRainAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“繁花雨”",
                        ShortName = "“繁花雨”",
                        Description = "抬头看吧，漫天花雨中，注定有一颗星辰会独属于你。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 繁花雨子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(FlowerRainAmmoBaseTpl, FlowerRainAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(FlowerRainAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = FlowerRainAmmoBundle;
                // Leaf.txt 数值（其余属性保持 5.56x45mm M995 原样）：伤害 70 / 穿甲 65
                item.Properties.Damage = 70.0;
                item.Properties.PenetrationPower = 65;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲等，改完重启生效）
            ApplyLeafItemPropsOverrides(FlowerRainAmmoTpl);

            // 把新子弹加进所有原本接受 M995 的枪膛/弹匣过滤表，否则无法装填
            int patched = PatchAmmoFiltersAccepting(FlowerRainAmmoBaseTpl, FlowerRainAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 繁花雨 " + FlowerRainAmmoTpl + " (prefab " + FlowerRainAmmoBundle + ", 过滤表新增 " + patched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateFlowerRainAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateMoRanChenAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(MoRanChenAmmoBaseTpl),
                NewId = new MongoId(MoRanChenAmmoTpl),
                ParentId = new MongoId(MoRanChenAmmoParentId),
                NewItemName = "item_ammo_545x39_moranchen_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(MoRanChenAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“沫染尘”",
                        ShortName = "“沫染尘”",
                        Description = "你再也无法逃离她了。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 沫染尘子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(MoRanChenAmmoBaseTpl, MoRanChenAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(MoRanChenAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = MoRanChenAmmoBundle;
                // Leaf.txt 数值（其余属性保持 5.45x39mm 7N40 原样）：伤害 80 / 穿甲 68
                item.Properties.Damage = 80.0;
                item.Properties.PenetrationPower = 68;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲等，改完重启生效）
            ApplyLeafItemPropsOverrides(MoRanChenAmmoTpl);

            // 把新子弹加进所有原本接受 7N40 的枪膛/弹匣过滤表，否则无法装填
            int patched = PatchAmmoFiltersAccepting(MoRanChenAmmoBaseTpl, MoRanChenAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 沫染尘 " + MoRanChenAmmoTpl + " (prefab " + MoRanChenAmmoBundle + ", 过滤表新增 " + patched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateMoRanChenAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateJingYuanAmmo()
    {
        try
        {
            CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
            {
                ItemTplToClone = new MongoId(JingYuanAmmoBaseTpl),
                NewId = new MongoId(JingYuanAmmoTpl),
                ParentId = new MongoId(JingYuanAmmoParentId),
                NewItemName = "item_ammo_762x54r_jingyuan_leaf",
                AddToHandbook = false,
                AddToFleaPriceDb = false,
                AddToWeaponShelf = false,
                Locales = LeafItemLocales(JingYuanAmmoTpl, new Dictionary<string, LocaleDetails>
                {
                    ["ch"] = new LocaleDetails
                    {
                        Name = "“景原”",
                        ShortName = "“景原”",
                        Description = "以群星铸就的子弹，上面刻下了无数姓名，你隐隐能窥见其中的一角。"
                    }
                })
            }, null);

            if (!result.Success)
            {
                _logger.Error("[Leaf] 景原子弹创建失败: " + string.Join("; ", result.Errors));
                return;
            }

            // 克隆会丢失重量/堆叠等值类型属性，先从基底还原
            FixLeafClobberedProps(JingYuanAmmoBaseTpl, JingYuanAmmoTpl);

            if (_templateTable.Items.TryGetValue(new MongoId(JingYuanAmmoTpl), out TemplateItem? item) && item.Properties != null)
            {
                // 唯一材质路径：只指向 Leaf 自己的 bundle，绝不覆盖/复用原版或别家 bundle
                item.Properties.Prefab.Path = JingYuanAmmoBundle;
                // Leaf.txt 数值（其余属性保持 7.62x54mm R SNB gzh 原样）：伤害 445 / 穿甲 97
                item.Properties.Damage = 445.0;
                item.Properties.PenetrationPower = 97;
                item.Properties.CanSellOnRagfair = false;
            }

            // items_trader.json 的 props 覆盖（可改伤害/穿甲等，改完重启生效）
            ApplyLeafItemPropsOverrides(JingYuanAmmoTpl);

            // 原本接受 SNB gzh 的枪械/弹匣过滤表补上新模板
            int patched = PatchAmmoFiltersAccepting(JingYuanAmmoBaseTpl, JingYuanAmmoTpl);
            // Leaf.txt 特例：除原本适配的枪械外，所有栓动式步枪（含其弹匣）也都可以用景原
            int boltPatched = PatchBoltActionRiflesAccepting(JingYuanAmmoTpl);

            string createdMsg = "[Leaf] 成就子弹已创建: 景原 " + JingYuanAmmoTpl + " (prefab " + JingYuanAmmoBundle + ", 过滤表新增 " + patched + " 处, 栓动步枪/弹匣新增 " + boltPatched + " 处)";
            ItemCreated(createdMsg);
            _logger.Info(createdMsg);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] CreateJingYuanAmmo 异常: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>把成就奖励子弹加入跳蚤市场自定义黑名单（对齐 Aster EnforceAsterRagfairBlacklist）</summary>
    private void EnforceLeafRagfairBlacklist()
    {
        try
        {
            var custom = _ragfairConfig?.Dynamic?.Blacklist?.Custom;
            if (custom == null)
            {
                _logger.Warning("[Leaf] 跳蚤黑名单不可用，跳过成就子弹注入");
                return;
            }
            int added = 0;
            foreach (string tpl in LeafAchievementAmmoTpls)
            {
                MongoId id = new MongoId(tpl);
                if (!custom.Contains(id))
                {
                    custom.Add(id);
                    added++;
                }
            }
            _logger.Info("[Leaf] 跳蚤黑名单: 成就子弹新增 " + added + " 项");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] EnforceLeafRagfairBlacklist 异常: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 遍历模板表，把所有原本允许基底子弹的槽位/枪膛/弹匣过滤表补上新模板 ID。
    /// 这样 7.62x51 的全部枪械与弹匣都能识别“骑士”，不用逐个手写。
    /// </summary>
    private int PatchAmmoFiltersAccepting(string baseTpl, string newTpl)
    {
        MongoId baseId = new MongoId(baseTpl);
        MongoId newId = new MongoId(newTpl);
        int changed = 0;
        foreach (KeyValuePair<MongoId, TemplateItem> kv in _templateTable.Items)
        {
            TemplateItemProperties? props = kv.Value?.Properties;
            if (props == null)
            {
                continue;
            }
            changed += PatchSlotGroup(props.Slots, baseId, newId);
            changed += PatchSlotGroup(props.Cartridges, baseId, newId);
            changed += PatchSlotGroup(props.Chambers, baseId, newId);
        }
        return changed;
    }

    private static int PatchSlotGroup(IEnumerable<Slot>? slots, MongoId baseId, MongoId newId)
    {
        if (slots == null)
        {
            return 0;
        }
        int changed = 0;
        foreach (Slot slot in slots)
        {
            var filters = slot?.Properties?.Filters;
            if (filters == null)
            {
                continue;
            }
            foreach (SlotFilter filter in filters)
            {
                if (filter?.Filter == null)
                {
                    continue;
                }
                if (filter.Filter.Contains(baseId) && !filter.Filter.Contains(newId))
                {
                    filter.Filter.Add(newId);
                    changed++;
                }
            }
        }
        return changed;
    }

    private const string Toz106WeaponTpl = "5a38e6bac4a2826c6e06d79b"; // TOZ-106 20g：用户指定不给景原

    /// <summary>
    /// Leaf.txt 景原特例：除了原本适配 7.62x54R SNB gzh 的枪械外，所有栓动式步枪也都可以使用；
    /// 但按用户最终确认排除 TOZ-106（20g 霰弹枪）。
    /// 直接给全表 BoltAction=true 的步枪枪膛 / 内置弹匣补景原模板，并给它们可用的可拆卸弹匣补模板。
    /// </summary>
    private int PatchBoltActionRiflesAccepting(string newTpl)
    {
        MongoId newId = new MongoId(newTpl);
        MongoId toz106Id = new MongoId(Toz106WeaponTpl);
        int changed = 0;
        HashSet<MongoId> candidateMags = new HashSet<MongoId>();
        foreach (KeyValuePair<MongoId, TemplateItem> kv in _templateTable.Items)
        {
            TemplateItemProperties? props = kv.Value?.Properties;
            if (props == null || props.BoltAction != true || kv.Key == toz106Id)
            {
                continue;
            }
            changed += PatchAllFilterSlots(props.Chambers, newId);
            changed += PatchAllFilterSlots(props.Cartridges, newId);
            if (props.Slots == null)
            {
                continue;
            }
            foreach (Slot slot in props.Slots)
            {
                if (!string.Equals(slot?.Name, "mod_magazine", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var filters = slot?.Properties?.Filters;
                if (filters == null)
                {
                    continue;
                }
                foreach (SlotFilter filter in filters)
                {
                    if (filter?.Filter == null)
                    {
                        continue;
                    }
                    foreach (MongoId magId in filter.Filter)
                    {
                        candidateMags.Add(magId);
                    }
                }
            }
        }
        foreach (MongoId magId in candidateMags)
        {
            if (!_templateTable.Items.TryGetValue(magId, out TemplateItem? mag) || mag?.Properties == null)
            {
                continue;
            }
            changed += PatchAllFilterSlots(mag.Properties.Cartridges, newId);
            changed += PatchAllFilterSlots(mag.Properties.Chambers, newId);
        }
        return changed;
    }

    private static bool IsActualWeapon(TemplateItem? item)
    {
        return !string.IsNullOrEmpty(item?.Name)
            && item.Name.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Leaf.txt 特例：烈阳兼容所有冲锋枪和手枪（沙漠之鹰系列除外）。
    /// 给命中武器的枪膛/内置弹匣补模板，并给它们可用的可拆卸弹匣补模板。
    /// </summary>
    private int PatchSmgPistolsAccepting(string newTpl)
    {
        return PatchWeaponSetAccepting(newTpl, (item, props) =>
        {
            bool isSmgOrPistol = string.Equals(props.WeapClass, "smg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(props.WeapClass, "pistol", StringComparison.OrdinalIgnoreCase);
            if (!isSmgOrPistol)
            {
                return false;
            }
            return item.Name?.Contains("desert_eagle", StringComparison.OrdinalIgnoreCase) != true;
        });
    }

    /// <summary>
    /// Leaf.txt 特例：零号兼容所有霰弹枪。
    /// </summary>
    private int PatchShotgunsAccepting(string newTpl)
    {
        return PatchWeaponSetAccepting(newTpl,
            (item, props) => string.Equals(props.WeapClass, "shotgun", StringComparison.OrdinalIgnoreCase));
    }

    private int PatchWeaponSetAccepting(string newTpl, Func<TemplateItem, TemplateItemProperties, bool> predicate)
    {
        MongoId newId = new MongoId(newTpl);
        int changed = 0;
        HashSet<MongoId> candidateMags = new HashSet<MongoId>();
        foreach (KeyValuePair<MongoId, TemplateItem> kv in _templateTable.Items)
        {
            TemplateItem? item = kv.Value;
            TemplateItemProperties? props = item?.Properties;
            if (props == null || !IsActualWeapon(item) || !predicate(item!, props))
            {
                continue;
            }
            changed += PatchAllFilterSlots(props.Chambers, newId);
            changed += PatchAllFilterSlots(props.Cartridges, newId);
            if (props.Slots == null)
            {
                continue;
            }
            foreach (Slot slot in props.Slots)
            {
                if (!string.Equals(slot?.Name, "mod_magazine", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var filters = slot?.Properties?.Filters;
                if (filters == null)
                {
                    continue;
                }
                foreach (SlotFilter filter in filters)
                {
                    if (filter?.Filter == null)
                    {
                        continue;
                    }
                    foreach (MongoId magId in filter.Filter)
                    {
                        candidateMags.Add(magId);
                    }
                }
            }
        }
        foreach (MongoId magId in candidateMags)
        {
            if (!_templateTable.Items.TryGetValue(magId, out TemplateItem? mag) || mag?.Properties == null)
            {
                continue;
            }
            changed += PatchAllFilterSlots(mag.Properties.Cartridges, newId);
            changed += PatchAllFilterSlots(mag.Properties.Chambers, newId);
        }
        return changed;
    }

    private static int PatchAllFilterSlots(IEnumerable<Slot>? slots, MongoId newId)
    {
        if (slots == null)
        {
            return 0;
        }
        int changed = 0;
        foreach (Slot slot in slots)
        {
            var filters = slot?.Properties?.Filters;
            if (filters == null)
            {
                continue;
            }
            foreach (SlotFilter filter in filters)
            {
                if (filter?.Filter == null)
                {
                    continue;
                }
                if (!filter.Filter.Contains(newId))
                {
                    filter.Filter.Add(newId);
                    changed++;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// items_trader.json / items_quest.json 的 props 覆盖（对齐 Aster ApplyItemPropsOverrides）。
    /// 键 = TemplateItemProperties 属性名（大小写不敏感），值 = 目标值。
    /// </summary>
    private void ApplyAllLeafItemPropsOverrides()
    {
        if (_itemConfig?.Items == null)
        {
            return;
        }
        int applied = 0;
        foreach (string tpl in _itemConfig.Items.Keys)
        {
            applied += ApplyLeafItemPropsOverrides(tpl);
        }
        if (applied > 0)
        {
            _logger.Info("[Leaf] Item props overrides applied: " + applied + " props");
        }
    }

    private int ApplyLeafItemPropsOverrides(string tpl)
    {
        if (_itemConfig?.Items == null || !_itemConfig.Items.TryGetValue(tpl, out LeafItemLocalesConfig? cfg))
        {
            return 0;
        }
        Dictionary<string, object?>? props = cfg?.Props;
        if (props == null || props.Count == 0)
        {
            return 0;
        }
        if (!_templateTable.Items.TryGetValue(new MongoId(tpl), out TemplateItem? item) || item.Properties == null)
        {
            _logger.Warning("[Leaf] props 覆盖跳过（模板不存在）: " + tpl);
            return 0;
        }
        var propMap = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyInfo pi in typeof(TemplateItemProperties).GetProperties())
        {
            propMap[pi.Name] = pi;
        }
        int applied = 0;
        foreach (KeyValuePair<string, object?> pkv in props)
        {
            if (!propMap.TryGetValue(pkv.Key, out PropertyInfo? pi))
            {
                _logger.Warning("[Leaf] props 未知属性（已跳过）: " + tpl + "." + pkv.Key);
                continue;
            }
            try
            {
                object? value = pkv.Value is JsonElement je
                    ? ConvertJsonElement(pi.PropertyType, je)
                    : (pkv.Value == null ? null : Convert.ChangeType(pkv.Value, Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType));
                pi.SetValue(item.Properties, value);
                applied++;
            }
            catch (Exception ex)
            {
                _logger.Warning("[Leaf] props 赋值失败: " + tpl + "." + pkv.Key + " -> " + ex.Message);
            }
        }
        if (applied > 0 && tpl == KnightAmmoTpl)
        {
            _logger.Info("[Leaf] 骑士子弹最终属性: 伤害 " + item.Properties.Damage + " / 穿甲 " + item.Properties.PenetrationPower
                + " / 后坐力 " + item.Properties.AmmoRec + " / 发热 " + item.Properties.HeatFactor);
        }
        else if (applied > 0 && tpl == SunAmmoTpl)
        {
            _logger.Info("[Leaf] 烈阳子弹最终属性: 伤害 " + item.Properties.Damage + " / 穿甲 " + item.Properties.PenetrationPower
                + " / 后坐力 " + item.Properties.AmmoRec + " / 发热 " + item.Properties.HeatFactor);
        }
        else if (applied > 0 && tpl == ZeroAmmoTpl)
        {
            _logger.Info("[Leaf] 零号子弹最终属性: 伤害 " + item.Properties.Damage + " / 穿甲 " + item.Properties.PenetrationPower
                + " / 弹丸数 " + item.Properties.BuckshotBullets + " / 堆叠 " + item.Properties.StackMaxSize);
        }
        else if (applied > 0 && tpl == FlowerRainAmmoTpl)
        {
            _logger.Info("[Leaf] 繁花雨子弹最终属性: 伤害 " + item.Properties.Damage + " / 穿甲 " + item.Properties.PenetrationPower
                + " / 后坐力 " + item.Properties.AmmoRec + " / 发热 " + item.Properties.HeatFactor);
        }
        else if (applied > 0 && tpl == MoRanChenAmmoTpl)
        {
            _logger.Info("[Leaf] 沫染尘子弹最终属性: 伤害 " + item.Properties.Damage + " / 穿甲 " + item.Properties.PenetrationPower
                + " / 后坐力 " + item.Properties.AmmoRec + " / 发热 " + item.Properties.HeatFactor);
        }
        return applied;
    }

    private static object? ConvertJsonElement(Type targetType, JsonElement el)
    {
        Type t = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (t == typeof(double)) return el.GetDouble();
            if (t == typeof(float)) return (float)el.GetDouble();
            if (t == typeof(int)) return el.GetInt32();
            if (t == typeof(long)) return el.GetInt64();
            if (t == typeof(short)) return (short)el.GetInt32();
            if (t == typeof(ushort)) return (ushort)el.GetInt32();
            if (t == typeof(byte)) return (byte)el.GetInt32();
            if (t == typeof(sbyte)) return (sbyte)el.GetInt32();
            if (t == typeof(uint)) return (uint)el.GetInt64();
            if (t == typeof(ulong)) return el.GetUInt64();
            return el.GetDouble();
        }
        if (el.ValueKind == JsonValueKind.True)
        {
            return t == typeof(bool) ? true : throw new Exception("布尔值不能赋给 " + t.Name);
        }
        if (el.ValueKind == JsonValueKind.False)
        {
            return t == typeof(bool) ? false : throw new Exception("布尔值不能赋给 " + t.Name);
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? "";
            if (t == typeof(string)) return s;
            if (t == typeof(bool)) return bool.Parse(s);
            if (t == typeof(int)) return int.Parse(s);
            if (t == typeof(double)) return double.Parse(s);
            if (t.IsEnum) return Enum.Parse(t, s);
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            if (t == typeof(string)) return el.EnumerateArray().Select(x => x.GetString() ?? "").FirstOrDefault() ?? "";
            if (t == typeof(HashSet<string>)) return el.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet();
            if (t == typeof(List<string>)) return el.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
            if (t == typeof(string[])) return el.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            return JsonSerializer.Deserialize(el.GetRawText(), targetType);
        }
        throw new Exception("无法将 " + el.ValueKind + " 转换为 " + t.Name);
    }
}