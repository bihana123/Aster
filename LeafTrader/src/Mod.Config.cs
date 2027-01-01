using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Enums;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// Aster 同款配置层：
///   data/tasks_config.json    任务文案（quests）+ 商人基础文本（traderTexts）
///   data/dialogs_config.json  对话脚本（dialogs，节点图格式：visit / q211 / q216）
///   data/items_trader.json    商人相关物品文本（items）+ 好感倍率/补货（预留）
///   data/items_quest.json     任务物品文本（items）+ 死亡保留清单
///   data/locales/&lt;lang&gt;.json   非中文语言文件（只做覆盖，缺键回落中文主档）
/// 任何一份缺失/损坏都只影响它自己，不影响其余部分与商人本体。
/// </summary>
public partial class LeafTraderLoad
{
    // ==================== 运行期配置 ====================

    private static readonly JsonSerializerOptions LeafCfgJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private LeafQuestConfigFile? _questConfig;
    private LeafItemConfigFile? _itemConfig;
    private LeafDialogRootConfig? _dialogConfig;
    private LeafTraderTextsConfig _traderTexts = new();
    private static readonly Dictionary<string, LeafLocaleFile> _localeFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>v2.4.3：启动加载明细开关（mod 目录下可选 config.json 的 verboseLoadLog，默认 false=只打分类摘要；true=逐条 Debug 恢复输出，排障用）</summary>
    private bool _verboseLoadLog;

    /// <summary>读取 mod 目录下可选 config.json（不存在/损坏走默认精简）</summary>
    private void LoadModConfig(string modFolder)
    {
        try
        {
            string cp = IoPath.Combine(modFolder, "config.json");
            if (File.Exists(cp))
            {
                using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cp));
                if (doc.RootElement.TryGetProperty("verboseLoadLog", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True)
                    _verboseLoadLog = true;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] config.json 解析失败（忽略，按默认精简日志）: " + ex.Message);
        }
    }

    /// <summary>任务 id → tasks_config.json 的 key（与 Aster 的 QuestKeyFromTemplate 同一作用）</summary>
    private static string LeafQuestKey(string q)
    {
        return q switch
        {
            ChapterQuestId => "chapter",
            Stage1QuestId => "story1",
            Stage2QuestId => "story2",
            Stage3QuestId => "story3",
            Stage4QuestId => "story4",
            Quest211Id => "q211",
            Quest212Id => "q212",
            Quest213Id => "q213",
            Quest214Id => "q214",
            Quest215Id => "q215",
            Quest216Id => "q216",
            Quest217Id => "q217",
            Quest218Id => "q218",
            Quest219Id => "q219",
            Quest220Id => "q220",
            Quest221Id => "q221",
            Chapter2QuestId => "chapter2",
            Chapter2StageQuestId => "story5",
            Quest222Id => "q222",
            Quest224Id => "q224",
            // v2.3.0：章节1 阶段5/6、章节2 阶段2/3/4、q223~q235
            Stage5QuestId => "c1stage5",
            Stage6QuestId => "c1stage6",
            Chapter2Stage2QuestId => "c2stage2",
            Chapter2Stage3QuestId => "c2stage3",
            Chapter2Stage4QuestId => "c2stage4",
            Quest223Id => "q223",
            Quest225Id => "q225",
            Quest228Id => "q228",
            Quest229Id => "q229",
            Quest230Id => "q230",
            Quest231Id => "q231",
            Quest232Id => "q232",
            Quest233Id => "q233",
            Quest234Id => "q234",
            Quest235Id => "q235",
            // 12.17 版增量
            Quest2355Id => "q235.5",
            Quest236Id => "q236",
            Quest237Id => "q237",
            Quest238Id => "q238",
            Quest239Id => "q239",
            Quest240Id => "q240",
            Quest2401Id => "q240.1",
            Quest2402Id => "q240.2",
            Quest241Id => "q241",
            Quest242Id => "q242",
            Quest243Id => "q243",
            Quest2435Id => "q243.5",
            Quest244Id => "q244",
            Quest245Id => "q245",
            Quest246Id => "q246",
            Quest247Id => "q247",
            Quest248Id => "q248",
            Quest249Id => "q249",
            Stage7QuestId => "c1stage7",
            Stage8QuestId => "c1stage8",
            Chapter2Stage5QuestId => "c2stage5",
            Chapter2Stage6QuestId => "c2stage6",
            Chapter2Stage7QuestId => "c2stage7",
            _ => ""
        };
    }

    // ==================== 载入 ====================

    private void LoadLeafConfig(string modFolder)
    {
        LoadModConfig(modFolder); // v2.4.3：先读可选 config.json（verboseLoadLog），明细日志按开关输出
        _questConfig = new LeafQuestConfigFile();
        _traderTexts = new LeafTraderTextsConfig
        {
            Location = "街区",
            Description = "迷一样的女孩子，身上缠着层层绷带，十分瘦小。",
            Greeting = "······",
            VisitChatPlayer = "······",
            Leave = "离开"
        };

        // tasks_config.json
        try
        {
            string p = IoPath.Combine(modFolder, "data", "tasks_config.json");
            if (File.Exists(p))
            {
                LeafQuestConfigFile? f = JsonSerializer.Deserialize<LeafQuestConfigFile>(File.ReadAllText(p), LeafCfgJson);
                if (f?.Quests != null)
                {
                    _questConfig.Quests = f.Quests;
                }
                MergeTraderTexts(f?.TraderTexts);
                Detail("[Leaf] Loaded tasks_config.json (" + _questConfig.Quests.Count + " quest entries)");
            }
            else
            {
                _logger.Warning("[Leaf] tasks_config.json not found（任务文案将使用代码内置中文）");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] Failed to load tasks_config.json: " + ex.Message);
        }

        // items_trader.json
        try
        {
            string p = IoPath.Combine(modFolder, "data", "items_trader.json");
            if (File.Exists(p))
            {
                _itemConfig = JsonSerializer.Deserialize<LeafItemConfigFile>(File.ReadAllText(p), LeafCfgJson);
                Detail("[Leaf] Loaded items_trader.json (" + (_itemConfig?.Items?.Count ?? 0) + " items)");
            }
            else
            {
                _logger.Warning("[Leaf] items_trader.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] Failed to load items_trader.json: " + ex.Message);
        }

        // items_quest.json（与 items_trader.json 合并，已存在的键不覆盖）
        try
        {
            string p = IoPath.Combine(modFolder, "data", "items_quest.json");
            if (File.Exists(p))
            {
                LeafItemConfigFile? f = JsonSerializer.Deserialize<LeafItemConfigFile>(File.ReadAllText(p), LeafCfgJson);
                _itemConfig ??= new LeafItemConfigFile();
                _itemConfig.Items ??= new Dictionary<string, LeafItemLocalesConfig>();
                int merged = 0;
                if (f?.Items != null)
                {
                    foreach (KeyValuePair<string, LeafItemLocalesConfig> kv in f.Items)
                    {
                        if (!_itemConfig.Items.ContainsKey(kv.Key))
                        {
                            _itemConfig.Items[kv.Key] = kv.Value;
                            merged++;
                        }
                    }
                }
                Detail("[Leaf] Loaded items_quest.json (" + (f?.Items?.Count ?? 0) + " items, merged " + merged + " new)");
            }
            else
            {
                _logger.Warning("[Leaf] items_quest.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] Failed to load items_quest.json: " + ex.Message);
        }

        // dialogs_config.json（访问对话 + 211/216 对话任务）
        try
        {
            string p = IoPath.Combine(modFolder, "data", "dialogs_config.json");
            if (File.Exists(p))
            {
                LeafDialogRootConfig? f = JsonSerializer.Deserialize<LeafDialogRootConfig>(File.ReadAllText(p), LeafCfgJson);
                if (f?.Dialogs != null)
                {
                    _dialogConfig = f;
                }
                Detail("[Leaf] Loaded dialogs_config.json (" + (_dialogConfig?.Dialogs?.Count ?? 0) + " dialogs)");
            }
            else
            {
                _logger.Warning("[Leaf] dialogs_config.json not found（访问对话与 211/216 将退回内置脚本）");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] Failed to load dialogs_config.json: " + ex.Message);
        }

        // buff_config.json（Leaf 没有针剂 buff，文件只作结构占位）
        try
        {
            string p = IoPath.Combine(modFolder, "data", "buff_config.json");
            if (File.Exists(p))
            {
                Detail("[Leaf] buff_config.json present (Leaf 无针剂 buff，忽略内容)");
            }
        }
        catch { }

        // supply_config.json（Leaf 不寄卖，文件只作结构占位）
        try
        {
            string p = IoPath.Combine(modFolder, "data", "supply_config.json");
            if (File.Exists(p))
            {
                Detail("[Leaf] supply_config.json present (Leaf 无寄卖供货，忽略内容)");
            }
        }
        catch { }

        LoadLocaleFiles(modFolder);
    }

    private void MergeTraderTexts(LeafTraderTextsConfig? cfg)
    {
        if (cfg == null)
        {
            return;
        }
        if (!string.IsNullOrEmpty(cfg.Location)) _traderTexts.Location = cfg.Location;
        if (!string.IsNullOrEmpty(cfg.Description)) _traderTexts.Description = cfg.Description;
        if (!string.IsNullOrEmpty(cfg.Greeting)) _traderTexts.Greeting = cfg.Greeting;
        if (!string.IsNullOrEmpty(cfg.VisitChatPlayer)) _traderTexts.VisitChatPlayer = cfg.VisitChatPlayer;
        if (!string.IsNullOrEmpty(cfg.Leave)) _traderTexts.Leave = cfg.Leave;
        if (!string.IsNullOrEmpty(cfg.VisitInviteMessage)) _traderTexts.VisitInviteMessage = cfg.VisitInviteMessage;
    }

    // ==================== data/locales ====================

    private void LoadLocaleFiles(string modFolder)
    {
        _localeFiles.Clear();
        string dir = IoPath.Combine(modFolder, "data", "locales");
        if (!Directory.Exists(dir))
        {
            Detail("[Leaf] Locale files: no data/locales directory, using Chinese master for all languages");
            return;
        }
        foreach (string file in Directory.GetFiles(dir, "*.json"))
        {
            string lang = IoPath.GetFileNameWithoutExtension(file).ToLowerInvariant();
            if (lang.StartsWith("_") || lang == "ch")
            {
                // ch = 中文主档（tasks_config/items_* 里已写），不重复读取
                continue;
            }
            try
            {
                LeafLocaleFile? lf = JsonSerializer.Deserialize<LeafLocaleFile>(File.ReadAllText(file), LeafCfgJson);
                if (lf != null)
                {
                    _localeFiles[lang] = lf;
                }
            }
            catch (Exception ex)
            {
                _logger.Warning("[Leaf] locales/" + lang + ".json 解析失败: " + ex.Message);
            }
        }
        if (_localeFiles.Count == 0)
        {
            Detail("[Leaf] Locale files: none found in data/locales");
        }
        else
        {
            Detail("[Leaf] Locale files: " + string.Join(", ", _localeFiles.Keys));
        }
    }

    // ==================== 任务文案 ====================

    private LeafQuestConfig? CfgQuest(string key)
    {
        if (_questConfig?.Quests == null || string.IsNullOrEmpty(key))
        {
            return null;
        }
        return _questConfig.Quests.TryGetValue(key, out LeafQuestConfig? cfg) ? cfg : null;
    }

    /// <summary>config 里非空字段覆盖代码默认文案（只覆盖 Chinese 主档字典）</summary>
    private void MergeQuestTextsFromConfig(string key, Dictionary<string, string> texts,
        string? startedNoteId = null, string? successNoteId = null)
    {
        LeafQuestConfig? cfg = CfgQuest(key);
        if (cfg == null)
        {
            return;
        }
        void Set(string field, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                texts[field] = value;
            }
        }
        Set("name", cfg.Name);
        Set("description", cfg.Description);
        Set("note", cfg.Note);
        Set("startedMessageText", cfg.StartedMessageText);
        Set("successMessageText", cfg.SuccessMessageText);
        Set("failMessageText", cfg.FailMessageText);
        Set("acceptPlayerMessage", cfg.AcceptPlayerMessage);
        Set("declinePlayerMessage", cfg.DeclinePlayerMessage);
        Set("completePlayerMessage", cfg.CompletePlayerMessage);
        Set("changeQuestMessageText", cfg.ChangeQuestMessageText);

        // 章节笔记（story1..story4 顶部简介）分别落到 Started / Success 两个笔记槽位
        if (!string.IsNullOrWhiteSpace(cfg.ChapterNotes?.Started))
        {
            string? noteKey = !string.IsNullOrEmpty(startedNoteId)
                ? startedNoteId + " questNoteText"
                : texts.Keys.FirstOrDefault(k => k.EndsWith(" questNoteText"));
            if (!string.IsNullOrEmpty(noteKey))
            {
                texts[noteKey] = cfg.ChapterNotes!.Started!;
            }
        }
        if (!string.IsNullOrWhiteSpace(cfg.ChapterNotes?.Success) && !string.IsNullOrEmpty(successNoteId))
        {
            texts[successNoteId + " questNoteText"] = cfg.ChapterNotes!.Success!;
        }
    }

    /// <summary>config 的 conditionTexts（C0/C1…）按 AvailableForFinish 顺序落到真实条件 id</summary>
    private void ApplyCondTextsFromConfig(string key, Quest quest, Dictionary<string, string> conditionTexts)
    {
        LeafQuestConfig? cfg = CfgQuest(key);
        if (cfg?.ConditionTexts == null || quest.Conditions?.AvailableForFinish == null)
        {
            return;
        }
        foreach (KeyValuePair<string, string> kv in cfg.ConditionTexts)
        {
            if (string.IsNullOrEmpty(kv.Value))
            {
                continue;
            }
            string k = kv.Key.Trim();
            if (!k.StartsWith("C", StringComparison.OrdinalIgnoreCase))
            {
                conditionTexts[kv.Key] = kv.Value;
                continue;
            }
            int index;
            try
            {
                index = int.Parse(k.Substring(1));
            }
            catch
            {
                continue;
            }
            if (index >= 0 && index < quest.Conditions.AvailableForFinish.Count)
            {
                conditionTexts[(string)quest.Conditions.AvailableForFinish[index].Id] = kv.Value;
            }
        }
    }

    /// <summary>config 的 rewards.success.{exp,standing,rub,items} 覆盖代码默认奖励值</summary>
    private void ApplyRewardsFromConfig(string key, Quest quest)
    {
        LeafQuestConfig? cfg = CfgQuest(key);
        LeafRewardConfig? rw = cfg?.Rewards?.Success;
        if (rw == null || quest.Rewards == null || !quest.Rewards.TryGetValue("Success", out List<Reward>? list))
        {
            return;
        }
        if (rw.Exp.HasValue)
        {
            foreach (Reward r in list)
            {
                if (r.Type == RewardType.Experience)
                {
                    r.Value = rw.Exp.Value;
                    break;
                }
            }
        }
        if (rw.Standing.HasValue)
        {
            foreach (Reward r in list)
            {
                if (r.Type == RewardType.TraderStanding)
                {
                    r.Value = rw.Standing.Value;
                    break;
                }
            }
        }
        if (rw.Rub.HasValue)
        {
            foreach (Reward r in list)
            {
                if (r.Type == RewardType.Item && r.Target == RubleTpl)
                {
                    r.Value = rw.Rub.Value;
                    break;
                }
            }
        }
        if (rw.Items != null)
        {
            foreach (LeafItemCountConfig ic in rw.Items)
            {
                foreach (Reward r in list)
                {
                    if (r.Type == RewardType.Item && r.Target == ic.Template)
                    {
                        r.Value = ic.Count;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>config 的 image（原版路径直接用；文件名从 questimages 加载）</summary>
    private void ApplyImageFromConfig(string key, Quest quest)
    {
        LeafQuestConfig? cfg = CfgQuest(key);
        if (string.IsNullOrEmpty(cfg?.Image))
        {
            return;
        }
        quest.Image = cfg!.Image;
    }

    /// <summary>非中文语言覆盖：data/locales/&lt;lang&gt;.json 的 quests 段（12.27：字段与 Aster 对齐，支持条件文本/章节笔记）</summary>
    private void ApplyQuestLocaleOverrides(string key, string q, Dictionary<string, Dictionary<string, string>> locales)
    {
        if (!locales.TryGetValue("ch", out Dictionary<string, string>? zh) || zh == null)
        {
            return;
        }
        foreach (KeyValuePair<string, LeafLocaleFile> kv in _localeFiles)
        {
            LeafQuestLocaleOverride? ov = (kv.Value.Quests != null && kv.Value.Quests.TryGetValue(key, out LeafQuestLocaleOverride? o)) ? o : null;
            if (ov == null)
            {
                continue;
            }
            if (!locales.TryGetValue(kv.Key, out Dictionary<string, string>? dict) || dict == null)
            {
                dict = new Dictionary<string, string>(zh);
                locales[kv.Key] = dict;
            }
            var zhToNew = new Dictionary<string, string>();
            void ApplyField(string field, string? val)
            {
                if (string.IsNullOrWhiteSpace(val))
                {
                    return;
                }
                string k = q + " " + field;
                if (zh.TryGetValue(k, out string? zhVal) && !string.IsNullOrEmpty(zhVal))
                {
                    zhToNew[zhVal] = val!;
                }
                dict[k] = val!;
            }
            ApplyField("name", ov.Name);
            ApplyField("description", ov.Description);
            ApplyField("note", ov.Note);
            ApplyField("startedMessageText", ov.StartedMessageText);
            ApplyField("successMessageText", ov.SuccessMessageText);
            ApplyField("failMessageText", ov.FailMessageText);
            ApplyField("acceptPlayerMessage", ov.AcceptPlayerMessage);
            ApplyField("declinePlayerMessage", ov.DeclinePlayerMessage);
            ApplyField("completePlayerMessage", ov.CompletePlayerMessage);
            ApplyField("changeQuestMessageText", ov.ChangeQuestMessageText);

            // 条件文本：key 直接写条件 id（即 tasks_config 里 C0 展开后的真实 id）
            // 12.28 本地化：也接受与 tasks_config 相同的 C0/C1… 写法——按同序号的中文原文反查真实条件 id
            if (ov.ConditionTexts != null)
            {
                foreach (KeyValuePair<string, string> ckv in ov.ConditionTexts)
                {
                    if (string.IsNullOrWhiteSpace(ckv.Value))
                    {
                        continue;
                    }
                    string condKey = ckv.Key;
                    if (!zh.ContainsKey(condKey))
                    {
                        Dictionary<string, string>? cfgCt = CfgQuest(key)?.ConditionTexts;
                        if (cfgCt != null && cfgCt.TryGetValue(condKey, out string? cfgZh) && !string.IsNullOrEmpty(cfgZh))
                        {
                            foreach (KeyValuePair<string, string> zp in zh)
                            {
                                if (zp.Value == cfgZh)
                                {
                                    condKey = zp.Key;
                                    break;
                                }
                            }
                        }
                    }
                    if (!zh.ContainsKey(condKey))
                    {
                        continue;
                    }
                    string? zhVal = zh[condKey];
                    if (!string.IsNullOrEmpty(zhVal))
                    {
                        zhToNew[zhVal] = ckv.Value;
                    }
                    dict[ckv.Key] = ckv.Value;
                }
            }

            // 章节笔记：真实 locale 键是 "<noteId> questNoteText"，中文主档来自 tasks_config.chapterNotes
            if (ov.ChapterNotes != null)
            {
                LeafChapterNotes? baseNotes = CfgQuest(key)?.ChapterNotes;
                if (!string.IsNullOrWhiteSpace(ov.ChapterNotes.Started) && !string.IsNullOrWhiteSpace(baseNotes?.Started))
                {
                    zhToNew[baseNotes!.Started!] = ov.ChapterNotes.Started!;
                }
                if (!string.IsNullOrWhiteSpace(ov.ChapterNotes.Success) && !string.IsNullOrWhiteSpace(baseNotes?.Success))
                {
                    zhToNew[baseNotes!.Success!] = ov.ChapterNotes.Success!;
                }
            }

            if (zhToNew.Count > 0)
            {
                foreach (KeyValuePair<string, string> d in dict.ToList())
                {
                    if (d.Value != null && zhToNew.TryGetValue(d.Value, out string? rep) && rep != null && rep != d.Value)
                    {
                        dict[d.Key] = rep;
                    }
                }
            }
        }
    }

    // 12.27 本地化接口：对话台词覆盖解析（precedence: dialogs.<key> → 节点/选项内联 texts → misc.leave → 原文）
    private static string ResolveLeafDialogText(string lang, string dialogKey, string? origin, string rawText,
        Dictionary<string, string>? inlineTexts = null)
    {
        LeafLocaleFile? lf = _localeFiles.TryGetValue(lang, out LeafLocaleFile? f) ? f : null;
        if (lf?.Dialogs != null && !string.IsNullOrEmpty(dialogKey) && !string.IsNullOrEmpty(origin)
            && lf.Dialogs.TryGetValue(dialogKey, out LeafDialogLocaleSection? sec) && sec != null)
        {
            string[] parts = origin.Split('.');
            if (parts.Length == 3 && parts[0] == "nodes" && sec.Nodes != null
                && sec.Nodes.TryGetValue(parts[1], out LeafDialogTextLocale? nodeText) && nodeText != null)
            {
                string? rep = parts[2] == "A" ? nodeText.A : nodeText.P;
                if (!string.IsNullOrWhiteSpace(rep))
                {
                    return rep!;
                }
            }
            else if (parts.Length == 3 && parts[0] == "options" && sec.Options != null
                && sec.Options.TryGetValue(parts[1], out Dictionary<string, string>? optMap) && optMap != null)
            {
                if (optMap.TryGetValue(parts[2], out string? rep) && !string.IsNullOrWhiteSpace(rep))
                {
                    return rep!;
                }
            }
            else if (parts.Length == 3 && parts[0] == "fields" && sec.Fields != null
                && sec.Fields.TryGetValue(parts[1], out string? fieldRep) && !string.IsNullOrWhiteSpace(fieldRep))
            {
                return fieldRep!;
            }
        }
        if (inlineTexts != null && inlineTexts.TryGetValue(lang, out string? inlineVal) && !string.IsNullOrWhiteSpace(inlineVal))
        {
            return inlineVal!;
        }
        if (rawText == "离开" && lf?.Misc != null)
        {
            foreach (KeyValuePair<string, string> m in lf.Misc)
            {
                if (string.Equals(m.Key, "leave", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Value))
                {
                    return m.Value;
                }
            }
        }
        return rawText;
    }

    // 12.27 本地化接口：Lantern 商人面板文本（locale files 的 lantern.location / description）
    internal static string? GetLeafLanternLocaleText(string lang, bool description)
    {
        if (_localeFiles.TryGetValue(lang, out LeafLocaleFile? lf) && lf.Lantern != null)
        {
            string? v = description ? lf.Lantern.Description : lf.Lantern.Location;
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }
        return null;
    }

    // ==================== 物品文案 ====================

    private Dictionary<string, LocaleDetails> MergeItemLocalesFromConfig(string tpl, Dictionary<string, LocaleDetails> defaults)
    {
        LeafItemLocalesConfig? cfg = null;
        _itemConfig?.Items?.TryGetValue(tpl, out cfg);
        if (cfg?.Ch != null)
        {
            MergeOneLocale(defaults, "ch", cfg.Ch.Name, cfg.Ch.ShortName, cfg.Ch.Description);
        }
        // 中文主档回落到 en/ru 底稿
        if (defaults.TryGetValue("ch", out LocaleDetails? ch) && ch != null)
        {
            foreach (string lang in new[] { "en", "ru" })
            {
                if (!defaults.ContainsKey(lang))
                {
                    defaults[lang] = new LocaleDetails { Name = ch.Name, ShortName = ch.ShortName, Description = ch.Description };
                }
            }
        }
        // data/locales/<lang>.json 的 items 段覆盖（唯一翻译来源）
        foreach (KeyValuePair<string, LeafLocaleFile> kv in _localeFiles)
        {
            if (kv.Value.Items != null && kv.Value.Items.TryGetValue(tpl, out LeafItemLocaleOverride? ov) && ov != null)
            {
                MergeOneLocale(defaults, kv.Key, ov.Name, ov.ShortName, ov.Description);
            }
        }
        // 2027-01-01 全语言兜底：没有专属翻译的语言补 en 底稿（en 此时已回落 ch），
        // 避免未支持语言下物品名/描述直接显示文本 id。
        if (defaults.TryGetValue("en", out LocaleDetails? enDetails) && enDetails != null)
        {
            foreach (string lang in _localeTable.Global.Keys.ToList())
            {
                if (lang.Equals("ch", StringComparison.OrdinalIgnoreCase) || lang.Equals("zh", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!defaults.ContainsKey(lang))
                {
                    defaults[lang] = new LocaleDetails { Name = enDetails.Name, ShortName = enDetails.ShortName, Description = enDetails.Description };
                }
            }
        }
        return defaults;
    }

    private static void MergeOneLocale(Dictionary<string, LocaleDetails> locales, string lang,
        string? name, string? shortName, string? description)
    {
        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(shortName) && string.IsNullOrEmpty(description))
        {
            return;
        }
        if (!locales.TryGetValue(lang, out LocaleDetails? d) || d == null)
        {
            d = new LocaleDetails { Name = "", ShortName = "", Description = "" };
            locales[lang] = d;
        }
        if (!string.IsNullOrEmpty(name)) d.Name = name;
        if (!string.IsNullOrEmpty(shortName)) d.ShortName = shortName;
        if (!string.IsNullOrEmpty(description)) d.Description = description;
    }

    // ==================== 配置模型 ====================

    private sealed class LeafQuestConfigFile
    {
        public string? Note { get; set; }
        public Dictionary<string, LeafQuestConfig>? Quests { get; set; }
        public LeafTraderTextsConfig? TraderTexts { get; set; }
    }

    private sealed class LeafQuestConfig
    {
        public string? Name { get; set; }
        public string? Image { get; set; }
        public string? Description { get; set; }
        public string? Note { get; set; }
        public string? StartedMessageText { get; set; }
        public string? SuccessMessageText { get; set; }
        public string? FailMessageText { get; set; }
        public string? AcceptPlayerMessage { get; set; }
        public string? DeclinePlayerMessage { get; set; }
        public string? CompletePlayerMessage { get; set; }
        public string? ChangeQuestMessageText { get; set; }
        public Dictionary<string, string>? ConditionTexts { get; set; }
        public LeafChapterNotes? ChapterNotes { get; set; }
        public LeafRewardsConfig? Rewards { get; set; }
        public List<string>? PreQuests { get; set; }
    }

    private sealed class LeafChapterNotes
    {
        public string? Started { get; set; }
        public string? Success { get; set; }
    }

    private sealed class LeafRewardsConfig
    {
        public LeafRewardConfig? Success { get; set; }
        public LeafRewardConfig? Started { get; set; }
    }

    private sealed class LeafRewardConfig
    {
        public double? Exp { get; set; }
        public double? Standing { get; set; }
        public double? Rub { get; set; }
        public List<LeafItemCountConfig>? Items { get; set; }
    }

    private sealed class LeafItemCountConfig
    {
        public string Template { get; set; } = "";
        public double Count { get; set; }
    }

    private sealed class LeafItemConfigFile
    {
        public string? Note { get; set; }
        public Dictionary<string, LeafItemLocalesConfig>? Items { get; set; }
    }

    private sealed class LeafItemLocalesConfig
    {
        public LeafItemLocaleLang? Ch { get; set; }
        public Dictionary<string, object?>? Props { get; set; }
        public bool? AddToHandbook { get; set; }
        /// <summary>手册货值（卢布）；不写或 0 = 只补手册节点不给货值。Leaf 供货售价 = 该值 × 回购倍率。</summary>
        public double? Price { get; set; }
    }

    private sealed class LeafItemLocaleLang
    {
        public string? Name { get; set; }
        public string? ShortName { get; set; }
        public string? Description { get; set; }
        public string? NotePage1 { get; set; }
        public string? NotePage2 { get; set; }
        public string? NotePage3 { get; set; }
        public string? NotePage4 { get; set; }
    }

    private sealed class LeafItemLocaleOverride
    {
        public string? Name { get; set; }
        public string? ShortName { get; set; }
        public string? Description { get; set; }
        public string? NotePage1 { get; set; }
        public string? NotePage2 { get; set; }
        public string? NotePage3 { get; set; }
        public string? NotePage4 { get; set; }
    }

    private sealed class LeafTraderTextsConfig
    {
        public string? Location { get; set; }
        public string? Description { get; set; }
        public string? Greeting { get; set; }
        public string? VisitChatPlayer { get; set; }
        public string? Leave { get; set; }
        public string? VisitInviteMessage { get; set; }
    }

    private sealed class LeafLocaleFile
    {
        public string? Note { get; set; }
        public Dictionary<string, string>? Trader { get; set; }
        public Dictionary<string, string>? Misc { get; set; }
        public Dictionary<string, LeafItemLocaleOverride>? Items { get; set; }
        // 12.27 本地化接口：与 Aster 对齐的 quests 覆盖结构；新增 achievements / dialogs / lantern 段
        public Dictionary<string, LeafQuestLocaleOverride>? Quests { get; set; }
        public Dictionary<string, LeafAchievementLocale>? Achievements { get; set; }
        public Dictionary<string, LeafDialogLocaleSection>? Dialogs { get; set; }
        public LeafLanternLocale? Lantern { get; set; }
    }

    private sealed class LeafQuestLocaleOverride
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Note { get; set; }
        public string? StartedMessageText { get; set; }
        public string? SuccessMessageText { get; set; }
        public string? FailMessageText { get; set; }
        public string? AcceptPlayerMessage { get; set; }
        public string? DeclinePlayerMessage { get; set; }
        public string? CompletePlayerMessage { get; set; }
        public string? ChangeQuestMessageText { get; set; }
        public Dictionary<string, string>? ConditionTexts { get; set; }
        public LeafChapterNotes? ChapterNotes { get; set; }
    }

    private sealed class LeafAchievementLocale
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
    }

    private sealed class LeafDialogLocaleSection
    {
        public Dictionary<string, LeafDialogTextLocale>? Nodes { get; set; }
        public Dictionary<string, Dictionary<string, string>>? Options { get; set; }
        public Dictionary<string, string>? Fields { get; set; }
    }

    private sealed class LeafDialogTextLocale
    {
        public string? A { get; set; }
        public string? P { get; set; }
    }

    private sealed class LeafLanternLocale
    {
        public string? Location { get; set; }
        public string? Description { get; set; }
    }
}



