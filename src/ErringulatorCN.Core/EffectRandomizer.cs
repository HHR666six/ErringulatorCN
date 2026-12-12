using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SoulsFormats;

namespace ErringulatorCN.Core
{
    /// <summary>
    /// 效果随机化核心：以撒"错误道具"式的效果错位映射。
    ///
    /// 做法是把同一个表里各条目的"效果字段组"整体互相交换——
    /// 效果组内部的关联字段（例如 behaviorId 与 refId1/refId2）必须同步搬家，
    /// 否则行为会指向不存在的条目而失效。这样"炎爆"可能放出"彗星阿兹尔"，
    /// "苔药"可能触发"龟壳护符"的效果，而名称、图标、价格等展示信息保持原样。
    /// </summary>
    public sealed class EffectRandomizer
    {
        private readonly RandomizerSettings _settings;
        private readonly Action<string> _log;
        private readonly Action<RandomizeProgress> _progress;

        private List<PARAMDEF> _paramdefs;

        public EffectRandomizer(RandomizerSettings settings, Action<string> log = null,
            Action<RandomizeProgress> progress = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _log = log;
            _progress = progress;
        }

        private void Log(string message) => _log?.Invoke(message);

        private void Report(string message, int completed, int total) =>
            _progress?.Invoke(new RandomizeProgress { Message = message, Completed = completed, Total = total });

        // ==================== 目标表定义 ====================

        private sealed class TargetSpec
        {
            /// <summary>参数表名（BND4 内的文件名，不含扩展名）。</summary>
            public string ParamName;

            /// <summary>中文说明，用于日志与界面。</summary>
            public string Description;

            /// <summary>行的筛选条件。</summary>
            public Func<PARAM.Row, bool> RowFilter = _ => true;
            public Func<PARAM.Row, long> PoolKey = _ => 0;

            public string[] Fields = Array.Empty<string>();
        }

        // ---- 魔法 / 祷告：行为与特效链 ----
        private static readonly string[] MagicBehaviorGroup =
        {
            "behaviorId", "ezStateBehaviorType",
            "spEffectCategory", "refType", "hasSpEffectType",
            "refCategory1", "refId1", "refCategory2", "refId2",
            "refCategory3", "refId3", "refCategory4", "refId4",
            "refCategory5", "refId5", "refCategory6", "refId6",
            "refCategory7", "refId7", "refCategory8", "refId8",
            "refCategory9", "refId9", "refCategory10", "refId10",
        };

        private static readonly string[] MagicVariantGroup =
        {
            "replaceMagicId", "replaceCategory",
            "ReplacementMagic1", "ReplacementMagic2", "ReplacementMagic3", "ReplacementMagic4",
            "ReplacementStatusType", "ReplacementStatus1", "ReplacementStatus2",
            "ReplacementStatus3", "ReplacementStatus4",
            "consumeType1", "consumeType2", "consumeType3", "consumeType4", "consumeType5",
            "consumeType6", "consumeType7", "consumeType8", "consumeType9", "consumeType10",
            "createLimitGroupId",
        };

        private static readonly string[] MagicCostFields =
        {
            "mp", "stamina", "mp_charge", "stamina_charge", "consumeSA",
            "requirementIntellect", "requirementFaith", "requirementLuck",
            "slotLength",
        };

        private static readonly string[] MagicSfxFields =
        {
            "castSfxId", "fireSfxId", "effectSfxId",
        };

        // ---- 战灰 ----
        private static readonly string[] AshBehaviorGroup =
        {
            "swordArtsType", "swordArtsTypeNew", "artsSpeedType", "refStatus",
            "isRefRightArts", "isGrayoutLeftHand", "isGrayoutRightHand", "isGrayoutBothHand",
        };

        private static readonly string[] AshCostFields =
        {
            "usePoint_L1", "usePoint_L2", "usePoint_R1", "usePoint_R2",
            "useMagicPoint_L1", "useMagicPoint_L2", "useMagicPoint_R1", "useMagicPoint_R2",
        };

        // ---- 道具 ----
        private static readonly string[] GoodsEffectGroup =
        {
            "refId_default", "behaviorId",
            "refCategory", "spEffectCategory", "useEnableSpEffectType",
            "goodsUseAnim", "refId_1", "refVirtualWepId",
        };

        private static readonly string[] GoodsCostFields =
        {
            "consumeMP", "consumeHP", "consumeHeroPoint", "useLimitSpEffectType",
        };

        private static readonly string[] GoodsSfxFields =
        {
            "sfxVariationId", "castSfxId", "fireSfxId", "effectSfxId",
        };

        // ---- 护符 ----
        // ---- 武器 ----
        private static readonly string[] WeaponEffectGroup =
        {
            "residentSpEffectId", "residentSpEffectId1", "residentSpEffectId2",
            "spEffectBehaviorId0", "spEffectBehaviorId1", "spEffectBehaviorId2",
            "attackElementCorrectId",
            "spAttribute", "spAtkcategory", "spAttributeVariationValue",
        };

        // ---- 武器动作模组：动画套组整体搬家（换了动作，武器本身数值不动）----
        // wepmotionCategory 决定该武器用哪套攻击动画；
        // wepmotionOneHandId / wepmotionBothHandId 是同一套动作家族里的单手/双手变体。
        // 三者必须一起搬家，否则"用着 A 的挥砍、判定却是 B 的连段"会彻底失灵。
        private static readonly string[] WeaponMotionGroup =
        {
            "wepmotionCategory", "wepmotionOneHandId", "wepmotionBothHandId", "behaviorVariationId",
        };

        // ---- NPC 对话：整条对白内容整体搬家（说别人的话，动作/口型配套）----
        //
        // 【初始版实现（按用户要求回退到此行为）】
        // 台词(男/女)、语音(男/女)、动作、口型同步、触发事件等成套搬走，
        // 错位之后的对话依然"完整可用"——只是变成了别人的台词。
        //
        // 已知特性：因为说话动作/口型/时间等"节奏字段"也一起搬家，
        // 部分 NPC（尤其商人）的对话会以极快速度掠过、难以看清——
        // 这是本实现方式的固有现象（同类工具的已知问题）。1.2.3/1.2.4
        // 曾把搬运范围收窄以规避此现象，此处按用户要求回退为初始行为。
        private static readonly string[] TalkContentGroup =
        {
            "msgId", "voiceId",
            "msgId_female", "voiceId_female",
            "spEffectId0", "motionId0",
            "spEffectId1", "motionId1",
            "returnPos", "reactionId", "eventId",
            "lipSyncStart", "lipSyncTime", "timeout", "talkAnimationId",
        };

        private static readonly string[] TalkVoiceFields = { "msgId", "voiceId", "msgId_female", "voiceId_female" };
        private static readonly string[] TalkDefaultFields =
        {
            "spEffectId0", "spEffectId1", "motionId0", "motionId1", "reactionId",
            "eventId", "lipSyncTime", "timeout", "talkAnimationId",
        };

        // ---- 道具排除名单 ----

        /// <summary>
        /// 道具黑名单——与原版 Erringulator 的 BlacklistGoods
        /// （RandomizerData / GeneratorData.json）逐项完全一致（共 208 项）：
        /// 圣杯瓶系列、灵药圣杯瓶、望远镜、提灯、灵马哨笛、记忆的恩惠、
        /// 多人联机道具、姿势动作、赠礼道具等。
        /// 这些道具的效果一旦被错位，游戏功能会直接损坏（无法召唤灵马、无法回血等）。
        /// 注意：维护本清单时请与原版保持同步，不要随意增删。
        /// </summary>
        private static readonly HashSet<int> GoodsBlacklist = new HashSet<int>
        {
            0, 10, 11, 12, 13, 14, 15, 16, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 35, 40, 41, 42, 43, 44,
            60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79,
            90, 91, 92, 93, 94, 98, 99,
            100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111, 112, 113, 114,
            115, 130, 135, 150, 166,
            170, 171, 172, 174, 175, 178, 179, 180, 181, 182, 183, 184,
            250, 251,
            // 红/蓝圣杯瓶全等级。注意：与原版完全一致地只收录
            // 1000-1025 与 1050-1075（1.2.10 起删除了原版没有的中间号段
            // 1026-1049——该号段在 1.16 里并不存在，删除无任何行为影响，
            // 但保证了与原版黑名单逐项相同）。
            1000, 1001, 1002, 1003, 1004, 1005, 1006, 1007, 1008, 1009,
            1010, 1011, 1012, 1013, 1014, 1015, 1016, 1017, 1018, 1019,
            1020, 1021, 1022, 1023, 1024, 1025,
            1050, 1051, 1052, 1053, 1054, 1055, 1056, 1057, 1058, 1059,
            1060, 1061, 1062, 1063, 1064, 1065, 1066, 1067, 1068, 1069,
            1070, 1071, 1072, 1073, 1074, 1075,
            2040,  // 望远镜
            2070,  // 携带照明灯
            9000, 9001, 9002, 9003, 9004, 9005, 9006, 9007, 9008, 9009,
            9010, 9011, 9012, 9013, 9014, 9015, 9016, 9017, 9018, 9019,
            9020, 9021, 9022, 9023, 9024, 9026, 9027, 9028, 9029,
            9030, 9031, 9032, 9033, 9034, 9035, 9036, 9037, 9039,
            9040, 9041, 9042, 9043, 9045, 9046, 9047, 9048, 9049, 9050,
            50200, 50201, 50202, 50203,
            51760, 53090, 53230, 53400, 53630, 53650, 53651, 53652, 53653,
            53654, 53655, 53656, 53657, 53658,
            999999999,
        };

        /// <summary>
        /// 允许参与错位的 goodsType。排除掉明确"不可直接使用/非效果物品"的类型：
        /// 1 = 合成素材，10 = 地图，12 = 制作笔记，14 = 灵药露滴，16/17/18 = 收集品与任务物品。
        /// 3 = 追忆类道具（接肢的追忆、死龙的追忆、DLC 各追忆等 25 件，全表仅此类使用）——
        /// 应要求自 1.2.8 起参与随机化：它们的整套使用字段会与其他道具互相错位。
        /// </summary>
        private static readonly HashSet<int> GoodsUsableTypes = new HashSet<int>
        {
            0, 2, 4, 5, 9, 11, 15, 19, 27, 28,
            3,  // 追忆（Remembrance）类道具
        };

        // ==================== 对话数据健康检查 ====================

        /// <summary>
        /// 1.16 官方原版 TalkParam 的「说话动作配对指纹」（id↔talkAnimationId 对的哈希）。
        ///
        /// 只对"带说话动作的行"取值配对做指纹：旧版（1.2.2/1.2.3）的对话错位
        /// 必然把这些动画值搬离原行，因此该指纹必定改变；而其它工具
        /// （如 Elden Ring Randomizer 只改 5 行的 lipSyncStart）不会触发，
        /// 避免了误报。
        /// </summary>
        private const string VanillaTalkAnimFingerprint = "B729174AC3AB7BBA";

        /// <summary>计算 TalkParam 说话动作配对指纹（格式与诊断工具一致：id:anim 以 | 连接）。</summary>
        private static string ComputeTalkAnimFingerprint(PARAM talk)
        {
            var pairs = talk.Rows
                .Where(x => x.ID > 0 && GoodsInt(x, "talkAnimationId") != -1)
                .OrderBy(x => x.ID)
                .Select(x => x.ID + ":" + GoodsInt(x, "talkAnimationId"));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", pairs)));
            return Convert.ToHexString(hash).Substring(0, 16);
        }

        /// <summary>
        /// 对话数据体检：输入文件的「说话动作配对」若与已验证的原版样本不一致，说明
        /// 它多半曾被本工具旧版本（1.2.2/1.2.3）搬乱过——那种损坏不会随重新
        /// 生成自动复原，部分 NPC（如商人）对话会仍然飞速掠过，此处提醒用户。
        /// 注：其它工具（mod 等）对 TalkParam 的正常修改通常不会改变该指纹；
        /// 若用户明确知道此文件被别的工具改过，可忽略该提醒。
        /// </summary>
        private void CheckTalkRhythmHealth(PARAM talk, RandomizeReport report)
        {
            string fp = ComputeTalkAnimFingerprint(talk);
            if (fp == VanillaTalkAnimFingerprint)
            {
                Log("对话数据体检：说话动作配对与已验证的原版样本一致。");
                return;
            }

            string msg =
                $"【提示】检测到输入文件的 NPC 对话「说话动作配对」与 1.16 原版不一致" +
                $"（当前指纹 {fp}，原版 {VanillaTalkAnimFingerprint}）。" +
                "如果这份文件曾被本工具的旧版本（1.2.2/1.2.3）做过对话随机，这类损坏不会因重新生成而复原，" +
                "部分 NPC（如商人的）对话会飞速掠过——请先「恢复备份」或用干净的原版文件作输入；" +
                "如果它是被 Elden Ring Randomizer 等其它工具正常修改过的文件，可忽略本条提示。";
            Log("警告：" + msg);
            report.Warnings.Add(msg);
        }

        /// <summary>安全读取道具行的整数字段；缺失字段或读取失败返回 -1。</summary>
        private static long GoodsInt(PARAM.Row row, string field)
        {
            try { return Convert.ToInt64(row[field].Value); }
            catch { return -1; }
        }

        /// <summary>
        /// 保守模式判定：只有"带明确使用效果"的可直接使用道具才参与错位。
        /// 排除素材、笔记、地图、露滴、钥匙/内容物、未实装条目，以及黑名单道具。
        ///
        /// 1.2.10 起：不再要求 goodsUseAnim &gt; 0——部分真正可用的消耗品
        /// （苔药 900-960、干肝 1150-1180、生肉丸、DLC 药膳等 19 件）的
        /// 使用动作字段就是 0，但带真实效果（refId_default 等），应当参与。
        /// 判定改为「有明确效果即纳入；254/255 占位动作仍排除」——既无动作
        /// 又无效果的素材/杂项（211 行）依旧被排除在外。
        /// </summary>
        private static bool IsGoodsEligible(PARAM.Row row)
        {
            if (row.ID <= 0) return false;
            if (GoodsBlacklist.Contains(row.ID)) return false;

            if (!GoodsUsableTypes.Contains((int)GoodsInt(row, "goodsType"))) return false;

            // 254/255 是"未实装/不可用"的占位动作
            long anim = GoodsInt(row, "goodsUseAnim");
            if (anim >= 254) return false;

            // 必须带明确的使用效果，否则交换没有意义
            long refDefault = GoodsInt(row, "refId_default");
            long behavior = GoodsInt(row, "behaviorId");
            long spEffect = GoodsInt(row, "spEffectCategory");
            long enableSpEffect = GoodsInt(row, "useEnableSpEffectType");
            bool hasEffect = refDefault > 0 || behavior > 0 || spEffect > 0 || enableSpEffect > 0;
            return hasEffect;
        }

        /// <summary>非保守模式：沿用 Erringulator 的 goodsType == 0 过滤（仍排除黑名单）；追忆（type 3）同样参与。</summary>
        private static bool IsGoodsAnyType0(PARAM.Row row)
        {
            if (row.ID <= 0) return false;
            if (GoodsBlacklist.Contains(row.ID)) return false;
            long type = GoodsInt(row, "goodsType");
            return type == 0 || type == 3;
        }

        private static bool IsMeleeWeapon(PARAM.Row row) =>
            GoodsInt(row, "wepmotionCategory") > 0 &&
            GoodsInt(row, "wepType") is (> 0 and < 50) or (>= 89 and <= 95) &&
            GoodsInt(row, "enableMagic") == 0 && GoodsInt(row, "enableSorcery") == 0 &&
            GoodsInt(row, "enableMiracle") == 0;

        private List<TargetSpec> BuildTargets()
        {
            var list = new List<TargetSpec>();
            if (_settings.RandomizeMagic)
            {
                var fields = MagicBehaviorGroup.Concat(MagicVariantGroup).Concat(MagicSfxFields);
                if (_settings.RandomizeCost) fields = fields.Concat(MagicCostFields);

                list.Add(new TargetSpec
                {
                    ParamName = "Magic",
                    Description = "魔法与祷告",
                    RowFilter = r => _settings.IncludeNpcSpells || r.ID < 53000,
                    Fields = fields.ToArray(),
                });
            }

            if (_settings.RandomizeAshOfWar)
            {
                var fields = _settings.RandomizeCost ? AshBehaviorGroup.Concat(AshCostFields).ToArray() : AshBehaviorGroup;
                list.Add(new TargetSpec
                {
                    ParamName = "SwordArtsParam",
                    Description = "战灰",
                    Fields = fields,
                });
            }

            if (_settings.RandomizeGoods)
            {
                var fields = GoodsEffectGroup.Concat(GoodsSfxFields);
                if (_settings.RandomizeCost) fields = fields.Concat(GoodsCostFields);
                bool conservative = _settings.GoodsConservativeMode;
                list.Add(new TargetSpec
                {
                    ParamName = "EquipParamGoods",
                    Description = conservative ? "道具（仅可直接使用且带效果）" : "道具（常规道具与追忆）",
                    RowFilter = conservative ? (Func<PARAM.Row, bool>)IsGoodsEligible : IsGoodsAnyType0,
                    Fields = fields.ToArray(),
                });
            }

            if (_settings.RandomizeEquipment)
            {
                list.Add(new TargetSpec
                {
                    ParamName = "EquipParamWeapon",
                    Description = "武器效果",
                    RowFilter = r => GoodsInt(r, "wepType") > 0,
                    Fields = WeaponEffectGroup,
                });
            }

            // ---- 附加：武器动作模组（换动画套组；放在最后，避免影响上面各表的随机序列）----
            if (_settings.RandomizeWeaponMoveset)
            {
                list.Add(new TargetSpec
                {
                    ParamName = "EquipParamWeapon",
                    Description = "武器动作模组（用别的武器动画）",
                    RowFilter = IsMeleeWeapon,
                    PoolKey = r => GoodsInt(r, "isDualBlade"),
                    Fields = WeaponMotionGroup,
                });
            }

            // ---- 附加：NPC 对话（说别人的台词）----
            // 【初始版实现（按用户要求回退）】所有有台词的行（msgId > 0）都参与，
            // 不做事后筛选。注意：部分 NPC 对话会飞速掠过（见 TalkContentGroup 注释）。
            if (_settings.RandomizeTalks && _settings.UseLegacyTalkShuffle)
            {
                list.Add(new TargetSpec
                {
                    ParamName = "TalkParam",
                    Description = "NPC 对话（说别人的台词）",
                    RowFilter = r => GoodsInt(r, "msgId") > 0,
                    Fields = TalkContentGroup,
                });
            }

            return list;
        }

        // ==================== 主流程 ====================

        public RandomizeReport Run()
        {
            var sw = Stopwatch.StartNew();
            var report = new RandomizeReport { StartedAt = DateTime.Now };

            _settings.Validate();

            string seed = string.IsNullOrWhiteSpace(_settings.Seed) ? Permute.NewSeed() : _settings.Seed.Trim();
            report.Seed = seed;
            report.Mode = _settings.Mode;
            var rng = new Random(Permute.SeedToInt(seed));
            Log($"种子：{seed}");

            string defDir = EffectRandomizer.ResolveParamdefDir(_settings.ParamdefDir);
            Report("正在载入 paramdef 定义……", 1, 100);
            Log($"paramdef 目录：{defDir}");
            _paramdefs = LoadParamdefs(defDir);
            Log($"已载入 paramdef：{_paramdefs.Count} 个");
            if (_paramdefs.Count == 0)
                throw new InvalidOperationException($"paramdef 目录里没有可用的 *.xml：{defDir}");

            // ---- 输入 / 输出 ----
            string outputDir = string.IsNullOrWhiteSpace(_settings.OutputDir) ? _settings.InputDir : _settings.OutputDir;
            Directory.CreateDirectory(outputDir);
            string outputPath = Path.Combine(outputDir, "regulation.bin");

            // 首次覆盖前保留当时的输出文件，支持原地生成与独立输出目录。
            string bakPath = BackupPathFor(outputPath);
            if (_settings.BackupExisting && File.Exists(outputPath))
            {
                if (!File.Exists(bakPath))
                {
                    try
                    {
                        WriteAtomically(bakPath, path => File.Copy(outputPath, path), overwrite: false);
                        Log($"已备份原始文件：{bakPath}");
                    }
                    catch (IOException) when (File.Exists(bakPath))
                    {
                        Log($"已存在备份，保留不动：{bakPath}");
                    }
                }
                else
                {
                    Log($"已存在备份，保留不动：{bakPath}");
                }
                report.BackupPath = bakPath;
            }
            else if (File.Exists(bakPath))
            {
                report.BackupPath = bakPath;
            }

            // 默认读取当前输入，显式指定时读取输入目录的备份。
            string sourcePath = Path.Combine(_settings.InputDir, "regulation.bin");
            string inputPath = sourcePath;
            string sourceBackup = BackupPathFor(sourcePath);
            report.Source = "输入目录当前文件";

            if (_settings.LoadBackup && File.Exists(sourceBackup))
            {
                inputPath = sourceBackup;
                report.Source = "备份文件（用户选择从备份重算）";
                Log($"按设置从备份重算：{inputPath}");
            }
            else
            {
                Log($"随机化来源：{inputPath}" +
                    (File.Exists(sourceBackup) ? $"（输入目录存在备份 {Path.GetFileName(sourceBackup)}，本次未使用）" : ""));
            }

            if (File.Exists(sourceBackup) && inputPath == sourcePath &&
                new FileInfo(sourcePath).Length != new FileInfo(sourceBackup).Length)
                Log("输入文件与输入备份大小不同。恢复同校准版本的备份后，可从原始参数重新计算。");

            report.InputPath = inputPath;
            report.OutputPath = outputPath;

            // ---- 解密读取 ----
            Report("正在解密 regulation.bin……", 5, 100);
            Log("正在解密并读取 regulation.bin……");
            BND4 regulation = SFUtil.DecryptERRegulation(inputPath);
            report.RegulationVersion = regulation.Version;
            if (inputPath != sourcePath && SFUtil.DecryptERRegulation(sourcePath).Version != regulation.Version)
                throw new InvalidDataException("备份与当前输入的 regulation 校准版本不同。请使用同版本备份。");
            Log($"regulation 校准编号：{regulation.Version}；参数文件 {regulation.Files.Count} 个，压缩方式 {regulation.Compression}。");
            bool checkGoods = !_settings.NoOp && (_settings.RandomizeGoods ||
                (_settings.RandomizeSummons && (_settings.Summons?.Engine ?? SummonEngineMode.Full) == SummonEngineMode.Full &&
                    (_settings.Summons?.RandomizeAshCosts ?? true)));
            byte[] originalGoods = checkGoods ? SafetyAuditor.FindGoods(regulation) : null;

            var byName = new Dictionary<string, BinderFile>(StringComparer.OrdinalIgnoreCase);
            foreach (BinderFile file in regulation.Files)
                byName[Path.GetFileNameWithoutExtension(file.Name)] = file;

            // ---- 逐表错位 ----
            List<TargetSpec> targets = _settings.NoOp ? new List<TargetSpec>() : BuildTargets();
            int targetIndex = 0;

            foreach (TargetSpec spec in targets)
            {
                Report($"正在随机化：{spec.Description}", 10 + 60 * targetIndex / targets.Count, 100);
                targetIndex++;

                ProcessTarget(RequireFile(byName, spec.ParamName), spec, rng, report);
            }

            if (_settings.RandomizeTalks && !_settings.UseLegacyTalkShuffle && !_settings.NoOp)
            {
                Report("正在随机化 NPC 对话……", 70, 100);
                ProcessTalkVoice(byName, seed, report);
            }

            // ---- 附加：随机化召唤物（骨灰/灵体召唤出来的敌人）----
            // 两套引擎：
            //   完整（默认）＝ Elden Ring Summon Randomizer v1.0.8 的完整移植，
            //                 引擎内部自行处理换敌、多召、克隆驯服、倍率与骨灰消耗；
            //   温和       ＝ 1.0.x 的成对错位（不新增行），倍率在这里补上。
            // NoOp（只重打包）模式下所有附加处理一律跳过。
            if (_settings.RandomizeSummons && !_settings.NoOp)
            {
                SummonSettings ss = _settings.Summons ?? new SummonSettings();
                ss.Clamp();

                if (ss.Engine == SummonEngineMode.Full)
                {
                    Report("正在随机化召唤物（完整版：换敌 + 多召 + 驯服）……", 70, 100);
                    var engine = new SummonRandomizerEngine(ss, _paramdefs, Log);
                    SummonRunResult sr = engine.Run(regulation, seed);
                    report.Params.AddRange(sr.Reports);
                    report.Warnings.AddRange(sr.Warnings);
                    if (sr.Skipped) throw new InvalidDataException(string.Join("；", sr.Warnings));
                }
                else
                {
                    BinderFile buddyFile = RequireFile(byName, "BuddyParam");
                    Report("正在随机化召唤物（温和：成对错位）……", 70, 100);
                    ParamReport pr = ProcessBuddySummon(buddyFile, rng, report, ss);
                    if (pr != null) report.Params.Add(pr);

                    // 温和模式的倍率（完整模式的倍率由引擎内部处理）
                    if (ss.ApplyMultipliers)
                    {
                        ApplyMildModeSummonTuning(ss, byName, buddyFile, report);
                    }
                }
            }

            // ---- 附加：解除战灰的武器类型限制（让任何武器都能装任意战灰）----
            if (_settings.UnlockAshOfWarForAllWeapons && !_settings.NoOp)
            {
                ParamReport pr = ProcessGemUnlock(RequireFile(byName, "EquipParamGem"), report);
                if (pr != null) report.Params.Add(pr);
            }

            // ---- 附加：武器挂载的战灰错位 ----
            if (_settings.RandomizeWeaponAshLink && !_settings.NoOp)
            {
                ProcessWeaponAshLinks(RequireFile(byName, "EquipParamWeapon"),
                    RequireFile(byName, "SwordArtsParam"), rng, report);
            }

            if (_settings.RandomizeEquipment && !_settings.NoOp)
            {
                report.Params.Add(ProcessAccessoryEffects(byName, rng, report));
                if (_settings.RandomizeAttackElements)
                    ProcessAttackElements(byName, rng, report);
            }

            if (!_settings.NoOp && (_settings.RandomizeEnemyResist || _settings.RandomizeEnemyToughness))
                ProcessEnemyCombat(RequireFile(byName, "NpcParam"), rng, report);

            // 先在同一目录写出并读回，验证通过后再替换目标文件。
            WriteAtomically(outputPath, path =>
            {
                Report("正在重新打包并加密……", 85, 100);
                Log("正在重新打包并加密……");
                SFUtil.EncryptERRegulation(path, regulation, zstdLevel: 15);

                Report("正在自检输出文件……", 95, 100);
                BND4 verify = SFUtil.DecryptERRegulation(path);
                Log($"自检：重新读取成功，参数文件 {verify.Files.Count} 个");
                if (verify.Version != regulation.Version || verify.Files.Count != regulation.Files.Count)
                    throw new InvalidDataException("自检发现校准编号或参数文件数量不一致。");

                for (int i = 0; i < verify.Files.Count; i++)
                {
                    BinderFile expected = regulation.Files[i];
                    BinderFile actual = verify.Files[i];
                    if (actual.ID != expected.ID || actual.Name != expected.Name || actual.Flags != expected.Flags ||
                        !actual.Bytes.AsSpan().SequenceEqual(expected.Bytes))
                        throw new InvalidDataException($"自检发现 {Path.GetFileName(expected.Name)} 与打包前的数据不一致。");
                }

                if (checkGoods)
                {
                    SafetyCheckReport safety = SafetyAuditor.CheckGoods(originalGoods, SafetyAuditor.FindGoods(verify), _paramdefs);
                    report.Safety = safety;
                    if (safety.Errors.Count > 0)
                    {
                        Log("关键道具自检未能完成：" + string.Join("；", safety.Errors));
                        throw new InvalidDataException("关键道具自检失败：" + string.Join("；", safety.Errors));
                    }
                    else if (safety.Passed)
                    {
                        Log($"关键道具自检：{safety.TotalChecked} 项受保护物品全部未被改动（含灵马哨笛、望远镜、携带照明灯、圣杯瓶）。");
                    }
                    else
                    {
                        Log($"关键道具自检：{safety.ChangedCount}/{safety.TotalChecked} 项被改动（异常！）");
                        foreach (SafetyCheckItem it in safety.Items.Where(i => i.Changed))
                            Log($"  !! {it.Name}(ID {it.ID}) 被改动 {it.ChangedFields} 个字段：{string.Join("；", it.Details)}");
                        throw new InvalidDataException($"关键道具自检失败：{safety.ChangedCount} 项受保护物品被改动。");
                    }
                }
            }, overwrite: true);
            Log($"已写出：{outputPath}");

            sw.Stop();
            report.Elapsed = sw.Elapsed;
            Report("完成", 100, 100);
            Log($"完成，用时 {sw.Elapsed.TotalSeconds:F1} 秒");
            return report;
        }

        private static void WriteAtomically(string path, Action<string> write, bool overwrite)
        {
            string temporaryPath = Path.Combine(Path.GetDirectoryName(path), $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                write(temporaryPath);
                File.Move(temporaryPath, path, overwrite);
            }
            finally
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static void RestoreRegulationBackup(string target)
        {
            target = Path.GetFullPath(target);
            string backup = BackupPathFor(target);
            string version = SFUtil.DecryptERRegulation(backup).Version;
            if (File.Exists(target) && SFUtil.DecryptERRegulation(target).Version != version)
                throw new InvalidDataException("备份与当前文件的 regulation 校准版本不同。");
            WriteAtomically(target, path => File.Copy(backup, path), overwrite: true);
        }

        /// <summary>首选 regulation.bin.bak，同时兼容旧版的备份文件名。</summary>
        public static string BackupPathFor(string path)
        {
            string dir = Path.GetDirectoryName(path);
            string primary = Path.Combine(dir ?? "", Path.GetFileName(path) + ".bak");
            if (File.Exists(primary)) return primary;

            string legacy = Path.Combine(dir ?? "", $"{Path.GetFileNameWithoutExtension(path)}-erringulator-backup{Path.GetExtension(path)}");
            return File.Exists(legacy) ? legacy : primary;
        }

        private static BinderFile RequireFile(Dictionary<string, BinderFile> files, string name) =>
            files.TryGetValue(name, out BinderFile file) ? file :
                throw new InvalidDataException($"regulation.bin 缺少已启用功能所需的参数表：{name}");

        private PARAM ReadRequiredParam(BinderFile file)
        {
            PARAM param = PARAM.Read(file.Bytes);
            if (!param.ApplyParamdefCarefully(_paramdefs))
                throw new InvalidDataException($"参数表 {Path.GetFileName(file.Name)} 无匹配定义" +
                    $"（{param.ParamType}，数据版本 {param.ParamdefDataVersion}，行长 {param.DetectedSize}）。");
            return param;
        }

        private void ProcessTarget(BinderFile file, TargetSpec spec, Random rng, RandomizeReport report)
        {
            PARAM param = ReadRequiredParam(file);
            if (spec.ParamName == "TalkParam")
                CheckTalkRhythmHealth(param, report);

            ParamReport result = ProcessParam(param, spec, rng);
            if (result.AffectedRows > 0) file.Bytes = param.Write();
            report.Params.Add(result);
        }

        private void ProcessWeaponAshLinks(BinderFile weaponFile, BinderFile artsFile, Random rng, RandomizeReport report)
        {
            PARAM weapons = ReadRequiredParam(weaponFile);
            PARAM arts = ReadRequiredParam(artsFile);
            var skillIds = arts.Rows.Where(r => r.ID > 0).Select(r => r.ID).ToHashSet();
            var index = BuildFieldIndex(weapons);
            int type = index["wepType"];
            int skill = index["swordArtsParamId"];
            int changed = 0;

            foreach (var pool in weapons.Rows.Where(r => r.ID > 0 && Convert.ToInt32(r.Cells[type].Value) > 0 &&
                skillIds.Contains(Convert.ToInt32(r.Cells[skill].Value))).GroupBy(r => r.Cells[type].Value))
            {
                // 同类武器中相同的原战技共用映射，避免强化、质变版本得到不同战技。
                var slots = pool.GroupBy(r => Convert.ToInt32(r.Cells[skill].Value)).ToArray();
                if (slots.Length < 2) continue;
                int[] permutation = Permute.BuildPermutation(slots.Length, _settings.Mode, _settings.ShiftAmount, rng);
                for (int i = 0; i < slots.Length; i++)
                {
                    if (permutation[i] == i) continue;
                    foreach (PARAM.Row row in slots[i])
                    {
                        row.Cells[skill].Value = slots[permutation[i]].Key;
                        changed++;
                    }
                }
            }

            if (changed > 0) weaponFile.Bytes = weapons.Write();
            Log($"武器自带战灰：{changed} 行实际变化。");
            report.Params.Add(new ParamReport
            {
                ParamName = "EquipParamWeapon",
                ParamType = weapons.ParamType,
                Description = "武器自带战灰",
                TotalRows = weapons.Rows.Count,
                AffectedRows = changed,
                AffectedFields = 1,
            });
        }

        private static Dictionary<string, int> BuildFieldIndex(PARAM param)
        {
            var fields = param.AppliedParamdef.Fields;
            var index = new Dictionary<string, int>(fields.Count, StringComparer.Ordinal);
            for (int i = 0; i < fields.Count; i++)
                index[fields[i].InternalName] = i;
            return index;
        }

        private ParamReport ProcessParam(PARAM param, TargetSpec spec, Random rng)
        {
            var pr = new ParamReport
            {
                ParamName = spec.ParamName,
                ParamType = param.ParamType,
                TotalRows = param.Rows.Count,
                Description = spec.Description,
            };

            var fieldIndex = BuildFieldIndex(param);

            // 排除 ID<=0 的空槽位：给未使用的行写入数据没有意义
            PARAM.Row[] rows = param.Rows.Where(r => r.ID > 0 && spec.RowFilter(r)).ToArray();
            string[] fields = spec.Fields;
            var missing = fields.Where(f => !fieldIndex.ContainsKey(f)).ToArray();
            if (missing.Length > 0)
                throw new InvalidDataException($"{spec.ParamName} / {spec.Description} 缺少字段：" +
                    string.Join(", ", missing));

            if (rows.Length < 2)
            {
                Log($"{spec.Description}（{spec.ParamName}）：只有 {rows.Length} 行符合条件，未执行置换。");
                return pr;
            }

            var changedRows = new HashSet<int>();
            var values = new object[rows.Length];
            foreach (var pool in rows.GroupBy(spec.PoolKey))
            {
                PARAM.Row[] eligible = pool.ToArray();
                if (eligible.Length < 2) continue;
                int[] perm = Permute.BuildPermutation(eligible.Length, _settings.Mode, _settings.ShiftAmount, rng);
                foreach (string field in fields)
                    PermuteField(eligible, fieldIndex[field], perm, values, changedRows);
            }
            pr.AppliedFields.AddRange(fields);

            pr.AffectedRows = changedRows.Count;
            pr.AffectedFields = pr.AppliedFields.Count;
            Log($"{spec.Description}（{spec.ParamName}）：{rows.Length} 行参与，{pr.AffectedRows} 行实际变化。");
            return pr;
        }

        private static void PermuteField(IReadOnlyList<PARAM.Row> rows, int field, int[] permutation,
            object[] values, HashSet<int> changedRows = null)
        {
            for (int i = 0; i < rows.Count; i++) values[i] = rows[i].Cells[field].Value;
            for (int i = 0; i < rows.Count; i++)
            {
                object source = values[permutation[i]];
                if (Equals(values[i], source) || (values[i] is byte[] currentBytes &&
                    source is byte[] sourceBytes && currentBytes.AsSpan().SequenceEqual(sourceBytes))) continue;
                rows[i].Cells[field].Value = source;
                changedRows?.Add(rows[i].ID);
            }
        }

        private void ProcessTalkVoice(Dictionary<string, BinderFile> byName, string seed, RandomizeReport report)
        {
            string bundlePath = string.IsNullOrWhiteSpace(_settings.TalkMessageBundle)
                ? DialogueSubtitles.FindSimplifiedChineseBundle(_settings.InputDir)
                : _settings.TalkMessageBundle;
            if (bundlePath == null)
            {
                string warning = "NPC 对话随机已跳过：输入目录的 msg\\zhocn 未找到字幕包。请指定已解包的本机字幕包。";
                report.Warnings.Add(warning);
                Log(warning);
                return;
            }

            DialogueSubtitles subtitles;
            try
            {
                subtitles = DialogueSubtitles.Load(bundlePath);
            }
            catch (DllNotFoundException ex)
            {
                string warning = $"NPC 对话随机已跳过：无法解压字幕包 {bundlePath}，请确认本机的 Steam 游戏安装完整。{ex.Message}";
                report.Warnings.Add(warning);
                Log(warning);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
            {
                string warning = $"NPC 对话随机已跳过：无法读取字幕包 {bundlePath}。{ex.Message}";
                report.Warnings.Add(warning);
                Log(warning);
                return;
            }
            Log($"对白字幕包：{bundlePath}");

            BinderFile file = RequireFile(byName, "TalkParam");
            PARAM talk = ReadRequiredParam(file);
            var index = BuildFieldIndex(talk);
            string[] requiredFields = { "lipSyncStart", "returnPos", "isForceDisp" };
            var missing = TalkVoiceFields.Concat(TalkDefaultFields).Concat(requiredFields)
                .Where(field => !index.ContainsKey(field)).ToArray();
            if (missing.Length > 0)
            {
                throw new InvalidDataException($"NPC 对话随机：TalkParam 缺少 {string.Join("、", missing)}。");
            }

            CheckTalkRhythmHealth(talk, report);
            int[] voices = TalkVoiceFields.Select(field => index[field]).ToArray();
            int[] defaults = TalkDefaultFields.Select(field => index[field]).ToArray();
            int lipSync = index["lipSyncStart"];
            int returnPos = index["returnPos"];
            int forceDisplay = index["isForceDisp"];
            var pools = new Dictionary<(int RowGroup, int VoiceGroup, int FemaleVoiceGroup, int LipSync,
                int SubtitleLength, int FemaleSubtitleLength), List<PARAM.Row>>();
            int invalidTextRows = 0;

            foreach (PARAM.Row row in talk.Rows)
            {
                if (row.ID <= 0) continue;
                int msg = Convert.ToInt32(row.Cells[voices[0]].Value, CultureInfo.InvariantCulture);
                int voice = Convert.ToInt32(row.Cells[voices[1]].Value, CultureInfo.InvariantCulture);
                int femaleMsg = Convert.ToInt32(row.Cells[voices[2]].Value, CultureInfo.InvariantCulture);
                int femaleVoice = Convert.ToInt32(row.Cells[voices[3]].Value, CultureInfo.InvariantCulture);
                int lipSyncStart = Convert.ToInt32(row.Cells[lipSync].Value, CultureInfo.InvariantCulture);
                if (msg <= 0 || msg != voice || femaleMsg != femaleVoice || femaleMsg < -1 ||
                    (lipSyncStart != -1 && lipSyncStart != 0) ||
                    Convert.ToInt32(row.Cells[returnPos].Value, CultureInfo.InvariantCulture) != 0 ||
                    Convert.ToInt32(row.Cells[forceDisplay].Value, CultureInfo.InvariantCulture) != 0 ||
                    defaults.Any(field => Convert.ToDouble(row.Cells[field].Value, CultureInfo.InvariantCulture) != -1))
                    continue;

                int length = subtitles.GetLengthBand(msg);
                int femaleLength = femaleMsg > 0 ? subtitles.GetLengthBand(femaleMsg, female: true) : length;
                if (length == 0 || femaleLength == 0)
                {
                    invalidTextRows++;
                    continue;
                }

                // Keep both the TalkParam sequence and voice ID prefixes together.
                // These prefixes are deliberately narrower than a character's voice bank.
                var key = (row.ID / 100, voice / 1000, femaleVoice > 0 ? femaleVoice / 1000 : -1,
                    lipSyncStart, length, femaleLength);
                if (!pools.TryGetValue(key, out var rows))
                    pools[key] = rows = new List<PARAM.Row>();
                rows.Add(row);
            }

            var changedRows = new HashSet<int>();
            int pooledRows = 0;
            int affectedFields = 0;
            foreach (var (key, rows) in pools.OrderBy(pair => pair.Key))
            {
                if (rows.Count < 2) continue;
                string poolSeed = FormattableString.Invariant(
                    $"{seed}|talk|{key.RowGroup}|{key.VoiceGroup}|{key.FemaleVoiceGroup}|{key.LipSync}|{key.SubtitleLength}|{key.FemaleSubtitleLength}");
                var rng = new Random(Permute.SeedToInt(poolSeed));
                int[] permutation = Permute.BuildPermutation(rows.Count, _settings.Mode, _settings.ShiftAmount, rng);
                var values = new object[rows.Count];
                int fields = key.FemaleVoiceGroup >= 0 ? 4 : 2;
                for (int i = 0; i < fields; i++)
                    PermuteField(rows, voices[i], permutation, values, changedRows);
                pooledRows += rows.Count;
                affectedFields = Math.Max(affectedFields, fields);
            }

            if (pooledRows == 0) report.Warnings.Add("NPC 对话随机：相容对白不足。");
            if (changedRows.Count > 0) file.Bytes = talk.Write();
            report.Params.Add(new ParamReport
            {
                ParamName = "TalkParam",
                ParamType = talk.ParamType,
                Description = "NPC 对话（台词与语音）",
                TotalRows = talk.Rows.Count,
                AffectedRows = changedRows.Count,
                AffectedFields = affectedFields,
            });
            Log($"NPC 对话：排除 {invalidTextRows} 行缺失或无效字幕，{pooledRows} 行参与，{changedRows.Count} 行实际变化。");
        }

        /// <summary>
        /// 温和模式的召唤物数值调整（完整模式由引擎内部处理）：
        /// 血量和伤害调整加强化效果，FP 调整引用的友方 NPC。
        /// </summary>
        private void ApplyMildModeSummonTuning(SummonSettings ss,
            Dictionary<string, BinderFile> byName, BinderFile buddyFile, RandomizeReport report)
        {
            // 读取骨灰当前引用的强化效果系列。
            if ((Math.Abs(ss.HpMultiplier - 1.0) > 0.0001 || Math.Abs(ss.DamageMultiplier - 1.0) > 0.0001) &&
                byName.TryGetValue("SpEffectParam", out BinderFile spFile))
            {
                PARAM sp = PARAM.Read(spFile.Bytes);
                if (sp.ApplyParamdefCarefully(_paramdefs))
                {
                    int n = SummonTuner.ApplyRateDeltas(ReadRequiredParam(buddyFile), sp, ss.HpMultiplier, ss.DamageMultiplier, Log);
                    if (n > 0)
                    {
                        spFile.Bytes = sp.Write();
                        report.Params.Add(new ParamReport
                        {
                            ParamName = "SpEffectParam",
                            ParamType = sp.ParamType,
                            Description = $"召唤物强化倍率（血量 ×{ss.HpMultiplier:0.##}，伤害 ×{ss.DamageMultiplier:0.##}）",
                            TotalRows = sp.Rows.Count,
                            AffectedRows = n,
                            AffectedFields = 6,
                        });
                    }
                }
                else
                {
                    report.Warnings.Add("SpEffect 无匹配 paramdef，召唤物倍率未应用。");
                }
            }

            // FP 倍率：只影响 Buddy 引用到的 NPC
            if (Math.Abs(ss.FpMultiplier - 1.0) > 0.0001 &&
                byName.TryGetValue("NpcParam", out BinderFile npcFile))
            {
                PARAM buddy = PARAM.Read(buddyFile.Bytes);
                PARAM npcParam = PARAM.Read(npcFile.Bytes);
                if (buddy.ApplyParamdefCarefully(_paramdefs) && npcParam.ApplyParamdefCarefully(_paramdefs))
                {
                    int n = SummonTuner.ApplyMpToReferenced(buddy, npcParam, ss.FpMultiplier);
                    if (n > 0)
                    {
                        npcFile.Bytes = npcParam.Write();
                        report.Params.Add(new ParamReport
                        {
                            ParamName = "NpcParam",
                            ParamType = npcParam.ParamType,
                            Description = $"召唤物 FP 倍率（×{ss.FpMultiplier:0.##}）",
                            TotalRows = npcParam.Rows.Count,
                            AffectedRows = n,
                            AffectedFields = 1,
                        });
                    }
                }
            }
        }

        private ParamReport ProcessAccessoryEffects(Dictionary<string, BinderFile> byName,
            Random rng, RandomizeReport report)
        {
            PARAM accessories = ReadRequiredParam(RequireFile(byName, "EquipParamAccessory"));
            BinderFile spFile = RequireFile(byName, "SpEffectParam");
            PARAM effects = ReadRequiredParam(spFile);
            var byId = effects.Rows.ToDictionary(row => row.ID);
            var rows = new List<PARAM.Row>();

            // 同时保留显式引用和按护符 ID 定位效果的路径。多效果护符保留原组合。
            foreach (PARAM.Row accessory in accessories.Rows.OrderBy(r => r.ID))
            {
                long canonicalId = 310000L + (accessory.ID - 1000L) * 10;
                if (accessory.ID < 1000 || canonicalId > int.MaxValue ||
                    GoodsInt(accessory, "refCategory") != 2 || GoodsInt(accessory, "refId") != canonicalId ||
                    GoodsInt(accessory, "residentSpEffectId1") > 0 || GoodsInt(accessory, "residentSpEffectId2") > 0 ||
                    GoodsInt(accessory, "residentSpEffectId3") > 0 || GoodsInt(accessory, "residentSpEffectId4") > 0)
                    continue;

                if (byId.TryGetValue((int)canonicalId, out PARAM.Row effect))
                    rows.Add(effect);
            }

            var result = new ParamReport
            {
                ParamName = "SpEffectParam",
                ParamType = effects.ParamType,
                Description = "单效果护符",
                TotalRows = effects.Rows.Count,
                AffectedFields = effects.AppliedParamdef.Fields.Count,
            };
            if (rows.Count >= 2)
            {
                int[] perm = Permute.BuildPermutation(rows.Count, _settings.Mode, _settings.ShiftAmount, rng);
                var changed = new HashSet<int>();
                var values = new object[rows.Count];
                for (int field = 0; field < result.AffectedFields; field++)
                    PermuteField(rows, field, perm, values, changed);
                result.AffectedRows = changed.Count;
                if (changed.Count > 0) spFile.Bytes = effects.Write();
            }

            Log($"单效果护符：{rows.Count} 个参与，{result.AffectedRows} 个实际变化。");
            if (rows.Count < 2) report.Warnings.Add("可配对的单效果护符不足 2 个。");
            return result;
        }

        /// <summary>
        /// 温和模式的召唤物随机化：把 BuddyParam 里每个召唤条目的
        /// 「npcParamId + npcThinkParamId」成对错位。成对搬家保证「敌人外观」与
        /// 「它的 AI」始终配套，于是某个骨灰会召唤出另一个骨灰原本的敌人，
        /// 而不会出现有模型没 AI 的哑弹。不新增/克隆任何行。
        /// </summary>
        private ParamReport ProcessBuddySummon(BinderFile file, Random rng, RandomizeReport report, SummonSettings ss)
        {
            PARAM param = ReadRequiredParam(file);
            var fieldIndex = BuildFieldIndex(param);

            string[] pairFields = ss.RandomizeRidden
                ? new[] { "npcParamId", "npcThinkParamId", "npcPlayerInitParamId", "generateAnimId",
                    "npcParamId_ridden", "npcThinkParamId_ridden" }
                : new[] { "npcParamId", "npcThinkParamId", "npcPlayerInitParamId", "generateAnimId" };
            foreach (string f in pairFields)
            {
                if (!fieldIndex.ContainsKey(f))
                {
                    throw new InvalidDataException($"BuddyParam 缺少字段 {f}，无法随机化召唤物。");
                }
            }

            // 只取真正有召唤物配置的行（npcParamId 有效）
            PARAM.Row[] rows = param.Rows
                .Where(r => r.ID > 0 && r.ID / 100 != SummonRandomizerEngine.MimicBuddyId / 100 &&
                    GoodsInt(r, "npcParamId") > 0 && GoodsInt(r, "npcThinkParamId") > 0)
                .ToArray();

            if (rows.Length < 2)
            {
                Log("跳过 召唤物随机化（有效召唤条目不足）");
                return null;
            }

            // 按池范围分组错位
            List<PARAM.Row[]> groups;
            if (ss.Pool == SummonPoolScope.SameSegment)
            {
                groups = rows.GroupBy(r => r.ID / 1000000)
                             .Select(g => g.ToArray())
                             .Where(g => g.Length >= 2)
                             .ToList();
            }
            else
            {
                groups = new List<PARAM.Row[]> { rows };
            }

            var changed = new HashSet<int>();
            var values = new object[rows.Length];
            foreach (PARAM.Row[] group in groups)
            {
                int[] perm = Permute.BuildPermutation(group.Length, _settings.Mode, _settings.ShiftAmount, rng);
                foreach (string field in pairFields)
                    PermuteField(group, fieldIndex[field], perm, values, changed);
            }

            int touched = changed.Count;
            if (touched == 0)
            {
                Log("跳过 召唤物随机化（没有可错位的分组）");
                return null;
            }

            file.Bytes = param.Write();

            var pr = new ParamReport
            {
                ParamName = "BuddyParam",
                ParamType = param.ParamType,
                Description = ss.Pool == SummonPoolScope.SameSegment
                    ? "召唤物（温和：同编号组内错位）"
                    : "召唤物（温和：全池错位）",
                TotalRows = param.Rows.Count,
                AffectedRows = touched,
                AffectedFields = pairFields.Length,
            };
            pr.AppliedFields.AddRange(pairFields);

            Log($"已随机化 召唤物（BuddyParam）：{touched} 个召唤条目，池范围={(ss.Pool == SummonPoolScope.SameSegment ? "同编号组" : "全部")}，" +
                $"npcParamId 与 npcThinkParamId 成对错位。");
            return pr;
        }

        /// <summary>
        /// 解除战灰的武器类型限制：把 EquipParamGem 中所有 canMountWep_* 开关置为 1。
        /// 这是「Unlocked Ashes of War」类 mod 的唯一机制——战灰能否装到某类武器上，
        /// 完全由这些开关决定；置 1 后任意武器都能装备任意战灰。
        /// </summary>
        private ParamReport ProcessGemUnlock(BinderFile file, RandomizeReport report)
        {
            PARAM param = ReadRequiredParam(file);

            PARAMDEF def = param.AppliedParamdef;
            int[] mountFields = def.Fields
                .Select((f, i) => (f.InternalName, Index: i))
                .Where(x => x.InternalName.StartsWith("canMountWep_", StringComparison.Ordinal))
                .Select(x => x.Index)
                .ToArray();

            if (mountFields.Length == 0)
            {
                throw new InvalidDataException("EquipParamGem 缺少 canMountWep_* 字段。");
            }

            int rowsTouched = 0;
            int cellsSet = 0;
            foreach (PARAM.Row row in param.Rows)
            {
                if (row.ID <= 0) continue;
                bool touched = false;
                foreach (int idx in mountFields)
                {
                    if (def.Fields[idx].DisplayType == PARAMDEF.DefType.dummy8) continue;
                    object cur = row.Cells[idx].Value;
                    if (cur is byte b && b == 1) continue;
                    if (cur is sbyte sb && sb == 1) continue;
                    try
                    {
                        row.Cells[idx].Value = Convert.ToByte(1);
                        cellsSet++;
                        touched = true;
                    }
                    catch { /* 无法写入的字段跳过 */ }
                }
                if (touched) rowsTouched++;
            }

            file.Bytes = param.Write();

            var pr = new ParamReport
            {
                ParamName = "EquipParamGem",
                ParamType = param.ParamType,
                Description = "解除战灰武器限制",
                TotalRows = param.Rows.Count,
                AffectedRows = rowsTouched,
                AffectedFields = mountFields.Length,
            };
            pr.AppliedFields.Add("canMountWep_* 全部置 1");

            Log($"已解除战灰武器限制（EquipParamGem）：{rowsTouched} 行 × {mountFields.Length} 个 canMountWep_* 开关，共写入 {cellsSet} 处。");
            return pr;
        }

        // ==================== paramdef 载入 ====================

        private void ProcessAttackElements(Dictionary<string, BinderFile> byName,
            Random rng, RandomizeReport report)
        {
            string[] damage = { "atkMag", "atkFire", "atkThun", "atkDark" };
            string[] correction = { "atkMagCorrection", "atkFireCorrection", "atkThunCorrection", "atkDarkCorrection" };

            foreach (string table in new[] { "AtkParam_Pc", "AtkParam_Npc" })
            {
                BinderFile file = RequireFile(byName, table);
                PARAM atk = ReadRequiredParam(file);
                var indices = BuildFieldIndex(atk);
                int[] damageIndices = damage.Select(f => indices[f]).ToArray();
                int[] correctionIndices = correction.Select(f => indices[f]).ToArray();
                var damageValues = new object[damage.Length];
                var correctionValues = new object[correction.Length];
                int touched = 0;

                foreach (PARAM.Row row in atk.Rows)
                {
                    if (row.ID <= 0) continue;
                    for (int i = 0; i < damageIndices.Length; i++)
                    {
                        damageValues[i] = row.Cells[damageIndices[i]].Value;
                        correctionValues[i] = row.Cells[correctionIndices[i]].Value;
                    }
                    if (damageValues.All(v => Convert.ToDouble(v) == 0)) continue;

                    int shift = rng.Next(1, damageIndices.Length);
                    bool changed = false;
                    for (int i = 0; i < damageIndices.Length; i++)
                    {
                        int source = (i + shift) % damageIndices.Length;
                        changed |= !Equals(damageValues[i], damageValues[source]) ||
                            !Equals(correctionValues[i], correctionValues[source]);
                        row.Cells[damageIndices[i]].Value = damageValues[source];
                        row.Cells[correctionIndices[i]].Value = correctionValues[source];
                    }
                    if (changed) touched++;
                }

                if (touched > 0) file.Bytes = atk.Write();
                Log($"攻击判定元素（{table}）：{touched} 行实际变化。");
                var result = new ParamReport
                {
                    ParamName = table,
                    ParamType = atk.ParamType,
                    Description = "攻击判定元素",
                    TotalRows = atk.Rows.Count,
                    AffectedRows = touched,
                    AffectedFields = damage.Length + correction.Length,
                };
                result.AppliedFields.AddRange(damage);
                result.AppliedFields.AddRange(correction);
                report.Params.Add(result);
            }
        }

        private static readonly string[] DamageRates =
        {
            "neutralDamageCutRate", "slashDamageCutRate", "blowDamageCutRate", "thrustDamageCutRate",
            "magicDamageCutRate", "fireDamageCutRate", "thunderDamageCutRate", "darkDamageCutRate",
        };

        private static readonly string[][] StatusResistance =
        {
            new[] { "resist_poison", "resistCorrectId_poison" },
            new[] { "resist_desease", "resistCorrectId_disease" },
            new[] { "resist_blood", "resistCorrectId_blood" },
            new[] { "resist_curse", "resistCorrectId_curse" },
            new[] { "resist_sleep", "resistCorrectId_sleep" },
            new[] { "resist_madness", "resistCorrectId_madness" },
            new[] { "resist_freeze", "resistCorrectId_freeze" },
        };

        private static bool IsBossRow(PARAM.Row row) =>
            GoodsInt(row, "npcType") == 1 || GoodsInt(row, "isSoulGetByBoss") == 1;

        private void ProcessEnemyCombat(BinderFile file, Random rng, RandomizeReport report)
        {
            PARAM npc = ReadRequiredParam(file);
            var enemies = npc.Rows.Where(r => r.ID > 0 &&
                !(r.Name ?? "").StartsWith(SummonRandomizerEngine.CloneNamePrefix, StringComparison.Ordinal) &&
                (IsBossRow(r) || GoodsInt(r, "behaviorVariationId") > 10000)).ToArray();
            var boss = enemies.Where(IsBossRow).ToArray();
            var normal = enemies.Where(r => !IsBossRow(r)).ToArray();
            var fieldIndex = BuildFieldIndex(npc);
            bool changed = false;

            void Apply(string description, bool wantBoss, bool wantNormal,
                IEnumerable<(string[] Fields, Func<PARAM.Row, bool> Eligible)> groups)
            {
                var result = new ParamReport
                {
                    ParamName = "NpcParam",
                    ParamType = npc.ParamType,
                    Description = description,
                    TotalRows = npc.Rows.Count,
                };
                var changedBoss = new HashSet<int>();
                var changedNormal = new HashSet<int>();
                void ApplyPool(PARAM.Row[] pool, string[] fields, HashSet<int> changedRows)
                {
                    if (pool.Length < 2) return;
                    int[] perm = Permute.BuildPermutation(pool.Length, _settings.Mode, _settings.ShiftAmount, rng);
                    var values = new object[pool.Length];
                    foreach (string field in fields)
                        PermuteField(pool, fieldIndex[field], perm, values, changedRows);
                }

                foreach (var (fields, eligible) in groups)
                {
                    var missing = fields.Where(f => !fieldIndex.ContainsKey(f)).ToArray();
                    if (missing.Length > 0)
                        throw new InvalidDataException($"NpcParam / {description} 缺少字段：{string.Join(", ", missing)}");
                    if (wantBoss) ApplyPool(boss.Where(eligible).ToArray(), fields, changedBoss);
                    if (wantNormal) ApplyPool(normal.Where(eligible).ToArray(), fields, changedNormal);
                    result.AppliedFields.AddRange(fields);
                }

                result.AffectedRows = changedBoss.Count + changedNormal.Count;
                result.AffectedFields = result.AppliedFields.Count;
                changed |= result.AffectedRows > 0;
                Log($"{description}：Boss {changedBoss.Count} 行，非 Boss {changedNormal.Count} 行实际变化。");
                report.Params.Add(result);
            }

            if (_settings.RandomizeEnemyResist)
            {
                var groups = new List<(string[] Fields, Func<PARAM.Row, bool> Eligible)>();
                foreach (string field in DamageRates)
                    groups.Add((new[] { field }, r => GoodsDouble(r, field) > 0));
                foreach (string[] fields in StatusResistance)
                    groups.Add((fields, r => GoodsInt(r, fields[0]) is > 0 and < 999));
                Apply("敌人常态伤害减伤与异常抗性",
                    _settings.EnemyResistScope.HasFlag(EnemyResistScope.Boss),
                    _settings.EnemyResistScope.HasFlag(EnemyResistScope.NonBoss), groups);
            }

            if (_settings.RandomizeEnemyToughness)
            {
                var groups = new (string[] Fields, Func<PARAM.Row, bool> Eligible)[]
                {
                    (new[] { "toughness", "toughnessRecoverCorrection" }, _ => true),
                    (new[] { "superArmorDurability", "superArmorRecoverCorrection", "saRecoveryRate" },
                        r => GoodsDouble(r, "superArmorDurability") > 0),
                };
                Apply("敌人韧性与架势耐久",
                    _settings.EnemyToughnessScope.HasFlag(EnemyToughnessScope.Boss),
                    _settings.EnemyToughnessScope.HasFlag(EnemyToughnessScope.NonBoss), groups);
            }

            if (changed) file.Bytes = npc.Write();
        }

        /// <summary>安全读 double（单元格可能为 int/uint/float 等类型）。</summary>
        private static double GoodsDouble(PARAM.Row row, string field)
        {
            try { return Convert.ToDouble(row[field].Value, CultureInfo.InvariantCulture); }
            catch { return 0.0; }
        }

        public static string ResolveParamdefDir(string explicitDir = null)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(explicitDir))
            {
                string path = Path.GetFullPath(explicitDir);
                if (Directory.Exists(path) && Directory.EnumerateFiles(path, "*.xml").Any()) return path;
                throw new DirectoryNotFoundException($"指定的 paramdef 目录不存在或没有 XML：{path}");
            }

            string baseDir = AppContext.BaseDirectory;
            candidates.Add(Path.Combine(baseDir, "paramdefs"));
            candidates.Add(Path.Combine(baseDir, "res", "defs"));
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "paramdefs"));
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "res", "defs"));
            // exe 的上一级目录（发布包里 exe 与 paramdefs 通常同层）
            string parent = Path.GetFullPath(Path.Combine(baseDir, ".."));
            candidates.Add(Path.Combine(parent, "paramdefs"));
            candidates.Add(Path.Combine(parent, "res", "defs"));

            foreach (string c in candidates)
            {
                try
                {
                    if (Directory.Exists(c) && Directory.GetFiles(c, "*.xml").Length > 0)
                        return c;
                }
                catch { /* 忽略不可访问的候选目录 */ }
            }

            throw new DirectoryNotFoundException(
                "找不到 paramdef 定义目录（需要包含 *.xml）。已尝试：\n" + string.Join("\n", candidates));
        }

        private static List<PARAMDEF> LoadParamdefs(string dir)
        {
            var list = new List<PARAMDEF>();
            foreach (string f in Directory.GetFiles(dir, "*.xml"))
            {
                try { list.Add(PARAMDEF.XmlDeserialize(f)); }
                catch { /* 个别 XML 解析失败不影响整体 */ }
            }
            return list;
        }
    }
}
