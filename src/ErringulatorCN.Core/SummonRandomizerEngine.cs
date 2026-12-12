using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SoulsFormats;

namespace ErringulatorCN.Core
{
    /// <summary>完整召唤物随机化的运行结果。</summary>
    public sealed class SummonRunResult
    {
        public List<ParamReport> Reports { get; } = new List<ParamReport>();
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>本次生成的驯服克隆 NPC ID（供 FP 倍率等后续步骤使用）。</summary>
        public List<int> CloneNpcIds { get; } = new List<int>();

        public int PoolSize { get; set; }
        public int BuddyBases { get; set; }
        public int BuddyChildren { get; set; }
        public int ClonesCreated { get; set; }
        public int CostRowsTouched { get; set; }
        public int CleanedCloneRows { get; set; }

        /// <summary>因为没找到 3 个空效果槽而未能补满友方特效的克隆数量。</summary>
        public int ShortEffectSlots { get; set; }

        /// <summary>true 表示因缺少必要参数表/有效池而整体跳过（文件未被修改）。</summary>
        public bool Skipped { get; set; }
    }

    /// <summary>
    /// 完整版召唤物随机化引擎——忠实移植 Elden Ring Summon Randomizer v1.0.8 的算法：
    ///
    ///   1. 从 NpcParam 实时构建敌人池（behaviorVariationId &gt; 10000 且 ID &lt; 89000000，
    ///      并用数字截断法到 NpcThinkParam 里找配套 AI）——不需要它自带的
    ///      Resources\EnemyInfoResource.txt（那份文件在 v1.0.8 里其实是死代码）。
    ///   2. 多召展开：按几率给骨灰条目插入 0~N 个子行，一次召出多个敌人。
    ///   3. 敌人选择：骨灰复用 / 同族变体复用概率 / 多召重复几率 / 大体积多召限制。
    ///   4. 克隆驯服：把选中的敌人克隆成新的 NpcParam + NpcThinkParam，
    ///      teamType=47（友方）、清除掉落与魂、限制碰撞体积、补友方特效、AI 标记 isBuddyAI。
    ///   5. 仿身泪滴（Buddy 20700000）特例：本体保持原版，多召的是玩家复制体。
    ///   6. 骨灰召唤消耗重掷（FP / HP 范围）。
    ///   7. 强化倍率：血量与攻击倍率以「加法」落在 SpEffect 290000-290010 上（与原版一致，
    ///      与骨灰强化曲线叠加）。
    ///
    /// 与原版的差异（都属于安全/体验改进，不改变游戏内效果）：
    ///   · 仿身泪滴分支不再创建用不到的孤儿克隆行；
    ///   · 每次运行先清理上一轮生成的克隆行（名字以 buddyRando 开头），可反复运行不膨胀；
    ///   · 按体积、复用及变体规则直接选取候选；
    ///   · 写回前把行按 ID 排序（保证参数表结构规范）。
    /// </summary>
    public sealed class SummonRandomizerEngine
    {
        /// <summary>克隆行名字前缀——同时作为"本工具/原版工具生成的克隆"的清理标记。</summary>
        public const string CloneNamePrefix = "buddyRando";

        /// <summary>仿身泪滴骨灰的 Buddy ID。</summary>
        public const int MimicBuddyId = 20700000;

        /// <summary>多召子行允许的最大碰撞体积（hitHeight + hitRadius）。</summary>
        private const double MaxMultiBuddySize = 6.0;

        private readonly SummonSettings _s;
        private readonly List<PARAMDEF> _paramdefs;
        private readonly Action<string> _log;

        public SummonRandomizerEngine(SummonSettings settings, List<PARAMDEF> paramdefs,
            Action<string> log = null)
        {
            _s = settings ?? throw new ArgumentNullException(nameof(settings));
            _paramdefs = paramdefs ?? throw new ArgumentNullException(nameof(paramdefs));
            _log = log;
        }

        private void Log(string message) => _log?.Invoke(message);

        // ==================== 带字段名索引的参数表封装 ====================

        private sealed class ParamRef
        {
            public string Name;
            public BinderFile File;
            public PARAM Param;
            public Dictionary<string, int> Fields;

            public long GetInt(PARAM.Row row, string field) =>
                Fields.TryGetValue(field, out int i) && row.Cells[i].Value != null
                    ? SafeToLong(row.Cells[i].Value)
                    : 0;

            public double GetDbl(PARAM.Row row, string field) =>
                Fields.TryGetValue(field, out int i) && row.Cells[i].Value != null
                    ? SafeToDouble(row.Cells[i].Value)
                    : 0;

            public bool SetInt(PARAM.Row row, string field, long value) =>
                Fields.TryGetValue(field, out int i) && SetCellInt(row, i, value);

            public bool SetDbl(PARAM.Row row, string field, double value) =>
                Fields.TryGetValue(field, out int i) && SetCellDbl(row, i, value);

            public bool Has(string field) => Fields.ContainsKey(field);


        }

        private static long SafeToLong(object v)
        {
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        private static double SafeToDouble(object v)
        {
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        /// <summary>按单元格当前类型写入整数（byte/sbyte/short/ushort/int/uint/long/ulong 都能接）。</summary>
        private static bool SetCellInt(PARAM.Row row, int idx, long value)
        {
            try
            {
                object cur = row.Cells[idx].Value;
                switch (cur)
                {
                    case byte _: row.Cells[idx].Value = unchecked((byte)value); return true;
                    case sbyte _: row.Cells[idx].Value = unchecked((sbyte)value); return true;
                    case short _: row.Cells[idx].Value = unchecked((short)value); return true;
                    case ushort _: row.Cells[idx].Value = unchecked((ushort)value); return true;
                    case int _: row.Cells[idx].Value = unchecked((int)value); return true;
                    case uint _: row.Cells[idx].Value = unchecked((uint)value); return true;
                    case long _: row.Cells[idx].Value = value; return true;
                    case ulong _: row.Cells[idx].Value = unchecked((ulong)value); return true;
                    case bool _: row.Cells[idx].Value = value != 0; return true;
                    default:
                        row.Cells[idx].Value = Convert.ChangeType(value, cur?.GetType() ?? typeof(int), CultureInfo.InvariantCulture);
                        return true;
                }
            }
            catch { return false; }
        }

        private static bool SetCellDbl(PARAM.Row row, int idx, double value)
        {
            try
            {
                object cur = row.Cells[idx].Value;
                if (cur is float) { row.Cells[idx].Value = (float)value; return true; }
                if (cur is double) { row.Cells[idx].Value = value; return true; }
                if (cur is decimal) { row.Cells[idx].Value = (decimal)value; return true; }
                row.Cells[idx].Value = Convert.ChangeType(value, cur?.GetType() ?? typeof(float), CultureInfo.InvariantCulture);
                return true;
            }
            catch { return false; }
        }

        private ParamRef Load(BND4 regulation, string name, bool required, SummonRunResult res)
        {
            BinderFile file = regulation.Files.FirstOrDefault(f =>
                System.IO.Path.GetFileNameWithoutExtension(f.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (file == null)
            {
                if (required) res.Warnings.Add($"参数表 {name} 不存在，召唤物随机化已跳过。");
                return null;
            }
            PARAM p = PARAM.Read(file.Bytes);
            if (!p.ApplyParamdefCarefully(_paramdefs))
            {
                if (required) res.Warnings.Add($"参数表 {name} 找不到匹配的 paramdef，召唤物随机化已跳过。");
                return null;
            }
            var fields = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < p.AppliedParamdef.Fields.Count; i++)
                fields[p.AppliedParamdef.Fields[i].InternalName] = i;

            return new ParamRef { Name = name, File = file, Param = p, Fields = fields };
        }

        /// <summary>用新 ID 和名称复制参数行，写回时统一排序。</summary>
        private static PARAM.Row CloneRow(PARAM param, PARAM.Row source, int newId, string name)
        {
            var row = new PARAM.Row(newId, name, param.AppliedParamdef);
            for (int i = 0; i < row.Cells.Count && i < source.Cells.Count; i++)
                row.Cells[i].Value = source.Cells[i].Value;
            param.Rows.Add(row);
            return row;
        }

        // ==================== 主流程 ====================

        public SummonRunResult Run(BND4 regulation, string seed)
        {
            var res = new SummonRunResult();
            var rng = new Random(Permute.SeedToInt(seed + "|summon"));
            _s.Clamp();

            // ---- 读取参数表 ----
            ParamRef buddy = Load(regulation, "BuddyParam", true, res);
            ParamRef npc = Load(regulation, "NpcParam", true, res);
            ParamRef think = Load(regulation, "NpcThinkParam", true, res);
            if (buddy == null || npc == null || think == null)
            {
                res.Skipped = true;
                return res;
            }
            bool adjustRates = _s.ApplyMultipliers && (_s.HpMultiplier != 1 || _s.DamageMultiplier != 1);
            ParamRef sp = Load(regulation, "SpEffectParam", adjustRates, res);
            ParamRef goods = Load(regulation, "EquipParamGoods", _s.RandomizeAshCosts, res);
            if ((adjustRates && sp == null) || (_s.RandomizeAshCosts && goods == null))
            {
                res.Skipped = true;
                return res;
            }

            string[] buddyFields =
            {
                "npcParamId", "npcThinkParamId", "npcParamId_ridden", "npcThinkParamId_ridden",
                "npcPlayerInitParamId", "generateAnimId", "appearOnAroundSekihi", "pcFollowType",
                "x_offset", "z_offset",
            };
            string[] npcFields =
            {
                "behaviorVariationId", "teamType", "itemLotId_enemy", "itemLotId_map",
                "GameClearSpEffectID", "getSoul", "hitHeight", "hitRadius", "chrHitRadius",
            };
            CheckFields(buddy, buddyFields.Concat(Enumerable.Range(0, 11).Select(i => "dopingSpEffect_lv" + i)));
            CheckFields(npc, npcFields.Concat(Enumerable.Range(0, 32).Select(i => "spEffectID" + i)));
            CheckFields(think, new[] { "isBuddyAI" });
            if (_s.RandomizeAshCosts) CheckFields(goods, new[] { "goodsUseAnim", "goodsType", "consumeMP", "consumeHP" });
            if (_s.ApplyMultipliers && _s.FpMultiplier != 1) CheckFields(npc, new[] { "mp" });
            if (res.Warnings.Count > 0)
            {
                res.Skipped = true;
                return res;
            }

            void CheckFields(ParamRef table, IEnumerable<string> required)
            {
                string[] missing = required.Where(f => !table.Has(f)).ToArray();
                if (missing.Length > 0)
                    res.Warnings.Add($"{table.Name} 缺少召唤物所需字段：{string.Join(", ", missing)}");
            }

            // ---- 1) 构建敌人池（在修改任何数据之前完成）----
            Log("召唤物随机化：正在构建敌人池……");
            var thinkById = new HashSet<int>();
            Dictionary<int, PARAM.Row> thinkRowById = new Dictionary<int, PARAM.Row>();
            foreach (PARAM.Row r in think.Param.Rows)
            {
                if (r.ID <= 0) continue;
                if ((r.Name ?? "").StartsWith(CloneNamePrefix, StringComparison.Ordinal)) continue;
                thinkById.Add(r.ID);
                thinkRowById[r.ID] = r;
            }

            var pool = new List<(int NpcId, int ThinkId, PARAM.Row NpcRow)>();
            int excludedNoThink = 0;
            foreach (PARAM.Row r in npc.Param.Rows)
            {
                int id = r.ID;
                if (id <= 0 || id >= 89000000) continue;
                if ((r.Name ?? "").StartsWith(CloneNamePrefix, StringComparison.Ordinal)) continue;
                if (npc.GetInt(r, "behaviorVariationId") <= 10000) continue;

                int thinkId = ResolveThinkId(id, thinkById);
                if (thinkId == 0) { excludedNoThink++; continue; }
                pool.Add((id, thinkId, r));
            }
            res.PoolSize = pool.Count;
            Log($"召唤物随机化：敌人池 {pool.Count} 个候选" +
                (excludedNoThink > 0 ? $"（另有 {excludedNoThink} 个因找不到配套 AI 被排除）" : "") + "。");

            if (pool.Count < 2)
            {
                res.Skipped = true;
                res.Warnings.Add($"敌人池只有 {pool.Count} 个候选（至少需要 2 个），召唤物随机化已跳过，文件未被修改。");
                return res;
            }

            var usedEnemies = new HashSet<int>();
            var usedFamilies = new HashSet<int>();
            bool poolFallbackUsed = false;

            // ---- 2) 清理上一轮生成的克隆行 ----
            res.CleanedCloneRows = RemoveMarkedRows(npc) + RemoveMarkedRows(think);
            if (res.CleanedCloneRows > 0)
                Log($"召唤物随机化：已清理上一轮生成的克隆行 {res.CleanedCloneRows} 个。");

            // ---- 3) BuddyParam：清空旧数据 + 多召展开 ----
            List<PARAM.Row> rows = buddy.Param.Rows;
            rows.RemoveAll(r => r.ID > 0 && r.ID % 100 != 0);
            var bases = rows.Where(r => r.ID > 0).ToArray();
            var chosenByBase = new Dictionary<int, (int NpcId, int ThinkId, PARAM.Row NpcRow)>();
            var offsets = new Dictionary<int, double>();

            foreach (PARAM.Row baseRow in bases)
            {
                if (_s.MultiBuddyMax == 1 || !Roll(rng, _s.MultiBuddyInitialChance)) continue;
                CloneRow(buddy.Param, baseRow, baseRow.ID + 1, CloneNamePrefix + " " + (baseRow.ID + 1));
                for (int child = 2; child < _s.MultiBuddyMax && Roll(rng, _s.MultiBuddyAdditionalChance); child++)
                    CloneRow(buddy.Param, baseRow, baseRow.ID + child, CloneNamePrefix + " " + (baseRow.ID + child));
            }
            rows.Sort((a, b) => a.ID.CompareTo(b.ID));
            res.BuddyBases = bases.Length;
            res.BuddyChildren = rows.Count(r => r.ID > 0 && r.ID % 100 != 0);
            Log($"召唤物随机化：处理 {res.BuddyBases} 个骨灰条目，计划生成 {res.BuddyChildren} 个多召副本。");

            var usedNpcIds = npc.Param.Rows.Select(r => r.ID).ToHashSet();
            var usedThinkIds = think.Param.Rows.Select(r => r.ID).ToHashSet();
            var withoutAssignment = new HashSet<int>();
            int shortSlots = 0;

            var multiPool = _s.ForbidLargeMultiBuddies
                ? pool.Where(x => npc.GetDbl(x.NpcRow, "hitHeight") + npc.GetDbl(x.NpcRow, "hitRadius")
                    <= MaxMultiBuddySize).ToList()
                : pool;
            var multiIds = multiPool.Select(x => x.NpcId).ToHashSet();

            foreach (PARAM.Row row3 in rows)
            {
                if (row3.ID <= 0) continue;

                int baseId = row3.ID - row3.ID % 100;
                bool isChild = row3.ID != baseId;
                if (baseId == MimicBuddyId)
                {
                    buddy.SetInt(row3, "npcParamId", isChild ? 100000010 : 133201000);
                    buddy.SetInt(row3, "npcThinkParamId", isChild ? 100000010 : 133200000);
                    if (isChild)
                    {
                        buddy.SetInt(row3, "npcPlayerInitParamId", 26050);
                        buddy.SetInt(row3, "generateAnimId", 60500);
                        buddy.SetInt(row3, "pcFollowType", 0);
                    }
                    continue;
                }

                (int NpcId, int ThinkId, PARAM.Row NpcRow) selected;
                if (isChild && chosenByBase.TryGetValue(baseId, out var primary) &&
                    multiIds.Contains(primary.NpcId) && Roll(rng, _s.MultiBuddyDupeChance))
                {
                    selected = primary;
                }
                else
                {
                    var fitting = isChild ? multiPool : pool;
                    if (fitting.Count == 0)
                    {
                        withoutAssignment.Add(row3.ID);
                        continue;
                    }

                    var eligible = fitting;
                    if (!_s.BuddyReuse)
                    {
                        eligible = fitting.Where(x => !usedEnemies.Contains(x.NpcId) &&
                            (!usedFamilies.Contains(x.NpcId / 1000) || Roll(rng, _s.VariantReuseChance))).ToList();
                        if (eligible.Count == 0)
                        {
                            // 优先保住体积限制。高度受限的输入可能用尽可选的不同敌人。
                            eligible = fitting;
                            poolFallbackUsed = true;
                        }
                    }
                    selected = eligible[rng.Next(eligible.Count)];
                    usedEnemies.Add(selected.NpcId);
                    usedFamilies.Add(selected.NpcId / 1000);
                }

                if (!isChild) chosenByBase.Add(baseId, selected);
                int num10 = selected.NpcId;
                int num11 = selected.ThinkId;
                PARAM.Row srcNpc = selected.NpcRow;
                PARAM.Row srcThink = thinkRowById[num11];

                int num12 = num10;
                while (usedNpcIds.Contains(num12)) num12++;
                int num13 = num11;
                while (usedThinkIds.Contains(num13)) num13++;

                PARAM.Row cloneNpc = CloneRow(npc.Param, srcNpc, num12, CloneNamePrefix + " " + num12);
                usedNpcIds.Add(num12);
                res.ClonesCreated++;
                res.CloneNpcIds.Add(num12);

                PARAM.Row cloneThink = CloneRow(think.Param, srcThink, num13, CloneNamePrefix + " " + num13);
                usedThinkIds.Add(num13);

                // 驯服：友方阵营、无掉落、无魂、限制碰撞、补友方特效
                npc.SetInt(cloneNpc, "teamType", 47);
                npc.SetInt(cloneNpc, "itemLotId_enemy", -1);
                npc.SetInt(cloneNpc, "itemLotId_map", -1);
                npc.SetInt(cloneNpc, "GameClearSpEffectID", -1);
                npc.SetInt(cloneNpc, "getSoul", 0);
                if (npc.GetDbl(cloneNpc, "hitRadius") > 1.0) npc.SetDbl(cloneNpc, "hitRadius", 1.0);
                if (npc.GetDbl(cloneNpc, "hitHeight") > 5.0) npc.SetDbl(cloneNpc, "hitHeight", 5.0);

                int filled = 0;
                int[] friendFills = { 295000, 296000, 297000 };
                for (int n = 0; n <= 31; n++)
                {
                    string f = "spEffectID" + n;
                    long v = npc.GetInt(cloneNpc, f);
                    if (v >= 7000 && v < 7700)
                    {
                        npc.SetInt(cloneNpc, f, -1);
                        v = -1;
                    }
                    if (v <= 0 && filled < friendFills.Length)
                    {
                        npc.SetInt(cloneNpc, f, friendFills[filled]);
                        filled++;
                    }
                }
                if (filled < friendFills.Length) shortSlots++;

                think.SetInt(cloneThink, "isBuddyAI", 1);

                // ---- 4d) 写回骨灰条目 ----
                buddy.SetInt(row3, "npcParamId", num12);
                buddy.SetInt(row3, "npcThinkParamId", num13);
                buddy.SetInt(row3, "npcPlayerInitParamId", -1);
                buddy.SetInt(row3, "npcParamId_ridden", -1);
                buddy.SetInt(row3, "npcThinkParamId_ridden", -1);
                buddy.SetInt(row3, "generateAnimId", -1);
                buddy.SetInt(row3, "appearOnAroundSekihi", 0);
                buddy.SetInt(row3, "pcFollowType", 0);

                double chr = npc.GetDbl(cloneNpc, "chrHitRadius");
                double xv = 0;
                if (isChild && offsets.TryGetValue(baseId, out double previousOffset))
                    xv = previousOffset >= 0 ? -previousOffset - chr : -previousOffset + chr;
                offsets[baseId] = xv;
                buddy.SetDbl(row3, "x_offset", xv);
                buddy.SetDbl(row3, "z_offset", -chr);

                for (int n = 0; n <= 10; n++)
                {
                    string field = "dopingSpEffect_lv" + n;
                    if (buddy.GetInt(row3, field) <= 0) buddy.SetInt(row3, field, 290000 + n);
                }
            }

            if (shortSlots > 0)
            {
                res.ShortEffectSlots = shortSlots;
                res.Warnings.Add($"{shortSlots} 个召唤克隆没有足够的空效果槽，未能补满 3 个友方特效（仍可正常使用）。");
            }
            if (withoutAssignment.Count > 0)
            {
                rows.RemoveAll(r => withoutAssignment.Contains(r.ID));
                res.BuddyChildren -= withoutAssignment.Count;
                res.Warnings.Add($"{withoutAssignment.Count} 个多召副本缺少满足体积限制的敌人，已省略。");
            }
            if (poolFallbackUsed)
                res.Warnings.Add("部分骨灰用尽未使用的合格候选，允许从满足体积限制的敌人中复用。");

            res.Reports.Add(new ParamReport
            {
                ParamName = "BuddyParam",
                ParamType = buddy.Param.ParamType,
                Description = "召唤物（完整随机化：换敌 + 多召）",
                TotalRows = rows.Count,
                AffectedRows = res.ClonesCreated + rows.Count(r => r.ID > 0 && r.ID / 100 == MimicBuddyId / 100),
                AffectedFields = 14,
            });
            res.Reports.Add(new ParamReport
            {
                ParamName = "NpcParam",
                ParamType = npc.Param.ParamType,
                Description = "召唤敌人克隆（驯服为友方）",
                TotalRows = npc.Param.Rows.Count,
                AffectedRows = res.ClonesCreated,
                AffectedFields = 11,
            });
            res.Reports.Add(new ParamReport
            {
                ParamName = "NpcThinkParam",
                ParamType = think.Param.ParamType,
                Description = "召唤敌 AI 克隆（isBuddyAI）",
                TotalRows = think.Param.Rows.Count,
                AffectedRows = res.ClonesCreated,
                AffectedFields = 1,
            });

            // ---- 5) 强化倍率：SpEffect 290000-290010（血量/伤害，加法）----
            if (sp != null && _s.ApplyMultipliers &&
                (Math.Abs(_s.HpMultiplier - 1.0) > 0.0001 || Math.Abs(_s.DamageMultiplier - 1.0) > 0.0001))
            {
                int touched = SummonTuner.ApplyRateDeltas(buddy.Param, sp.Param, _s.HpMultiplier, _s.DamageMultiplier, _log);
                if (touched > 0)
                {
                    res.Reports.Add(new ParamReport
                    {
                        ParamName = "SpEffectParam",
                        ParamType = sp.Param.ParamType,
                        Description = $"召唤物强化倍率（血量 ×{_s.HpMultiplier:0.##}，伤害 ×{_s.DamageMultiplier:0.##}）",
                        TotalRows = sp.Param.Rows.Count,
                        AffectedRows = touched,
                        AffectedFields = 6,
                    });
                    sp.File.Bytes = sp.Param.Write();
                }
            }

            // ---- 6) FP 倍率：只改克隆出来的召唤 NPC 的 mp ----
            if (_s.ApplyMultipliers && Math.Abs(_s.FpMultiplier - 1.0) > 0.0001 && res.CloneNpcIds.Count > 0)
            {
                int touched = SummonTuner.ApplyMpMultiplier(npc.Param, res.CloneNpcIds, _s.FpMultiplier);
                if (touched > 0)
                    res.Reports.Add(new ParamReport
                    {
                        ParamName = "NpcParam",
                        ParamType = npc.Param.ParamType,
                        Description = $"召唤物 FP 倍率（×{_s.FpMultiplier:0.##}）",
                        TotalRows = npc.Param.Rows.Count,
                        AffectedRows = touched,
                        AffectedFields = 1,
                    });
            }

            // ---- 7) 骨灰召唤消耗重掷 ----
            if (goods != null && _s.RandomizeAshCosts)
            {
                int touched = RandomizeAshCosts(goods, rng);
                res.CostRowsTouched = touched;
                if (touched > 0)
                {
                    res.Reports.Add(new ParamReport
                    {
                        ParamName = "EquipParamGoods",
                        ParamType = goods.Param.ParamType,
                        Description = $"骨灰召唤消耗重掷（FP {_s.FpCostMin}-{_s.FpCostMax}，" +
                                      $"{_s.HpCostChance}% 改 HP {_s.HpCostMin}-{_s.HpCostMax}）",
                        TotalRows = goods.Param.Rows.Count,
                        AffectedRows = touched,
                        AffectedFields = 2,
                    });
                    Log($"召唤物随机化：已重掷 {touched} 个骨灰道具的召唤消耗。");
                }
            }

            // ---- 8) 排序 + 写回 ----
            SortAndWrite(buddy);
            SortAndWrite(npc);
            SortAndWrite(think);
            if (goods != null && res.CostRowsTouched > 0) goods.File.Bytes = goods.Param.Write();

            Log($"召唤物随机化完成：克隆敌人 NPC {res.ClonesCreated} 个，多召副本 {res.BuddyChildren} 个，敌人池 {res.PoolSize} 个。");
            return res;
        }

        private static bool Roll(Random rng, int percent) => rng.Next(100) < percent;

        /// <summary>按 NPC 编号尝试寻找最具体的对应 AI 行。</summary>
        private static int ResolveThinkId(int npcId, HashSet<int> thinkIds)
        {
            int pow = 1;
            for (int t = 0; t <= 6; t++)
            {
                int cand = npcId - npcId % pow;
                if (thinkIds.Contains(cand)) return cand;
                pow *= 10;
            }
            return 0;
        }

        /// <summary>删除名字以 CloneNamePrefix 开头的行（上一轮生成的克隆）。</summary>
        private static int RemoveMarkedRows(ParamRef pr)
        {
            int removed = 0;
            for (int i = pr.Param.Rows.Count - 1; i >= 0; i--)
            {
                string name = pr.Param.Rows[i].Name;
                if (name != null && name.StartsWith(CloneNamePrefix, StringComparison.Ordinal))
                {
                    pr.Param.Rows.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        private static void SortAndWrite(ParamRef pr)
        {
            pr.Param.Rows.Sort((a, b) => a.ID.CompareTo(b.ID));
            pr.File.Bytes = pr.Param.Write();
        }

        /// <summary>
        /// 重掷骨灰消耗。同一编号组内的强化版本共用一次 FP 或 HP 抽取。
        /// </summary>
        private int RandomizeAshCosts(ParamRef goods, Random rng)
        {
            List<PARAM.Row> ashRows = goods.Param.Rows
                .Where(r => r.ID > 0 && goods.GetInt(r, "goodsUseAnim") == 34 &&
                    goods.GetInt(r, "goodsType") is 7 or 8)
                .OrderBy(r => r.ID)
                .ToList();
            if (ashRows.Count == 0) return 0;

            int touched = 0;
            foreach (var family in ashRows.GroupBy(r => r.ID / 100))
            {
                bool useHp = Roll(rng, _s.HpCostChance) && _s.HpCostMax > 0;
                int hp = useHp ? rng.Next(_s.HpCostMin, _s.HpCostMax) : -1;
                int fp = useHp ? 0 : rng.Next(_s.FpCostMin, _s.FpCostMax);
                foreach (PARAM.Row row in family)
                {
                    if (goods.GetInt(row, "consumeHP") == hp && goods.GetInt(row, "consumeMP") == fp) continue;
                    goods.SetInt(row, "consumeHP", hp);
                    goods.SetInt(row, "consumeMP", fp);
                    touched++;
                }
            }

            return touched;
        }
    }

    /// <summary>
    /// 召唤物数值调整（完整/温和两种模式共用）。
    /// 血量和伤害倍率加到骨灰当前引用的强化效果上，保留原有强化曲线。
    /// </summary>
    internal static class SummonTuner
    {
        public static int ApplyRateDeltas(PARAM buddy, PARAM sp, double hpMult, double dmgMult, Action<string> log)
        {
            var fields = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < sp.AppliedParamdef.Fields.Count; i++)
                fields[sp.AppliedParamdef.Fields[i].InternalName] = i;

            string[] rateFields =
            {
                "physicsAttackPowerRate", "magicAttackPowerRate",
                "fireAttackPowerRate", "thunderAttackPowerRate", "darkAttackPowerRate",
            };

            foreach (string field in rateFields.Append("maxHpRate"))
                if (!fields.ContainsKey(field))
                    throw new System.IO.InvalidDataException($"SpEffectParam 缺少召唤倍率字段：{field}");

            double hpDelta = hpMult - 1.0;
            double dmgDelta = dmgMult - 1.0;
            int touched = 0;

            var ids = new HashSet<int>();
            foreach (PARAM.Row summon in buddy.Rows.Where(r => r.ID > 0))
            {
                for (int level = 0; level <= 10; level++)
                {
                    int id = Convert.ToInt32(summon["dopingSpEffect_lv" + level].Value);
                    if (id > 0) ids.Add(id);
                }
            }

            foreach (PARAM.Row row in sp.Rows)
            {
                if (!ids.Contains(row.ID)) continue;

                if (Math.Abs(hpDelta) > 0.0001)
                {
                    int hpIdx = fields["maxHpRate"];
                    double cur = SafeToDouble(row.Cells[hpIdx].Value);
                    row.Cells[hpIdx].Value = (float)Math.Max(0.01, cur + hpDelta);
                }
                if (Math.Abs(dmgDelta) > 0.0001)
                {
                    foreach (string f in rateFields)
                    {
                        int idx = fields[f];
                        double cur = SafeToDouble(row.Cells[idx].Value);
                        row.Cells[idx].Value = (float)Math.Max(0.01, cur + dmgDelta);
                    }
                }
                touched++;
            }

            log?.Invoke($"召唤物倍率：已调整 {touched} 个骨灰强化效果" +
                        $"（血量 {hpDelta * 100:+0.##;-0.##;0}%，攻击 {dmgDelta * 100:+0.##;-0.##;0}%）。");
            return touched;
        }

        public static int ApplyMpMultiplier(PARAM npc, IEnumerable<int> npcIds, double fpMult)
        {
            int idxMp = -1;
            for (int i = 0; i < npc.AppliedParamdef.Fields.Count; i++)
                if (npc.AppliedParamdef.Fields[i].InternalName == "mp") { idxMp = i; break; }
            if (idxMp < 0) return 0;

            var ids = npcIds as HashSet<int> ?? new HashSet<int>(npcIds);
            int touched = 0;
            foreach (PARAM.Row row in npc.Rows)
            {
                if (!ids.Contains(row.ID)) continue;
                double cur = SafeToDouble(row.Cells[idxMp].Value);
                if (cur <= 0) continue;
                double next = Math.Clamp(Math.Round(cur * fpMult), 1, uint.MaxValue);
                if (next == cur) continue;
                try
                {
                    row.Cells[idxMp].Value = Convert.ChangeType(next, row.Cells[idxMp].Value.GetType(), CultureInfo.InvariantCulture);
                    touched++;
                }
                catch { }
            }
            return touched;
        }

        /// <summary>温和模式：把 FP 倍率施加到 BuddyParam 引用到的 NPC 上。</summary>
        public static int ApplyMpToReferenced(PARAM buddy, PARAM npc, double fpMult)
        {
            var ids = new HashSet<int>();
            foreach (PARAM.Row row in buddy.Rows.Where(r => r.ID > 0))
            {
                ids.Add(Convert.ToInt32(row["npcParamId"].Value));
                ids.Add(Convert.ToInt32(row["npcParamId_ridden"].Value));
            }
            return ApplyMpMultiplier(npc, npc.Rows.Where(r => ids.Contains(r.ID) &&
                Convert.ToInt32(r["teamType"].Value) == 47).Select(r => r.ID), fpMult);
        }

        private static long SafeToLong(object v)
        {
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }

        private static double SafeToDouble(object v)
        {
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
    }
}
