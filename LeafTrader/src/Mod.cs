using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Server.Core.Utils.Json;
using HarmonyLib;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// Leaf 商人服务端插件（SPT 5.0）。
/// 基准参照 Aster：注册商人 + 三语 locale + 档案默认解锁补丁。
/// Leaf 不提供任务、对话图、修理、保险、寄卖；唯一功能 = 以 100% 收购价收购玩家物品。
/// </summary>
[Injectable(InjectionType.Singleton, 100000)]
public partial class LeafTraderLoad : IOnLoad
{
    /// <summary>Leaf 商人 MongoId（65a 空闲段，已对 Aster 全部源码与数据扫描确认未占用）</summary>
    public const string TraderId = "65a0000000000000000000e9";

    /// <summary>Leaf 主对话元素 Id（65a 空闲段，已扫描确认未占用）</summary>
    public const string MainDialogueId = "65a0000000000000000000ea";

    // ---- 访问对话（闲聊）动态 id 段：0f8 起按行分配，每行 3 个（台词行 / 字幕 / 动作）----
    // 对话内容不写死在代码里：默认读 data/chat_config.json（节点图，格式同 Aster 的 dialogs_config.json），
    // 文件缺失 -> 自动写出默认模板；内容写错 -> 日志逐条报错并回退内置默认脚本，保证访问永远能进。
    /// <summary>动态 id 起始序号 0x0f8（0e9 商人 / 0ea 对话元素已占用）</summary>
    private const int VisitIdFirst = 0x0F8;

    /// <summary>动态 id 上限 0x0fff（再大就会变成 4 位十六进制，id 长度不合法）</summary>
    private const int VisitIdLast = 0x0FFF;

    /// <summary>动态 id 前缀（21 字符，后接 3 位十六进制序号，共 24 字符）</summary>
    private const string VisitIdPrefix = "65a000000000000000000";

    private static readonly string[] DialogueLangs =
    {
        "ch", "cz", "en", "fr", "ge", "hu", "it", "jp", "kr", "pl",
        "po", "sk", "es", "es-mx", "tu", "ru", "ro", "vi", "in", "th"
    };

    private readonly ISptLogger<LeafTraderLoad> _logger;
    private readonly ModHelper _modHelper;
    private readonly ImageRouter _imageRouter;
    private readonly TradersTable _tradersTable;
    private readonly TemplateTable _templateTable;
    private readonly LocaleTable _localeTable;
    private readonly ICloner _cloner;
    private readonly ProfileHelper _profileHelper;
    private readonly CustomItemService _customItemService;
    private readonly CustomQuestService _customQuestService;
    private readonly GlobalTable _globalTable;
    private readonly LocationTable _locationTable;
    private readonly HideoutTable _hideoutTable;
    private readonly SPTarkov.Server.Core.Utils.HttpResponseUtil _httpResponseUtil;
    private readonly SPTarkov.Server.Core.Utils.JsonUtil _jsonUtil;
    private readonly MailSendService _mailSendService;
    private readonly RagfairConfig _ragfairConfig;
    private readonly TraderConfig _traderConfig;
    private readonly EventOutputHolder _eventOutputHolder;
    /// <summary>mod 根目录（OnLoadAsync 里赋值；读 data/chat_config.json 用）</summary>
    private string _modFolder = "";

    // 静态桥接：Harmony 补丁实例里访问 DI 服务，与 Aster 同一做法
    internal static ISptLogger<LeafTraderLoad>? Logger { get; private set; }
    internal static ProfileHelper? ProfileHelper { get; private set; }

    // 12.24：对话占位符（{玩家名}）——登记含占位符的文本，按当前存档昵称原地重写共享对话模板
    internal static readonly List<(TraderDialogElement Element, string Lang, string SId, string Template)> DialogPlaceholderTemplates = new();

    internal static void RegisterDialogPlaceholders(TraderDialogElement element)
    {
        if (element.LocalizationDictionary == null) return;
        var seen = new HashSet<string>();
        foreach (var kv in element.LocalizationDictionary)
        {
            if (kv.Value == null) continue;
            foreach (var l in kv.Value)
            {
                if (string.IsNullOrEmpty(l.Value) || l.Value.IndexOf('{') < 0) continue;
                string key = kv.Key + "|" + (string)l.Key;
                if (!seen.Add(key)) continue;
                DialogPlaceholderTemplates.Add((element, kv.Key, (string)l.Key, l.Value));
            }
        }
    }

    internal static void ApplyDialogPlaceholders(PmcData? pmc)
    {
        if (pmc == null || DialogPlaceholderTemplates.Count == 0) return;
        try
        {
            string nick = pmc.Info?.Nickname ?? "";
            if (string.IsNullOrEmpty(nick)) nick = "你";
            foreach (var t in DialogPlaceholderTemplates)
            {
                if (t.Element.LocalizationDictionary == null || !t.Element.LocalizationDictionary.TryGetValue(t.Lang, out var dict)) continue;
                dict[new MongoId(t.SId)] = t.Template.Replace("{玩家名}", nick);
            }
        }
        catch (Exception ex)
        {
            Logger?.Warning("[Leaf] ApplyDialogPlaceholders error: " + ex.Message);
        }
    }
    internal static TemplateTable? TemplateTable { get; private set; }
    internal static TradersTable? Traders { get; private set; }
    internal static LocaleTable? LocaleTable { get; private set; }
    internal static MailSendService? MailSendService { get; private set; }
    /// <summary>2026-12-27：任务事件响应缓存（章节笔记增量 NewQuestNotes 走这里，见 Mod.QuestSync.cs NotifyNewQuestNote）</summary>
    internal static EventOutputHolder? EventOutputs { get; private set; }

    public LeafTraderLoad(
        ISptLogger<LeafTraderLoad> logger,
        ModHelper modHelper,
        ImageRouter imageRouter,
        TradersTable tradersTable,
        TemplateTable templateTable,
        LocaleTable localeTable,
        ICloner cloner,
        ProfileHelper profileHelper,
        CustomItemService customItemService,
        CustomQuestService customQuestService,
        GlobalTable globalTable,
        LocationTable locationTable,
        HideoutTable hideoutTable,
        SPTarkov.Server.Core.Utils.HttpResponseUtil httpResponseUtil,
        SPTarkov.Server.Core.Utils.JsonUtil jsonUtil,
        MailSendService mailSendService,
        RagfairConfig ragfairConfig,
        TraderConfig traderConfig,
        EventOutputHolder eventOutputHolder)
    {
        _logger = logger;
        _modHelper = modHelper;
        _imageRouter = imageRouter;
        _tradersTable = tradersTable;
        _templateTable = templateTable;
        _localeTable = localeTable;
        _cloner = cloner;
        _profileHelper = profileHelper;
        _customItemService = customItemService;
        _customQuestService = customQuestService;
        _globalTable = globalTable;
        _locationTable = locationTable;
        _hideoutTable = hideoutTable;
        _httpResponseUtil = httpResponseUtil;
        _jsonUtil = jsonUtil;
        _mailSendService = mailSendService;
        _ragfairConfig = ragfairConfig;
        _traderConfig = traderConfig;
        _eventOutputHolder = eventOutputHolder;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        string modFolder = _modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        _modFolder = modFolder;
        Logger = _logger;
        ProfileHelper = _profileHelper;
        TemplateTable = _templateTable;
        Traders = _tradersTable;
        LocaleTable = _localeTable;
        MailSendService = _mailSendService;
        EventOutputs = _eventOutputHolder;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.Info("[Leaf] LeafTrader v2.5.2 loading, mod folder: " + modFolder);

        // 0. Aster 同款配置层：tasks_config / dialogs_config / items_trader / items_quest / locales
        LoadLeafConfig(modFolder);

        // 1. 读取商人基础数据
        TraderBase baseJson = _modHelper.GetJsonDataFromModFile<TraderBase>("data", "base.json");

        // 2. 头像路由：/files/trader/avatar/Leaf.jpg -> <mod>/data/avatar.jpg
        if (!string.IsNullOrEmpty(baseJson.Avatar))
        {
            _imageRouter.AddRoute(
                baseJson.Avatar.Replace(".jpg", ""),
                IoPath.Combine(modFolder, "data", "avatar.jpg"));
        }

        // 3. 组装 Trader 实例：Leaf 无货架（空 assort）、无任务锁；对话图为最小入口节点
        Trader trader = new Trader
        {
            Base = _cloner.Clone<TraderBase>(baseJson)!,
            Assort = new TraderAssort
            {
                Items = new List<Item>(),
                BarterScheme = new Dictionary<MongoId, List<List<BarterScheme>>>(),
                LoyalLevelItems = new Dictionary<MongoId, int>()
            },
            Dialogue = new Dictionary<string, List<string>?>
            {
                [baseJson.MainDialogue ?? MainDialogueId] = new List<string>()
            },
            QuestAssort = new Dictionary<string, Dictionary<MongoId, MongoId>>
            {
                ["started"] = new Dictionary<MongoId, MongoId>(),
                ["success"] = new Dictionary<MongoId, MongoId>(),
                ["fail"] = new Dictionary<MongoId, MongoId>()
            }
        };

        if (!_tradersTable.TryAdd(baseJson.Id, trader))
        {
            _logger.Warning("[Leaf] Trader already exists, replacing: " + (string)baseJson.Id);
            _tradersTable[baseJson.Id] = trader;
        }
        else
        {
            Detail("[Leaf] Trader registered: " + (string)baseJson.Id);
        }

        // 4. 三语面板文本
        AddLeafLocales(baseJson);

        // 5. 访问对话：内容来自 data/chat_config.json（节点图），代码里只留内置默认脚本做兜底
        RegisterLeafDialogue(modFolder);

        // 5.1 任务图片（data/questimages -> /files/quest/icon/leaf/<文件名>）
        RegisterLeafQuestImages(modFolder);

        // 5.2 访问对话 state 0 注入自动跳转入口（入口注入在任务对话注册里一并完成）
        // v2.3.0：任务对话注册移到 CreateLeafQuestContent 之后——q233 固定交付条件 id 要求任务本体已建好。
        CreateLeafQuestContent();

        // 6.2 v2.3.2：Lantern 无线电台商人（与原版 trader_radio 完全同构的最小 base，q232 无线电对话宿主）
        // v2.6.5：提前到 RegisterLeafQuestDialogues 之前注册，否则 q232 的访问入口注入找不到宿主
        // （会打印“无法注入 ... 访问入口：商人不存在（未实装？）”并跳过该入口）。
        LanternSetup.Register(baseJson, _tradersTable, _cloner);
        LanternSetup.AddLocales(LanternSetup.LanternTraderId);
        RegisterLeafTraderTimers(baseJson);

        RegisterLeafQuestDialogues(modFolder);

        // 6. 读入空货架（保持与 Aster 相同的两步注册顺序）
        TraderAssort assortJson = _modHelper.GetJsonDataFromModFile<TraderAssort>("data", "assort.json");
        _tradersTable[baseJson.Id].Assort = assortJson;
        Detail("[Leaf] Assort applied, offer count: " + assortJson.Items.Count);

        // 6.2.1 v2.5.0：12.17 新增对话图（q236~q248）——仍排在 Lantern 商人注册之后
        RegisterLeafQuestDialogues1217(modFolder);

        // 6.1 寄卖供货（Aster 功能迁移）：配置 + 静态桥接 + 自售商品黑名单
        LeafSupplyAccess.HttpResponder = _httpResponseUtil;
        LeafSupplyAccess.Json = _jsonUtil;
        LeafSupplyConfig.Load(modFolder);
        foreach (Item it in _tradersTable[baseJson.Id].Assort?.Items ?? new List<Item>())
        {
            if (it.ParentId == "hideout")
            {
                LeafSupplyAccess.BaseShopTpls.Add(it.Template);
            }
        }
        Detail("[Leaf] 寄卖黑名单: 货架自售商品 " + LeafSupplyAccess.BaseShopTpls.Count + " 种");

        // 7. 档案默认解锁补丁
        // 7.0.1 v2.3.2：Lantern 恢复全量下发（HideLanternTraderPatch 已删除）——mod 商人客户端本地
        // 无烘焙档案，必须出现在 traderSettings 里客户端才能渲染其无线电对话；base 已做成
        // trader_radio 同构形状，客户端按原版无线电台商人处理，不会渲染成普通商人卡。
        EnablePatch(new EnsureLeafTraderInfoPatch());
        EnablePatch(new LeafDialogPlaceholderPatch());

        // 7.1 任务状态收敛（Aster 同款）：quest/list 前缀 + UpdateQuestState 后缀，捡到字条即开阶段1、点亮章节笔记
        EnablePatch(new LeafQuestListSyncPatch());
        EnablePatch(new LeafQuestStateSyncPatch());
        // 拾取字条时把 auto-start 任务即时落库，避免下一次 quest/list 把它当新任务再宣告一次（二次章节横幅）
        EnablePatch(new LeafCompletableItemStartPatch());

        // 7.2 任务物品死亡保留：字条不随死亡/撤离失败被清（Aster 同款补丁）
        EnablePatch(new LeafQuestItemKeepPatch());

        // v2.6.5：五信物世界刷点档（TAPES + QI=false）不被 SPT RemoveFoundCompletableItems 清理
        EnablePatch(new LeafRelicCompletableSkipPatch());

        // 7.2.1 任务物品栏路由：伊森信物（医疗基底、QI=false）兜底进入任务栏
        EnablePatch(new LeafQuestStashRoutePatch());

        // 7.2.3 v2.4.7 对齐 Aster（ExcludeAsterLootPatch）：Leaf 专属物品进随机战利品池
        // 黑名单——空投/随机容器/合作撤离奖励不刷出，防客户端节点树 "node … is null"
        // 与任务结束后随机冒出自定义物品。
        EnablePatch(new LeafExcludeLootPatch());
        // 7.2.4 成就奖励子弹（自定义材质）加入跳蚤市场自定义黑名单（对齐 Aster EnforceAsterRagfairBlacklist）
        EnforceLeafRagfairBlacklist();

        // 7.2.2 v2.3.0：2型血清条件刷点（q232 完成后中心区图书馆固定坐标出现）
        EnablePatch(new LeafSerumSpawnPatch());

        // 7.3 寄卖供货（Aster 同款）：卖出捕获 + 货架同步 + /leaf-supply/ 路由
        EnablePatch(new LeafSellCapturePatch());
        EnablePatch(new LeafStockDisplayPatch());
        EnablePatch(new LeafSupplyRoutePatch());
        EnablePatch(new LeafSupplyRemovePatch());
        // 成就奖励供货：战后成就同步后缀，按成就 id 兜底注入 supplydata
        EnablePatch(new LeafAchievementRewardPatch());

        sw.Stop();
        _logger.Info("[Leaf] ═══ 载入摘要 ═══");
        _logger.Info($"[Leaf] 配置   quests={_questConfig?.Quests.Count ?? 0} items={_itemConfig?.Items?.Count ?? 0} dialogs={_dialogConfig?.Dialogs?.Count ?? 0} locales={string.Join("/", _localeFiles.Keys)}");
        _logger.Info($"[Leaf] 商人   {(string)baseJson.Id} 货架={assortJson.Items.Count} 寄卖黑名单={LeafSupplyAccess.BaseShopTpls.Count}");
        _logger.Info($"[Leaf] 物品   新建={_nItems} 属性覆盖={_nEnforced} 刷点={_nSpawn}");
        _logger.Info($"[Leaf] 任务   新建={_nQuests}（章节1 8阶段 + 章节2 6阶段 + q211~q249）");
        _logger.Info($"[Leaf] 对话   注册={_nDialogues}（访问 + 211/216/223/225/232/233/235 + 12.17 新增 q236~q248）");
        _logger.Info($"[Leaf] 补丁   已启用={_patchActive}（任何失败会单独打 ERROR）");
        _logger.Info($"[Leaf] ═══ 载入完成 v2.5.2（{sw.ElapsedMilliseconds} ms）═══");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 把 Leaf / Lantern 登记进 TraderConfig.UpdateTime：
    /// SPT 的 TraderHelper.GetTraderUpdateSeconds 和 TraderPurchasePersisterService.RemoveStalePurchasesFromProfiles
    /// 都按这张表找商人；缺失时会刷 "Trader not found" 并导致 Leaf 购买记录无法按刷新周期清理。
    /// 3600 秒与 SPT UpdateTimeDefault 对齐（两者均无货架刷新需求）。
    /// </summary>
    private void RegisterLeafTraderTimers(TraderBase leafBase)
    {
        if (_traderConfig.UpdateTime == null)
            _traderConfig.UpdateTime = new List<UpdateTime>();

        MongoId leafId = leafBase.Id;
        MongoId lanternId = new MongoId(LanternSetup.LanternTraderId);
        _traderConfig.UpdateTime.RemoveAll(u => u != null && (u.TraderId == leafId || u.TraderId == lanternId));
        _traderConfig.UpdateTime.Add(new UpdateTime
        {
            Name = "leaf",
            TraderId = leafId,
            Seconds = new MinMax<int>(3600, 3600)
        });
        _traderConfig.UpdateTime.Add(new UpdateTime
        {
            Name = "lantern",
            TraderId = lanternId,
            Seconds = new MinMax<int>(3600, 3600)
        });
        Detail("[Leaf] 刷新/购买过期时间已登记: Leaf=3600s Lantern=3600s");
    }

    /// <summary>按语言写入商人面板五个标准键：FullName / FirstName / Nickname / Location / Description</summary>
    private void AddLeafLocales(TraderBase baseJson)
    {
        string id = (string)baseJson.Id;

        Dictionary<string, Dictionary<string, string>> texts = new()
        {
            ["ch"] = new Dictionary<string, string>
            {
                ["FullName"] = "Leaf",
                ["FirstName"] = "Leaf",
                ["Nickname"] = "Leaf",
                ["Location"] = _traderTexts.Location ?? "街区",
                ["Description"] = _traderTexts.Description ?? "迷一样的女孩子，身上缠着层层绷带，十分瘦小。"
            }
        };

        // 非中文语言：data/locales/<lang>.json 的 trader 段；缺键回落中文
        foreach (KeyValuePair<string, LeafLocaleFile> kv in _localeFiles)
        {
            Dictionary<string, string> langTexts = new Dictionary<string, string>(texts["ch"]);
            if (kv.Value.Trader != null)
            {
                foreach (KeyValuePair<string, string> t in kv.Value.Trader)
                {
                    if (!string.IsNullOrEmpty(t.Value))
                    {
                        langTexts[t.Key] = t.Value;
                    }
                }
            }
            texts[kv.Key] = langTexts;
        }

        foreach (KeyValuePair<string, LazyLoad<GlobalLocaleDictionary>> item in _localeTable.Global)
        {
            string lang = item.Key;
            if (!texts.TryGetValue(lang, out Dictionary<string, string>? langTexts) || langTexts == null)
            {
                langTexts = texts["ch"];
            }

            item.Value.AddTransformer(locale =>
            {
                if (locale == null)
                {
                    return locale;
                }
                locale[id + " FullName"] = langTexts["FullName"];
                locale[id + " FirstName"] = langTexts["FirstName"];
                locale[id + " Nickname"] = langTexts["Nickname"];
                locale[id + " Location"] = langTexts["Location"];
                locale[id + " Description"] = langTexts["Description"];
                return locale;
            });
        }
    }

    /// <summary>
    /// 注册 Leaf 访问对话（闲聊）：脚本来自 data/dialogs_config.json 的 dialogs.visit 节点图，
    /// 与 Aster 的 dialogs_config.json 同格式、同编译器；文件缺失/写错则回退内置默认闲聊，保证访问永远能进。
    /// </summary>
    private void RegisterLeafDialogue(string modFolder)
    {
        LeafDialogGraph? fromConfig = null;
        if (_dialogConfig?.Dialogs != null)
        {
            fromConfig = _dialogConfig.Dialogs.TryGetValue("visit", out LeafDialogGraph? g) ? g : null;
        }

        if (fromConfig != null && BuildChatDialogue(ToChatGraph(fromConfig), "dialogs_config.json → visit"))
        {
            return;
        }

        if (fromConfig != null)
        {
            _logger.Error("[Leaf] dialogs_config.json 的 visit 未通过校验，本次改用内置默认闲聊（按上面的报错修好该文件后重启服务器即可生效）");
        }

        ChatGraphConfig? fallback = ParseChatGraph(DefaultChatJson, "内置默认脚本");
        if (fallback == null || !BuildChatDialogue(fallback, "内置默认"))
        {
            throw new InvalidOperationException("[Leaf] 内置默认闲聊脚本构建失败（mod 自身问题）");
        }
    }

    /// <summary>dialogs_config 节点图 → 访问对话节点图（同形不同名，直接搬运）</summary>
    private static ChatGraphConfig ToChatGraph(LeafDialogGraph g)
    {
        ChatGraphConfig cfg = new ChatGraphConfig { Start = g.Start };
        cfg.Nodes = new Dictionary<string, ChatNodeConfig>();
        if (g.Nodes != null)
        {
            foreach (KeyValuePair<string, LeafDialogNode> kv in g.Nodes)
            {
                LeafDialogNode n = kv.Value;
                ChatNodeConfig c = new ChatNodeConfig
                {
                    A = n.A,
                    P = n.P,
                    Next = n.Next,
                    Texts = n.Texts
                };
                if (n.Options != null)
                {
                    c.Options = new List<ChatOptionConfig>();
                    foreach (LeafDialogOption o in n.Options)
                    {
                        c.Options.Add(new ChatOptionConfig
                        {
                            P = o.P,
                            Next = o.Next,
                            Quit = o.Quit,
                            Texts = o.Texts
                        });
                    }
                }
                cfg.Nodes[kv.Key] = c;
            }
        }
        return cfg;
    }

    private ChatGraphConfig? ParseChatGraph(string json, string source)
    {
        try
        {
            return JsonSerializer.Deserialize<ChatGraphConfig>(json, ChatJsonOptions);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] " + source + " 解析失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把节点图编译成 TraderDialogElement：BFS 分配状态号（一个节点 = 一个状态），逐节点发射对话行。
    /// 硬校验（失败即返回 false 并逐条写日志）：节点必须有且只有 a/p/options 之一；next 必须指向存在的节点；
    /// start 必须是 a 或 p（开场必须先有台词）；从 start 必须能走到 quit（否则玩家会被困在对话里）。
    /// </summary>
    private bool BuildChatDialogue(ChatGraphConfig graph, string source, string dialogKey = "visit")
    {
        // 兜底：构建过程中任何意外异常都不允许打断服务器启动——返回 false，让上层用内置默认脚本
        try
        {
            return BuildChatDialogueCore(graph, source, dialogKey);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] 访问对话[" + source + "] 构建异常: " + ex.Message);
            return false;
        }
    }

    private bool BuildChatDialogueCore(ChatGraphConfig graph, string source, string dialogKey)
    {
        Dictionary<string, ChatNodeConfig>? nodes = graph.Nodes;
        if (nodes == null || nodes.Count == 0)
        {
            _logger.Error("[Leaf] 访问对话[" + source + "] 缺少 nodes");
            return false;
        }

        string start = graph.Start ?? "";
        List<string> errors = new List<string>();
        if (start.Length == 0)
        {
            errors.Add("缺少 start（入口节点名）");
        }
        else if (!nodes.ContainsKey(start))
        {
            errors.Add("start 指向不存在的节点 \"" + start + "\"");
        }

        foreach (KeyValuePair<string, ChatNodeConfig> kv in nodes)
        {
            string id = kv.Key;
            ChatNodeConfig? n = kv.Value;
            if (n == null)
            {
                errors.Add("节点 \"" + id + "\" 为空");
                continue;
            }

            int kinds = (n.A != null ? 1 : 0) + (n.P != null ? 1 : 0) + (n.Options != null ? 1 : 0);
            if (kinds != 1)
            {
                errors.Add("节点 \"" + id + "\" 必须有且只有 a（Leaf 台词）/ p（玩家台词）/ options（选项组）之一");
                continue;
            }

            if (n.Options != null)
            {
                if (n.Options.Count == 0)
                {
                    errors.Add("节点 \"" + id + "\" 的 options 为空");
                }
                for (int i = 0; i < n.Options.Count; i++)
                {
                    ChatOptionConfig? o = n.Options[i];
                    if (o == null)
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (i + 1) + " 个选项为空");
                        continue;
                    }
                    if (o.Quit)
                    {
                        continue;
                    }
                    if (string.IsNullOrEmpty(o.P))
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (i + 1) + " 个选项缺少 p");
                    }
                    if (string.IsNullOrEmpty(o.Next) || !nodes.ContainsKey(o.Next))
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (i + 1) + " 个选项的 next 指向不存在的节点 \"" + o.Next + "\"");
                    }
                }
            }
            else if (string.IsNullOrEmpty(n.Next) || !nodes.ContainsKey(n.Next))
            {
                errors.Add("节点 \"" + id + "\" 的 next 指向不存在的节点 \"" + n.Next + "\"");
            }
        }

        if (start.Length > 0
            && nodes.TryGetValue(start, out ChatNodeConfig? startNode)
            && startNode != null
            && startNode.A == null
            && startNode.P == null)
        {
            errors.Add("start 节点 \"" + start + "\" 必须是 a 或 p（开场必须先有台词）");
        }

        if (errors.Count > 0)
        {
            foreach (string e in errors)
            {
                _logger.Error("[Leaf] 访问对话[" + source + "] 校验失败: " + e);
            }
            return false;
        }

        // 可达性检查（不可达 = 警告）＋ 必须存在能走到 quit 的路径
        HashSet<string> reachable = new HashSet<string>();
        Stack<string> pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            string id = pending.Pop();
            if (!reachable.Add(id) || !nodes.TryGetValue(id, out ChatNodeConfig? node) || node == null)
            {
                continue;
            }
            if (node.Options != null)
            {
                foreach (ChatOptionConfig o in node.Options)
                {
                    if (o != null && !o.Quit && !string.IsNullOrEmpty(o.Next))
                    {
                        pending.Push(o.Next);
                    }
                }
            }
            else if (!string.IsNullOrEmpty(node.Next))
            {
                pending.Push(node.Next);
            }
        }

        foreach (string id in nodes.Keys)
        {
            if (!reachable.Contains(id))
            {
                _logger.Warning("[Leaf] 访问对话[" + source + "] 节点 \"" + id + "\" 从 start 不可达（孤立节点，不会出现在游戏里）");
            }
        }

        bool hasQuit = false;
        foreach (string id in reachable)
        {
            if (!nodes.TryGetValue(id, out ChatNodeConfig? node) || node?.Options == null)
            {
                continue;
            }
            foreach (ChatOptionConfig o in node.Options)
            {
                if (o != null && o.Quit)
                {
                    hasQuit = true;
                    break;
                }
            }
            if (hasQuit)
            {
                break;
            }
        }
        if (!hasQuit)
        {
            _logger.Error("[Leaf] 访问对话[" + source + "] 校验失败: 从 start 出发没有任何路径能到达 quit 选项（玩家会被困在对话里）");
            return false;
        }

        // 状态号分配：BFS，一个节点一个状态号，start = 0
        Dictionary<string, int> stateOf = new Dictionary<string, int>();
        Queue<string> bfs = new Queue<string>();
        stateOf[start] = 0;
        bfs.Enqueue(start);
        while (bfs.Count > 0)
        {
            ChatNodeConfig node = nodes[bfs.Dequeue()];
            if (node.Options != null)
            {
                foreach (ChatOptionConfig o in node.Options)
                {
                    if (o == null || o.Quit || string.IsNullOrEmpty(o.Next) || stateOf.ContainsKey(o.Next))
                    {
                        continue;
                    }
                    stateOf[o.Next] = stateOf.Count;
                    bfs.Enqueue(o.Next);
                }
            }
            else if (!string.IsNullOrEmpty(node.Next) && !stateOf.ContainsKey(node.Next))
            {
                stateOf[node.Next] = stateOf.Count;
                bfs.Enqueue(node.Next);
            }
        }

        // 发射对话行：每行消耗 3 个 id（台词行 / 字幕 / 动作）
        List<TraderDialogLine> lines = new List<TraderDialogLine>();
        List<ChatLineText> lineTexts = new List<ChatLineText>();
        int nextId = VisitIdFirst;
        string NewId()
        {
            if (nextId > VisitIdLast)
            {
                throw new InvalidOperationException("访问对话 id 段用尽（行数过多），请删减 nodes");
            }
            return VisitIdPrefix + (nextId++).ToString("x3");
        }

        MongoId startLineId = default;
        bool startEmitted = false;
        List<string> stateLog = new List<string>();
        var origins = new Dictionary<MongoId, string>();

        void Emit(string side, string icon, int state, string text, string? origin, Dictionary<string, string>? texts,
            Func<MongoId, TraderDialogAction> action)
        {
            string lineId = NewId();
            string subtitleId = NewId();
            MongoId actionId = new MongoId(NewId());
            lines.Add(new TraderDialogLine
            {
                Id = new MongoId(lineId),
                DialogSide = side,
                IconType = icon,
                ConfirmationKey = null,
                AnimationData = LeafAnim(subtitleId, text),
                Actions = new List<TraderDialogAction> { action(actionId) },
                Trigger = LeafStateTrigger(MainDialogueId, state),
                TraderId = side == "Npc" ? new MongoId(TraderId) : default
            });
            lineTexts.Add(new ChatLineText
            {
                SubtitleId = new MongoId(subtitleId),
                Text = text,
                Texts = texts
            });
            if (!string.IsNullOrEmpty(origin))
            {
                origins[new MongoId(subtitleId)] = origin!;
            }
            if (!startEmitted)
            {
                // 与旧版一致：StartPoints 用开场行的台词行 id（不是字幕 id）
                startLineId = new MongoId(lineId);
                startEmitted = true;
            }
        }

        foreach (KeyValuePair<string, int> pair in stateOf.OrderBy(p => p.Value))
        {
            string nodeId = pair.Key;
            int state = pair.Value;
            ChatNodeConfig node = nodes[nodeId];

            if (node.Options != null)
            {
                for (int oi = 0; oi < node.Options.Count; oi++)
                {
                    ChatOptionConfig o = node.Options[oi];
                    if (o == null)
                    {
                        continue;
                    }
                    string optOrigin = "options." + nodeId + "." + oi;
                    if (o.Quit)
                    {
                        Emit("Player", "QuitIcon", state,
                            string.IsNullOrEmpty(o.P) ? "离开" : o.P!, optOrigin, o.Texts,
                            id => new TraderDialogAction
                            {
                                Id = id,
                                Type = "QuitAction",
                                NeedNotification = false
                            });
                    }
                    else
                    {
                        int target = stateOf[o.Next!];
                        Emit("Player", "DialogBubble", state, o.P!, optOrigin, o.Texts,
                            id => LeafSetVar(id, MainDialogueId, target));
                    }
                }
                stateLog.Add(state + ":options(" + node.Options.Count + ")");
                continue;
            }

            int next = stateOf[node.Next!];
            if (node.A != null)
            {
                Emit("Npc", "DialogBubble", state, node.A, "nodes." + nodeId + ".A", node.Texts,
                    id => LeafSetVar(id, MainDialogueId, next));
                stateLog.Add(state + ":a");
            }
            else
            {
                Emit("Player", "DialogBubble", state, node.P!, "nodes." + nodeId + ".P", node.Texts,
                    id => LeafSetVar(id, MainDialogueId, next));
                stateLog.Add(state + ":p");
            }
        }

        TraderDialogElement element = new TraderDialogElement
        {
            Id = new MongoId(MainDialogueId),
            IsStart = true,
            MainVariable = new MongoId(MainDialogueId),
            MainTrader = new MongoId(TraderId),
            SubTraders = new List<MongoId>(),
            StartPoints = new Dictionary<MongoId, int>
            {
                [startLineId] = 0
            },
            Lines = lines,
            LocalizationDictionary = new Dictionary<string, Dictionary<MongoId, string>>()
        };

        // 本地化：dialogs.<dialogKey>（locales/<lang>.json）→ 节点/选项内联 texts → misc.leave → 中文原文
        foreach (string lang in DialogueLangs)
        {
            Dictionary<MongoId, string> dict = new Dictionary<MongoId, string>();
            foreach (ChatLineText t in lineTexts)
            {
                origins.TryGetValue(t.SubtitleId, out string? origin);
                dict[t.SubtitleId] = ResolveLeafDialogText(lang, dialogKey, origin, t.Text, t.Texts);
            }
            element.LocalizationDictionary[lang] = dict;
        }

        _templateTable.Dialogue.Elements.Add(element);
        _tradersTable[TraderId].Base.MainDialogue = MainDialogueId;
        DialogueRegistered("[Leaf] 访问对话已注册[" + source + "]: " + MainDialogueId
            + " (lines=" + lines.Count + ", 节点=" + nodes.Count + ", id=0f8~" + (nextId - 1).ToString("x") + ")");
        Detail("[Leaf] 访问对话状态表[" + source + "]: " + string.Join(" ", stateLog));
        return true;
    }

    private static readonly JsonSerializerOptions ChatJsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>字幕显示时长按文本长度估算（与 Aster 的 BuildDialogFromGraph 同一算法）：length*0.4+1.5，夹在 2~45 秒</summary>
    private static TraderDialogAnimationData LeafAnim(string subtitleId, string text)
    {
        double duration = text.Length * 0.40 + 1.5;
        if (duration < 2.0)
        {
            duration = 2.0;
        }
        if (duration > 45.0)
        {
            duration = 45.0;
        }

        return new TraderDialogAnimationData
        {
            Animations = new List<TraderDialogAnimation>(),
            SecondaryAnimations = new List<TraderDialogAnimation>(),
            LipSyncs = new List<TraderDialogLipSync>(),
            Subtitles = new List<TraderDialogSubtitle>
            {
                new TraderDialogSubtitle { Id = new MongoId(subtitleId), Start = 0, End = duration }
            },
            Media = new TraderDialogMedia()
        };
    }

    private static TraderDialogTrigger LeafStateTrigger(string variableId, int state)
    {
        return new TraderDialogTrigger
        {
            Type = "MainLogicalGroup",
            Conditions = new List<TraderDialogConditionGroup>
            {
                new TraderDialogConditionGroup
                {
                    Type = "LogicalSubGroup",
                    Conditions = new List<TraderDialogCondition>
                    {
                        new TraderDialogVariableValueCondition
                        {
                            Type = "VariableValue",
                            VariableId = new MongoId(variableId),
                            Value = state,
                            Operator = "=="
                        }
                    }
                }
            }
        };
    }

    private static TraderDialogAction LeafSetVar(MongoId actionId, string variableId, int value)
    {
        return new TraderDialogAction
        {
            Id = actionId,
            Type = "SetVariable",
            VariableId = new MongoId(variableId),
            Value = new StringOrInt(value),
            SaveScope = "Dialogue"
        };
    }

    /// <summary>data/chat_config.json 根对象（节点图，格式参考 Aster 的 dialogs_config.json）</summary>
    public class ChatGraphConfig
    {
        /// <summary>入口节点名</summary>
        public string? Start { get; set; }

        /// <summary>节点表：key 随意命名，值见 ChatNodeConfig</summary>
        public Dictionary<string, ChatNodeConfig>? Nodes { get; set; }
    }

    /// <summary>一个节点 = 一个对话状态；必须有且只有 a / p / options 之一</summary>
    public class ChatNodeConfig
    {
        /// <summary>Leaf 的台词（与玩家自动推进到 next）</summary>
        public string? A { get; set; }

        /// <summary>玩家的台词（作为玩家选项，点了推进到 next）</summary>
        public string? P { get; set; }

        /// <summary>a / p 的下一节点</summary>
        public string? Next { get; set; }

        /// <summary>选项组：组内所有选项共享同一状态号</summary>
        public List<ChatOptionConfig>? Options { get; set; }

        /// <summary>可选：按语言覆盖文本，如 { "en": "Leave" }；没写的语言用 a/p 原文</summary>
        public Dictionary<string, string>? Texts { get; set; }
    }

    /// <summary>选项组里的一项</summary>
    public class ChatOptionConfig
    {
        /// <summary>玩家看到的选项文本</summary>
        public string? P { get; set; }

        /// <summary>点了跳到哪个节点</summary>
        public string? Next { get; set; }

        /// <summary>true = 离开对话（不需要 next）</summary>
        public bool Quit { get; set; }

        /// <summary>可选：按语言覆盖文本，如 { "en": "Leave" }</summary>
        public Dictionary<string, string>? Texts { get; set; }
    }

    /// <summary>发射出来的一行：(字幕 id, 原文, 语言覆盖)</summary>
    private sealed class ChatLineText
    {
        public MongoId SubtitleId { get; set; }
        public string Text { get; set; } = "";
        public Dictionary<string, string>? Texts { get; set; }
    }

    /// <summary>
    /// 内置默认闲聊脚本 = data/chat_config.json 的默认模板（逐字照 Leaf.txt「访问文本」）。
    /// chat_config.json 缺失或校验失败时用它兜底；两者格式完全一致，改文件即可生效。
    /// </summary>
    private const string DefaultChatJson = """
{
  "_说明": "Leaf 访问（闲聊）对话脚本。格式照 Aster 的 dialogs_config.json 节点图：start=入口节点名；每个节点必须有且只有 a（Leaf 台词）/ p（玩家台词）/ options（选项组）之一；a、p 用 next 指向下一节点；options 里每项 p=玩家选项文本、next=跳转节点、quit=true=离开对话。改完重启服务器生效；写错时日志会指出具体节点，并自动回退到内置默认闲聊。可选 texts 给某语言单独指定文本（如 \"en\": \"Leave\"），没写的语言用 a/p 原文。台词里的点是中间点 ·（U+00B7）。",
  "start": "0",
  "nodes": {
    "0": { "a": "······", "next": "1" },
    "1": {
      "options": [
        { "p": "······", "next": "2" },
        { "p": "离开", "texts": { "en": "Leave", "ru": "Уйти" }, "quit": true }
      ]
    },
    "2": { "a": "·······", "next": "3" },
    "3": { "p": "·········", "next": "4" },
    "4": { "a": "··········", "next": "5" },
    "5": { "p": "············", "next": "6" },
    "6": { "a": "·············", "next": "7" },
    "7": { "p": "···············", "next": "8" },
    "8": { "a": "················", "next": "9" },
    "9": { "p": "······那个···", "next": "10" },
    "10": { "a": "···笨蛋在说话。", "next": "1" }
  }
}
""";

    /// <summary>本程序集内直接启用补丁（AbstractPatch.Enable 有调用程序集校验，跨程序集会静默失效，与 Aster 同一做法）</summary>
    // ---- 加载日志：v2.4.3 默认静默收集（计数进载入摘要），config.json 设 verboseLoadLog=true 时恢复逐条 Debug 输出 ----
    private int _nItems, _nEnforced, _nQuests, _nQuestCfg, _nDialogues, _nSpawn, _patchActive;

    private void Detail(string msg) { if (_verboseLoadLog) _logger.Debug(msg); }
    private void ItemCreated(string msg) { _nItems++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void ItemEnforced(string msg) { _nEnforced++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void QuestCreated(string msg) { _nQuests++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void QuestConfigApplied(string msg) { _nQuestCfg++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void DialogueRegistered(string msg) { _nDialogues++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void SpawnInjected(string msg) { _nSpawn++; if (_verboseLoadLog) _logger.Debug(msg); }

    private void EnablePatch(AbstractPatch patch)
    {
        try
        {
            patch.Enable();
            _patchActive++;
            Detail("[Leaf] Patch ACTIVE: " + patch.GetType().Name);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] Patch FAILED: " + patch.GetType().Name + " -> " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 登录拉取 profile 前幂等补齐 Leaf 的 TradersInfo 条目。Leaf 默认锁定（Unlocked=false / DialogueAvailable=false），
    /// 由收敛层在阶段1完成或进入阶段2后解锁；本方法只补条目，不强制解锁。
    /// </summary>
    internal static void EnsureLeafTraderInfo(PmcData? pmc)
    {
        if (pmc?.TradersInfo == null)
        {
            return;
        }
        try
        {
            MongoId id = new MongoId(TraderId);
            if (!pmc.TradersInfo.TryGetValue(id, out TraderInfo? info) || info == null)
            {
                pmc.TradersInfo[id] = new TraderInfo
                {
                    LoyaltyLevel = 1,
                    SalesSum = 0,
                    Standing = 0.2,
                    Unlocked = false,
                    Disabled = false,
                    DialogueAvailable = false
                };
                Logger?.Info("[Leaf] EnsureLeafTraderInfo: created locked TradersInfo entry");
            }
        }
        catch (Exception e)
        {
            Logger?.Warning("[Leaf] EnsureLeafTraderInfo error: " + e.Message);
        }
    }
}

/// <summary>
/// 挂 ProfileCallbacks.GetProfileData 前缀：登录返回完整档案前补齐 Leaf 商人条目。
/// 与 Aster EnsureAsterTraderInfoPatch 同一挂点、同一语义。
/// </summary>
public class EnsureLeafTraderInfoPatch : AbstractPatch
{
    public EnsureLeafTraderInfoPatch() : base("leaf.traderinfo.ensure")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(ProfileCallbacks).GetMethod("GetProfileData", new[]
        {
            typeof(string),
            typeof(EmptyRequestData),
            typeof(MongoId)
        });
    }

    [PatchPrefix]
    private static void Prefix(string url, EmptyRequestData _, MongoId sessionID)
    {
        try
        {
            PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionID);
            LeafTraderLoad.EnsureLeafTraderInfo(pmc);
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] EnsureLeafTraderInfoPatch.Prefix error: " + e.Message);
        }
    }
}

/// <summary>
/// 12.24：挂 DataCallbacks.GetDialogue 前缀——按当前存档昵称重写含 {玩家名} 的 Leaf 对话文本（共享模板原地刷新）。
/// </summary>
public class LeafDialogPlaceholderPatch : AbstractPatch
{
    public LeafDialogPlaceholderPatch() : base("leaf.dialog.placeholders")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(DataCallbacks).GetMethod("GetDialogue", new[]
        {
            typeof(string),
            typeof(EmptyRequestData),
            typeof(MongoId)
        });
    }

    [PatchPrefix]
    private static void Prefix(string url, EmptyRequestData _, MongoId sessionID)
    {
        try
        {
            PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionID);
            LeafTraderLoad.ApplyDialogPlaceholders(pmc);
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] LeafDialogPlaceholderPatch.Prefix error: " + e.Message);
        }
    }
}
