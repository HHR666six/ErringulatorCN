using ErringulatorCN.Core;
using SoulsFormats;

if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: VerifyCurrent <game directory> <paramdefs directory> [talk message bundle]");
    return 1;
}

string input = Path.GetFullPath(args[0]);
string defs = Path.GetFullPath(args[1]);
string talkBundle = args.Length == 3 ? Path.GetFullPath(args[2]) : null;
string root = Path.Combine(Path.GetTempPath(), "ErringulatorCN-review-" + Guid.NewGuid().ToString("N"));
var layouts = Directory.EnumerateFiles(defs, "*.xml").Select(path => PARAMDEF.XmlDeserialize(path)).ToList();
var source = Read(Path.Combine(input, "regulation.bin"));
Console.WriteLine($"Input: calibration {source.Version}, {source.Files.Count} binder entries");

RandomizerSettings Settings() => new()
{
    InputDir = input, ParamdefDir = defs, Seed = "audit-1173",
    RandomizeMagic = false, RandomizeAshOfWar = false, RandomizeGoods = false,
    RandomizeEquipment = false, RandomizeSummons = false, UnlockAshOfWarForAllWeapons = false,
};

(BND4 Data, RandomizeReport Report) Run(string name, Action<RandomizerSettings> configure)
{
    var settings = Settings();
    settings.OutputDir = Path.Combine(root, name);
    configure(settings);
    var report = new EffectRandomizer(settings).Run();
    var result = Read(report.OutputPath);
    Require(result.Version == source.Version, name + ": calibration preserved");
    Console.WriteLine($"{name}: {report.Elapsed.TotalSeconds:F1}s, {result.Files.Count} entries");
    return (result, report);
}

void All(RandomizerSettings s)
{
    s.RandomizeMagic = s.RandomizeAshOfWar = s.RandomizeGoods = s.RandomizeEquipment = true;
    s.RandomizeSummons = s.UnlockAshOfWarForAllWeapons = s.RandomizeAttackElements = true;
    s.RandomizeWeaponMoveset = s.RandomizeWeaponAshLink = true;
    s.RandomizeTalks = talkBundle != null;
    s.TalkMessageBundle = talkBundle;
    s.RandomizeEnemyResist = s.RandomizeEnemyToughness = true;
    s.Summons.FpMultiplier = 2;
}

var full = Run("all", All);
Require(full.Report.Safety?.Passed == true, "all: protected items unchanged");
Require(full.Report.Params.All(p => p.AffectedRows > 0 && p.AffectedRows <= p.TotalRows),
    "all: every reported phase changed eligible data");
var allTables = new[] { "Magic", "SwordArtsParam", "EquipParamGoods", "EquipParamWeapon",
    "BuddyParam", "NpcParam", "NpcThinkParam", "SpEffectParam", "EquipParamGem",
    "AtkParam_Pc", "AtkParam_Npc" };
AssertChanges(full.Data, talkBundle != null ? allTables.Append("TalkParam") : allTables);
var repeat = Run("repeat", All);
Require(full.Data.Files.Zip(repeat.Data.Files).All(x => x.First.Name == x.Second.Name &&
    x.First.Bytes.AsSpan().SequenceEqual(x.Second.Bytes)), "same seed/settings/input yields identical parameter data");

var noop = Run("noop", s => { All(s); s.NoOp = true; });
AssertChanges(noop.Data, Array.Empty<string>());

var topology = Run("boss-only", s =>
{
    s.RandomizeEnemyResist = s.RandomizeEnemyToughness = true;
    s.EnemyResistScope = EnemyResistScope.Boss;
    s.EnemyToughnessScope = EnemyToughnessScope.Boss;
    s.Mode = ErringMode.Reverse;
});
AssertChanges(topology.Data, new[] { "NpcParam" });
var srcNpc = Load(source, "NpcParam");
var outNpc = Load(topology.Data, "NpcParam");
bool IsBoss(PARAM.Row r) => Int(r, "npcType") == 1 || Int(r, "isSoulGetByBoss") == 1;
Require(srcNpc.Keys.ToHashSet().SetEquals(outNpc.Keys), "combat: same NPC IDs");
Require(srcNpc.Values.Where(r => !IsBoss(r)).All(r => SameRow(r, outNpc[r.ID])),
    "boss-only: every non-boss row identical");
Require(srcNpc.Values.Any(r => IsBoss(r) && Int(r, "resist_poison") != Int(outNpc[r.ID], "resist_poison")),
    "boss-only: changes poison buildup threshold");
Require(srcNpc.Values.Any(r => IsBoss(r) && !SameField(r, outNpc[r.ID], "fireDamageCutRate")),
    "boss-only: changes unguarded fire damage");
Require(srcNpc.Values.Any(r => IsBoss(r) && !SameField(r, outNpc[r.ID], "superArmorDurability")),
    "boss-only: changes stance durability");
Bundle(srcNpc.Values.Where(r => IsBoss(r) && Int(r, "resist_poison") is > 0 and < 999),
    outNpc, "resist_poison", "resistCorrectId_poison");
Bundle(srcNpc.Values.Where(r => IsBoss(r) && Value(r, "superArmorDurability") > 0),
    outNpc, "superArmorDurability", "superArmorRecoverCorrection", "saRecoveryRate");
Require(srcNpc.Values.Where(r => Int(r, "resist_poison") >= 999).All(r =>
    SameField(r, outNpc[r.ID], "resist_poison")), "immunity sentinel preserved");
Require(srcNpc.Values.All(r => SameField(r, outNpc[r.ID], "poisonGuardResist")), "guard values preserved");

var nonBoss = Run("non-boss-only", s =>
{
    s.RandomizeEnemyResist = s.RandomizeEnemyToughness = true;
    s.EnemyResistScope = EnemyResistScope.NonBoss;
    s.EnemyToughnessScope = EnemyToughnessScope.NonBoss;
});
AssertChanges(nonBoss.Data, new[] { "NpcParam" });
var normalNpc = Load(nonBoss.Data, "NpcParam");
Require(srcNpc.Values.Where(IsBoss).All(r => SameRow(r, normalNpc[r.ID])),
    "non-boss-only: every boss row identical");
Require(srcNpc.Values.Any(r => !IsBoss(r) && !SameField(r, normalNpc[r.ID], "superArmorDurability")),
    "non-boss-only: changes stance durability");

foreach (SummonPreset preset in SummonPreset.All)
{
    var settings = new SummonSettings();
    settings.ApplyPreset(preset.Key);
    Require(settings.ToSettingsString() == preset.SettingsString, "preset round trip: " + preset.Key);
    string before = settings.ToSettingsString();
    Require(!settings.TryParseSettingsString("20,50,2,100,100,False,malformed,", out _) &&
        before == settings.ToSettingsString(), "invalid settings preserve current preset");
}

var alt = Run("legacy-and-mild", s =>
{
    s.RandomizeSummons = s.RandomizeTalks = s.UseLegacyTalkShuffle = true;
    s.RandomizeMagic = s.RandomizeGoods = s.RandomizeAshOfWar = true;
    s.RandomizeCost = s.GoodsConservativeMode = false;
    s.IncludeNpcSpells = s.RandomizeAttackElements = true;
    s.Mode = ErringMode.Shift;
    s.ShiftAmount = 2;
    s.Summons.Engine = SummonEngineMode.Mild;
    s.Summons.Pool = SummonPoolScope.SameSegment;
    s.Summons.FpMultiplier = 2;
    s.Summons.RandomizeRidden = false;
});
AssertChanges(alt.Data, new[] { "BuddyParam", "Magic", "SwordArtsParam", "TalkParam", "EquipParamGoods", "SpEffectParam", "NpcParam" });
var srcMagic = Load(source, "Magic");
var altMagic = Load(alt.Data, "Magic");
var fullMagic = Load(full.Data, "Magic");
Require(srcMagic.Values.Where(r => r.ID >= 53000).All(r => SameRow(r, fullMagic[r.ID])),
    "magic: NPC rows only participate when selected");
Require(srcMagic.Values.Any(r => r.ID >= 53000 && !SameRow(r, altMagic[r.ID])), "NPC magic changed when selected");
Require(srcMagic.Values.All(r => SameField(r, altMagic[r.ID], "mp")), "cost off: magic MP unchanged");
Require(srcMagic.Values.Any(r => !SameField(r, fullMagic[r.ID], "mp")), "cost on: magic MP changed");

var srcGoods = Load(source, "EquipParamGoods");
var altGoods = Load(alt.Data, "EquipParamGoods");
Require(srcGoods.Values.All(r => SameField(r, altGoods[r.ID], "consumeMP") &&
    SameField(r, altGoods[r.ID], "consumeHP")), "cost off: goods FP/HP unchanged");
Require(alt.Report.Safety?.Passed == true, "broad goods filter protects key items");
var srcArts = Load(source, "SwordArtsParam");
var altArts = Load(alt.Data, "SwordArtsParam");
Require(srcArts.Values.All(r => SameField(r, altArts[r.ID], "useMagicPoint_L2")), "cost off: skill FP unchanged");

var srcTalk = Load(source, "TalkParam");
var altTalk = Load(alt.Data, "TalkParam");
Require(srcTalk.Values.Any(r => !SameField(r, altTalk[r.ID], "talkAnimationId")), "legacy dialogue moves animation");
VerifyTalkFixture();

var srcBuddy = Load(source, "BuddyParam");
var altBuddy = Load(alt.Data, "BuddyParam");
Require(srcBuddy.Keys.ToHashSet().SetEquals(altBuddy.Keys) &&
    srcBuddy.Values.All(r => SameField(r, altBuddy[r.ID], "npcParamId_ridden")), "mild preserves rows and optional ridden fields");
Require(srcBuddy.Values.Any(r => !SameField(r, altBuddy[r.ID], "npcParamId")), "mild changes summon targets");
Require(srcBuddy.Values.Where(r => r.ID / 100 == SummonRandomizerEngine.MimicBuddyId / 100)
    .All(r => SameRow(r, altBuddy[r.ID])), "mild preserves mimic");
foreach (var pool in srcBuddy.Values.GroupBy(r => r.ID / 1000000))
    Bundle(pool, altBuddy, "npcParamId", "npcThinkParamId", "npcPlayerInitParamId", "generateAnimId");

// The Steam sample has no active ridden entries. Use an isolated input with a populated pair.
string riddenSource = Path.Combine(root, "ridden-input");
Directory.CreateDirectory(riddenSource);
BND4 riddenFixture = Read(Path.Combine(input, "regulation.bin"));
BinderFile buddyFile = riddenFixture.Files.Single(f => Name(f) == "BuddyParam");
PARAM buddyParam = PARAM.Read(buddyFile.Bytes);
Require(buddyParam.ApplyParamdefCarefully(layouts), "ridden fixture layout");
var candidates = buddyParam.Rows.Where(r => r.ID > 0 &&
    r.ID / 100 != SummonRandomizerEngine.MimicBuddyId / 100 &&
    Int(r, "npcParamId") > 0 && Int(r, "npcThinkParamId") > 0).ToArray();
var first = candidates[0];
var last = candidates[^1];
first["npcParamId_ridden"].Value = last["npcParamId"].Value;
first["npcThinkParamId_ridden"].Value = last["npcThinkParamId"].Value;
buddyFile.Bytes = buddyParam.Write();
SFUtil.EncryptERRegulation(Path.Combine(riddenSource, "regulation.bin"), riddenFixture);
var ridden = Run("mild-ridden", s =>
{
    s.InputDir = riddenSource;
    s.RandomizeSummons = true;
    s.Mode = ErringMode.Reverse;
    s.Summons.Engine = SummonEngineMode.Mild;
    s.Summons.ApplyMultipliers = false;
    s.Summons.Pool = SummonPoolScope.All;
    s.Summons.RandomizeRidden = true;
});
var newRidden = Load(ridden.Data, "BuddyParam");
Require(SameField(first, newRidden[last.ID], "npcParamId_ridden") &&
    SameField(first, newRidden[last.ID], "npcThinkParamId_ridden") &&
    SameField(last, newRidden[first.ID], "npcParamId_ridden"), "mild: ridden references move as a pair");

var bounded = Run("full-bounds", s =>
{
    s.RandomizeSummons = true;
    s.Summons.MultiBuddyInitialChance = s.Summons.MultiBuddyAdditionalChance = s.Summons.MultiBuddyDupeChance = 100;
    s.Summons.MultiBuddyMax = 2;
    s.Summons.HpCostChance = 100;
    s.Summons.HpCostMin = s.Summons.HpCostMax = 400;
    s.Summons.ApplyMultipliers = false;
});
AssertChanges(bounded.Data, new[] { "BuddyParam", "NpcParam", "NpcThinkParam", "EquipParamGoods" });
var newBuddies = Load(bounded.Data, "BuddyParam");
var npcRefs = Load(bounded.Data, "NpcParam");
var aiRefs = Load(bounded.Data, "NpcThinkParam");
Require(newBuddies.Values.Where(r => r.ID > 0).GroupBy(r => r.ID / 100).All(g => g.Count() == 2),
    "full max of two, at 100% chance");
var poolSizes = srcNpc.Values.Where(r => r.ID > 0).Select(r =>
    (Int(r, "behaviorVariationId"), Value(r, "chrHitRadius"),
        Size: Value(r, "hitRadius") + Value(r, "hitHeight")))
    .GroupBy(x => (x.Item1, x.Item2)).ToDictionary(g => g.Key, g => g.Min(x => x.Size));
foreach (var r in newBuddies.Values.Where(r => r.ID > 0 && r.ID / 100 != SummonRandomizerEngine.MimicBuddyId / 100))
{
    PARAM.Row npc = npcRefs[Int(r, "npcParamId")];
    Require(Int(npc, "teamType") == 47 && Int(npc, "getSoul") == 0 &&
        Int(aiRefs[Int(r, "npcThinkParamId")], "isBuddyAI") == 1, "full: aligned friendly NPC/AI pair");
    if (r.ID % 100 > 0)
        Require(poolSizes[(Int(npc, "behaviorVariationId"), Value(npc, "chrHitRadius"))] <= 6,
            "full: duplicates also obey size restriction");
}
var hpCosts = Load(bounded.Data, "EquipParamGoods");
var ashes = srcGoods.Values.Where(r => Int(r, "goodsType") is 7 or 8 && Int(r, "goodsUseAnim") == 34);
Require(ashes.All(r => Int(hpCosts[r.ID], "consumeHP") == 400 && Int(hpCosts[r.ID], "consumeMP") == 0),
    "100% HP roll and equal bounds work for all upgrades");

var single = Run("single-no-cost", s =>
{
    s.RandomizeSummons = true;
    s.Summons.MultiBuddyInitialChance = s.Summons.MultiBuddyAdditionalChance = 100;
    s.Summons.MultiBuddyMax = 1;
    s.Summons.ApplyMultipliers = s.Summons.RandomizeAshCosts = false;
});
AssertChanges(single.Data, new[] { "BuddyParam", "NpcParam", "NpcThinkParam" });
Require(Load(single.Data, "BuddyParam").Values.All(r => r.ID % 100 == 0), "single summon cap");

foreach (string name in new[] { "AtkParam_Pc", "AtkParam_Npc" })
{
    var after = Load(full.Data, name);
    string[] damage = { "atkMag", "atkFire", "atkThun", "atkDark" };
    foreach (PARAM.Row original in Load(source, name).Values)
    {
        PARAM.Row actual = after[original.ID];
        string[] Pairs(PARAM.Row row) => damage.Select(f =>
            $"{row[f].Value}/{row[f + "Correction"].Value}").Order().ToArray();
        Require(Pairs(original).SequenceEqual(Pairs(actual)), name + ": each damage/correction pair conserved");
        Require(SameField(original, actual, "atkPhys") && SameField(original, actual, "spAttributeVariationValue"),
            name + ": physical damage and visuals stay intact");
    }
}
string limitedDefs = Path.Combine(root, "limited-defs");
Directory.CreateDirectory(limitedDefs);
File.Copy(Path.Combine(defs, "MagicParam.xml"), Path.Combine(limitedDefs, "MagicParam.xml"));
var limited = Settings();
limited.ParamdefDir = limitedDefs;
limited.RandomizeEnemyResist = true;
limited.OutputDir = Path.GetDirectoryName(noop.Report.OutputPath);
try
{
    new EffectRandomizer(limited).Run();
    throw new InvalidOperationException("missing target definition should fail");
}
catch (InvalidDataException ex)
{
    Require(ex.Message.Contains("NpcParam"), "missing target definition is named in error");
}
AssertChanges(Read(noop.Report.OutputPath), Array.Empty<string>());
Console.WriteLine($"PASS. Outputs: {root}");
return 0;

void VerifyTalkFixture()
{
    string fixtureDir = Path.Combine(root, "talk-input");
    string messageDir = Path.Combine(fixtureDir, "msg", "zhocn");
    Directory.CreateDirectory(messageDir);
    var fixture = Read(Path.Combine(input, "regulation.bin"));
    BinderFile talkFile = fixture.Files.Single(f => Name(f) == "TalkParam");
    PARAM talk = PARAM.Read(talkFile.Bytes);
    Require(talk.ApplyParamdefCarefully(layouts), "talk fixture layout");
    talk.Rows.Clear();

    void AddLine(int id, int voice)
    {
        var row = new PARAM.Row(id, null, talk.AppliedParamdef);
        row["returnPos"].Value = 0;
        row["msgId"].Value = row["voiceId"].Value = voice;
        row["msgId_female"].Value = row["voiceId_female"].Value = voice + 1;
        talk.Rows.Add(row);
    }

    AddLine(3000, 30000);
    AddLine(3001, 30010);
    AddLine(3002, 30020); // blank DLC override
    AddLine(3003, 30030); // invalid female alternate
    AddLine(3004, 30040); // very short text
    AddLine(3005, 31000); // different voice group
    AddLine(3006, 30060); // missing primary text
    AddLine(3100, 30070); // different row group
    talkFile.Bytes = talk.Write();
    SFUtil.EncryptERRegulation(Path.Combine(fixtureDir, "regulation.bin"), fixture);

    var messages = new BND4();
    void AddMessages(int id, string name, params (int Id, string Text)[] entries)
    {
        var fmg = new FMG();
        fmg.Entries.AddRange(entries.Select(entry => new FMG.Entry(entry.Id, entry.Text)));
        messages.Files.Add(new BinderFile(Binder.FileFlags.Flag1, id, name + ".fmg", fmg.Write()));
    }

    AddMessages(360, "TalkMsg_dlc01", (30020, " "));
    AddMessages(1, "TalkMsg", (30000, "Hello"), (30010, "There"), (30020, "There"),
        (30030, "There"), (30040, "No"), (30041, "No"), (31000, "There"), (31001, "There"),
        (30061, "There"), (30070, "There"), (30071, "There"), (30031, "Valid"), (30011, "There"));
    AddMessages(4, "TalkMsg_FemalePC_Alt", (30001, "Hello"), (30021, "There"), (30031, "\uFFFD"));

    void Configure(RandomizerSettings settings)
    {
        settings.RandomizeTalks = true;
        settings.InputDir = fixtureDir;
        settings.Mode = ErringMode.Shift;
    }

    var missing = Run("talk-missing", Configure);
    Require(missing.Report.Warnings.Count > 0 && missing.Data.Files.Single(f => Name(f) == "TalkParam")
        .Bytes.AsSpan().SequenceEqual(talkFile.Bytes), "talk without subtitles preserves all dialogue");

    messages.Write(Path.Combine(messageDir, "menu_dlc02.msgbnd.dcx"), DCX.Type.DCX_DFLT_11000_44_9);
    var randomized = Run("talk-with-subtitles", Configure);
    var output = Load(randomized.Data, "TalkParam");
    string[] voice = { "msgId", "voiceId", "msgId_female", "voiceId_female" };
    Require(talk.Rows.Take(2).Zip(talk.Rows.Take(2).Reverse()).All(pair =>
        voice.All(field => SameField(pair.Second, output[pair.First.ID], field))), "talk swaps both subtitle and voice variants");
    Require(talk.Rows.Take(2).All(row => row.Cells.Where(cell => !voice.Contains(cell.Def.InternalName))
        .All(cell => Same(cell.Value, output[row.ID][cell.Def.InternalName].Value))), "talk preserves unrelated fields");
    Require(talk.Rows.Skip(2).All(row => SameRow(row, output[row.ID])), "invalid subtitles and incompatible lines are excluded");
    Require(fixture.Files.Zip(randomized.Data.Files).Where(pair => Name(pair.First) != "TalkParam")
        .All(pair => pair.First.Bytes.AsSpan().SequenceEqual(pair.Second.Bytes)), "talk fixture changes a single table");
}

static BND4 Read(string file) => SFUtil.DecryptERRegulation(file);
static string Name(BinderFile file) => Path.GetFileNameWithoutExtension(file.Name);
static bool Same(object a, object b) => Equals(a, b) ||
    (a is byte[] bytesA && b is byte[] bytesB && bytesA.AsSpan().SequenceEqual(bytesB));
static bool SameField(PARAM.Row a, PARAM.Row b, string field) => Same(a[field].Value, b[field].Value);
static bool SameRow(PARAM.Row a, PARAM.Row b) => a.Cells.Zip(b.Cells).All(x => Same(x.First.Value, x.Second.Value));
static int Int(PARAM.Row row, string field) => Convert.ToInt32(row[field].Value);
static double Value(PARAM.Row row, string field) => Convert.ToDouble(row[field].Value);
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Dictionary<int, PARAM.Row> Load(BND4 data, string table)
{
    var param = PARAM.Read(data.Files.Single(f => Name(f) == table).Bytes);
    Require(param.ApplyParamdefCarefully(layouts), table + ": matching layout");
    return param.Rows.ToDictionary(r => r.ID);
}

void AssertChanges(BND4 data, IEnumerable<string> expected)
{
    var actual = source.Files.Zip(data.Files).Where(x => !x.First.Bytes.AsSpan().SequenceEqual(x.Second.Bytes))
        .Select(x => Name(x.First)).ToHashSet();
    Require(actual.SetEquals(expected), "actual changed tables: " + string.Join(", ", actual));
}

static void Bundle(IEnumerable<PARAM.Row> pool, Dictionary<int, PARAM.Row> after, params string[] fields)
{
    string Key(PARAM.Row row) => string.Join("/", fields.Select(f => row[f].Value));
    Require(pool.Select(Key).Order().SequenceEqual(pool.Select(r => Key(after[r.ID])).Order()),
        "pool bundle invariant: " + string.Join(", ", fields));
}
