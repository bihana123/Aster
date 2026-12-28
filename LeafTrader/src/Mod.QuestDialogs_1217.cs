using System.Collections.Generic;
using SPTarkov.Server.Core.Models.Common;

namespace LeafTrader;

/// <summary>
/// 12.17 版新增的 9 张任务对话图注册（q236 / q238 / q240 / q241 / q243 / q244 / q244b / q246 / q248）。
/// 图内容内联在 data/dialogs_config.json 的 dialogs 下，本文件只负责 id 段分配、构建与访问/无线电入口注入。
/// id 段：元素 = LeafId2Prefix + "a0nn"，分割器 = LeafId2Prefix + "b0nn"，行 id 0x1000~0x9BFF（每图 0xE00）。
/// 注：q243.5（火车）是普通撤离任务，接取/完成文本走 tasks_config.json，不建对话图。
/// </summary>
public partial class LeafTraderLoad
{
    /// <summary>新对话 id 前缀（20 位），行 id 用 4 位十六进制补齐到 24 位</summary>
    private const string LeafId2Prefix = "65a0000000000000000b";

    // ==================== 对话元素 / 分割器 id ====================
    private const string Dialog236Id = LeafId2Prefix + "a001";   // q236 谎言（Lantern）
    private const string Splitter236Id = LeafId2Prefix + "b001";
    private const string Dialog238Id = LeafId2Prefix + "a002";   // q238 大冒险（Leaf）
    private const string Splitter238Id = LeafId2Prefix + "b002";
    private const string Dialog240Id = LeafId2Prefix + "a003";   // q240 新衣（Leaf）
    private const string Splitter240Id = LeafId2Prefix + "b003";
    private const string Dialog241Id = LeafId2Prefix + "a004";   // q241 真相（Lantern）
    private const string Splitter241Id = LeafId2Prefix + "b004";
    private const string Dialog243Id = LeafId2Prefix + "a005";   // q243 死者（Leaf）
    private const string Splitter243Id = LeafId2Prefix + "b005";
    private const string Dialog244Id = LeafId2Prefix + "a007";   // q244 抉择（Lantern，Oath=1 重伤版）
    private const string Splitter244Id = LeafId2Prefix + "b007";
    private const string Dialog244BId = LeafId2Prefix + "a008";  // q244 抉择（Lantern，Oath=2 死亡版）
    private const string Splitter244BId = LeafId2Prefix + "b008";
    private const string Dialog246Id = LeafId2Prefix + "a009";   // q246 抉择（Leaf）
    private const string Splitter246Id = LeafId2Prefix + "b009";
    private const string Dialog248Id = LeafId2Prefix + "a00a";   // q248 彼岸（Leaf）
    private const string Splitter248Id = LeafId2Prefix + "b00a";
    private const string Dialog261SeaId = LeafId2Prefix + "a00b";   // q261 渊海歌（Leaf，12.24 完美结局后日谈）
    private const string Splitter261SeaId = LeafId2Prefix + "b00b";
    private const string Dialog264Id = LeafId2Prefix + "a00c";   // q264 般若（Leaf，12.24 07:20 新增）
    private const string Splitter264Id = LeafId2Prefix + "b00c";

    // ==================== 行 id 段（每图 0xE00）====================
    private const int Dialog236LineFirst = 0x1000;
    private const int Dialog236LineLast = 0x1DFF;
    private const int Dialog238LineFirst = 0x1E00;
    private const int Dialog238LineLast = 0x2BFF;
    private const int Dialog240LineFirst = 0x2C00;
    private const int Dialog240LineLast = 0x39FF;
    private const int Dialog241LineFirst = 0x3A00;
    private const int Dialog241LineLast = 0x47FF;
    private const int Dialog243LineFirst = 0x4800;
    private const int Dialog243LineLast = 0x55FF;
    private const int Dialog244LineFirst = 0x6400;
    private const int Dialog244LineLast = 0x71FF;
    private const int Dialog244BLineFirst = 0x7200;
    private const int Dialog244BLineLast = 0x7FFF;
    private const int Dialog246LineFirst = 0x8000;
    private const int Dialog246LineLast = 0x8DFF;
    private const int Dialog248LineFirst = 0x8E00;
    private const int Dialog248LineLast = 0x9BFF;
    private const int Dialog261SeaLineFirst = 0x9C00;
    private const int Dialog261SeaLineLast = 0xA9FF;
    private const int Dialog264LineFirst = 0xAA00;
    private const int Dialog264LineLast = 0xB7FF;

    /// <summary>注册 12.17 新增对话图，并把入口注入 Leaf / Lantern 的访问对话 state 0</summary>
    private void RegisterLeafQuestDialogues1217(string modFolder)
    {
        LeafDialogRootConfig? cfg = LoadLeafDialogConfig(modFolder);
        if (cfg?.Dialogs == null || cfg.Dialogs.Count == 0)
        {
            _logger.Error("[Leaf] 对话配置不可用，12.17 新增对话任务（q236~q248）将无法通过对话进入");
            return;
        }

        bool ok238 = Build1217(cfg, "q238", Quest238Id, Quest238DoneVar,
            Dialog238Id, Splitter238Id, Dialog238LineFirst, Dialog238LineLast, "238 大冒险", TraderId, false);
        bool ok240 = Build1217(cfg, "q240", Quest240Id, Quest240DoneVar,
            Dialog240Id, Splitter240Id, Dialog240LineFirst, Dialog240LineLast, "240 新衣", TraderId, false);
        bool ok243 = Build1217(cfg, "q243", Quest243Id, Quest243DoneVar,
            Dialog243Id, Splitter243Id, Dialog243LineFirst, Dialog243LineLast, "243 死者", TraderId, false);
        bool ok246 = Build1217(cfg, "q246", Quest246Id, Quest246DoneVar,
            Dialog246Id, Splitter246Id, Dialog246LineFirst, Dialog246LineLast, "246 抉择", TraderId, false);
        bool ok248 = Build1217(cfg, "q248", Quest248Id, Quest248DoneVar,
            Dialog248Id, Splitter248Id, Dialog248LineFirst, Dialog248LineLast, "248 彼岸", TraderId, false);
        bool ok261Sea = Build1217(cfg, "q261_sea", Quest261SeaId, Quest261SeaDoneVar,
            Dialog261SeaId, Splitter261SeaId, Dialog261SeaLineFirst, Dialog261SeaLineLast, "261 渊海歌", TraderId, false);
        bool ok264 = Build1217(cfg, "q264", Quest264Id, Quest264DoneVar,
            Dialog264Id, Splitter264Id, Dialog264LineFirst, Dialog264LineLast, "264 般若", TraderId, false);

        // Lantern：无线电对话（IsStart=true，与原版 trader_radio 同款）
        bool ok236 = Build1217(cfg, "q236", Quest236Id, Quest236DoneVar,
            Dialog236Id, Splitter236Id, Dialog236LineFirst, Dialog236LineLast, "236 谎言", LanternTraderId, true);
        bool ok241 = Build1217(cfg, "q241", Quest241Id, Quest241DoneVar,
            Dialog241Id, Splitter241Id, Dialog241LineFirst, Dialog241LineLast, "241 真相", LanternTraderId, true);
        bool ok244 = Build1217(cfg, "q244", Quest244Id, Quest244DoneVar,
            Dialog244Id, Splitter244Id, Dialog244LineFirst, Dialog244LineLast, "244 抉择（重伤）", LanternTraderId, true);
        bool ok244B = Build1217(cfg, "q244b", Quest244Id, Quest244DoneVar,
            Dialog244BId, Splitter244BId, Dialog244BLineFirst, Dialog244BLineLast, "244 抉择（死亡）", LanternTraderId, true);

        // Leaf 访问对话入口（按任务顺序注入）
        if (ok238) InjectLeafVisitQuestEntry(Quest238Id, Dialog238Id, Splitter238Id);
        if (ok240) InjectLeafVisitQuestEntry(Quest240Id, Dialog240Id, Splitter240Id);
        if (ok243) InjectLeafVisitQuestEntry(Quest243Id, Dialog243Id, Splitter243Id);
        if (ok246) InjectLeafVisitQuestEntry(Quest246Id, Dialog246Id, Splitter246Id);
        if (ok248) InjectLeafVisitQuestEntry(Quest248Id, Dialog248Id, Splitter248Id);
        if (ok261Sea) InjectLeafVisitQuestEntry(Quest261SeaId, Dialog261SeaId, Splitter261SeaId);
        if (ok264) InjectLeafVisitQuestEntry(Quest264Id, Dialog264Id, Splitter264Id);

        // Lantern 访问对话入口
        if (ok236) InjectLeafVisitQuestEntry(Quest236Id, Dialog236Id, Splitter236Id, LanternTraderId);
        if (ok241) InjectLeafVisitQuestEntry(Quest241Id, Dialog241Id, Splitter241Id, LanternTraderId);
        // q244 两张分支图：按 q241 结尾的誓言结果分流（1=我发誓→重伤，2=我不敢保证→死亡）。
        // 重伤图不加变量门控（兜底：旧档或誓言未记录时走重伤线），死亡图只在 Oath==2 时出现，
        // 且后注入（排在同状态行首位）保证 Oath==2 时优先命中死亡图。
        if (ok244)
        {
            InjectLeafVisitQuestEntry(Quest244Id, Dialog244Id, Splitter244Id, LanternTraderId);
        }
        if (ok244B)
        {
            InjectLeafVisitQuestEntry(Quest244Id, Dialog244BId, Splitter244BId, LanternTraderId,
                new Dictionary<string, int> { { FlagOathVar, 2 } });
        }
    }

    /// <summary>新 id 段（行 id 4 位）构建任务对话</summary>
    private bool Build1217(LeafDialogRootConfig cfg, string key, string questId, string doneVar,
        string dialogId, string splitterId, int lineFirst, int lineLast, string label, string hostTraderId, bool isStart)
    {
        return TryBuildLeafQuestDialog(cfg, key, questId, doneVar, dialogId, splitterId,
            lineFirst, lineLast, label, null, hostTraderId, isStart, LeafId2Prefix, 4);
    }
}
