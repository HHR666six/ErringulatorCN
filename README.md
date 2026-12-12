# ErringulatorCN — 艾尔登法环效果随机化器（中文版）

为《艾尔登法环》（含《黄金树之影》DLC）制作的效果错位随机化工具，
简体中文界面。它以「以撒的结合 · 错误道具」式错位为核心，并完整移植了
Elden Ring Summon Randomizer v1.0.8 的召唤物随机化。

> 当前版本 **1.8.1**，修复与 Elden Ring Randomizer 联用时的对白随机。参数兼容性已用 Steam 校准 **1.17.3（11730034）** 验证。

## 下载（开箱即用）

不想自己构建？到 **[Releases](https://github.com/HHR666six/ErringulatorCN/releases)** 下载最新
`ErringulatorCN-x.y.z.zip`（含主程序、命令行工具、参数表定义与使用说明）：

1. 解压到任意目录（**不要**在压缩包里直接运行）
2. 双击 `ErringulatorCN.exe`（自包含单文件，无需安装 .NET 运行时）
3. 选择游戏目录（Steam 安装自动探测）→ 勾选随机化内容 → 开始 → 重启游戏

> 修改 `regulation.bin` 前请先备份；修改后的文件严禁联机使用。

## 功能一览

### 效果错位随机化
把同一类目里各条目的「效果字段」成套互相错位——名称与图标不变，
实际效果变成别人的：

* **魔法 / 祷告**：交换 behaviorId、spEffectCategory、refId1~10 等效果链
* **战灰**：交换动作类型与速度类型；可选**解除武器类型限制**
  （等价于 Unlocked Ashes of War，实测 canMountWep 全部置 1）
* **道具**：交换使用效果。宽松池包含追忆，两种模式都保护关键道具
* **护符 / 武器**：交换单效果护符的效果及武器附加效果组，保留复合护符的组合
* **NPC 对话**：校验字幕，按对白组、语音 ID 段和字数分池，成套交换台词与语音，保留原有动作与时间字段。旧版模式用于复现 1.6 版行为，可能出现异常字幕或过快跳过
* **武器动作模组**：成组交换近战武器的动作与行为变体
* **攻击元素错位**（装备效果的子项）：交换攻击判定层的魔力、火焰、雷电和圣属性伤害槽及对应补正
* **敌人韧性随机**：按 Boss 和非 Boss 分池交换韧性、架势耐久及各自的恢复参数
* **敌人伤害抗性随机**：按 Boss 和非 Boss 分池交换常态物理、元素伤害倍率及可置换的异常状态抗性

### 召唤物随机化（完整移植 Summon Randomizer v1.0.8）
骨灰不再召唤固定敌人，而是按设置随机召唤：

* 随机换敌 + **多召**（一次召出多个，几率/上限可调）
* **驯服克隆**：敌人生成为友方（teamType=47、无掉落、合法碰撞体）
* **仿身泪滴特例**（多召出玩家分身）、骑乘形态清理
* **骨灰召唤消耗重掷**（FP / HP 范围）
* **强化倍率**：血量和伤害按骨灰实际引用的强化曲线调整
* **六套预设**（欢乐/合理/混沌/家族/游乐场/均衡，与原版数值一致）
* **设置串互通**：可直接粘贴原版 Summon Randomizer 的 Settings Preset

### 工程与易用性
* 深色界面，左栏集中显示目录、种子和结果，右栏按类别组织随机选项
* 关键道具保护自检（每次生成后逐字段核对 9 项受保护道具）
* 对话数据体检（识别曾被旧版搬乱的输入并给出提醒）
* Steam 安装目录自动探测（含多库）、设置自动记忆、运行日志落盘
* 命令行诊断工具（校验 / 对比 / 体检）
* 不变量校验工具（`src/tools/VerifyAtkElements`、`src/tools/VerifyResist`）：
  逐行核对多重集守恒、池外行零改动、非目标字段零改动

## 使用

详细说明见 **[使用说明.txt](使用说明.txt)**。要点：

1. 工具读写 `regulation.bin`，已验证 Steam 校准 1.17.3（11730034）
2. 选择游戏目录与输出目录（建议先用 Mod Engine 2 加载，或就地覆盖并保留备份）
3. 勾选要随机化的内容 → 开始随机化→ 重启游戏
4. 同一工具版本使用相同种子、设置和输入文件时，生成的参数内容可复现

与其它随机化 mod 的配合顺序（如 Elden Ring Randomizer，Nexus 428）
见使用说明第七节。

常规对白随机会查找输入目录 `msg\zhocn` 下的菜单字幕包。未解包的 Steam 安装可以通过界面的「字幕包」或命令行的 `--talk-messages` 指定当前游戏语言的本机字幕包。缺少可读的字幕包时，工具会跳过常规对白随机并在日志中说明。

## 构建

在 Windows 上安装 **.NET 8 SDK**，从仓库根目录运行。

```bat
:: 图形界面（自包含单文件）
dotnet publish src\ErringulatorCN.App -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -o _publish

:: 命令行工具
dotnet publish src\ErringulatorCN.Cli -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o _publish_cli
```

参数表定义（`paramdefs`，194 个 XML）随 App 工程自动复制到输出目录。
发布物需与 `paramdefs` 放在同一层。

## 目录结构

```
使用说明.txt              详细中文说明书（含原理、FAQ、与其它 mod 配合）
src/
  ErringulatorCN.Core/    核心：效果错位 + 召唤物引擎 + 内嵌 SoulsFormats
  ErringulatorCN.App/     WPF 图形界面（含 paramdefs）
  ErringulatorCN.Cli/     命令行诊断工具
  tools/                  开发期辅助工具（数据分析 / 校验）
  README-源码说明.txt      源码结构、构建与实现备注
```

## 稳定性与验证

用本机 Steam 安装文件复跑参数回归。在仓库根目录执行以下命令，将 `Game` 和字幕包路径替换为本机文件。第三个参数可省略，工具会用模拟字幕覆盖对白规则。

```bat
dotnet run --project src/tools/VerifyCurrent -c Release -- "D:\SteamLibrary\steamapps\common\ELDEN RING\Game" src/ErringulatorCN.App/paramdefs "D:\randomizer\msg\zhocn\menu_dlc02.msgbnd.dcx"
```

覆盖随机化选项、固定种子、关键道具保护、Boss 分池和多召上限等。逐项结果见 [源码说明](src/README-源码说明.txt)。实际战斗中的专属战技、武器动作和召唤 AI 需要进游戏抽测。

早期版本的本地回归脚本如下。

| 套件 | 覆盖 |
| --- | --- |
| `stability.ps1` | 22 个场景：重复运行、就地覆盖、压力与边界、对话/动作全量、确定性、NoOp 契约、坏输入处理 |
| `stability_ae.ps1` | 攻击元素错位：父子联动、不变量、确定性、NoOp、全功能回归、重复运行 |
| `stability_res.ps1` | 敌人抗性随机：仅非Boss / Boss+非Boss、Boss 行零改动断言、SFX 变体守恒、确定性、NoOp |
| `stability_toughness.ps1` | 敌人韧性随机：仅非Boss / Boss+非Boss、成对多重集守恒、池隔离、Boss 行零改动断言、确定性、NoOp |

另有界面自动化校验（UI Automation 读取真实控件树 + 像素取色，断言控件齐全、
零横向溢出、首屏无需滚动、父子联动一致、主题色逐位相符）。

> 回归脚本与测试用游戏数据位于本地 `src/_test/`，按 `.gitignore` 策略不入库
> （其中含游戏数据文件）；不变量校验工具本身在 `src/tools/` 内随仓库分发。

## 依赖与致谢

* [SoulsFormats](https://github.com/JKAnderson/SoulsFormats) —— JKAnderson（内嵌源码，MIT）
* [Erringulator](https://github.com/JKAnderson/Erringulator) —— JKAnderson（思路与效果字段设计）
* Paramdomizer —— Mechapope
* [Elden Ring Summon Randomizer](https://www.nexusmods.com/eldenring/mods/428) —— thefifthmatt 的 428 之外，
  召唤物逻辑来自 King Bore Haha / Geeeeeorge 的 Summon Randomizer（本工具按其 v1.0.8 适配 1.16）
* Paramdex / Smithbox 社区 —— 参数表定义（paramdefs）

## 免责声明

* 修改后的 `regulation.bin` **严禁联机使用**，存在封号风险；建议离线游玩、
  搭配 Mod Engine 2 与独立存档。
* 随机化可能导致崩溃、数值异常等状况，属正常现象；请保留原始文件备份。
* 本项目仅供学习与个人娱乐使用，不包含任何游戏本体数据。

## License

[MIT](LICENSE)
