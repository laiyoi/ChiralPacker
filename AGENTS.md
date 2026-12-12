# AGENTS.md — ChiralPacker 协作与开发指南

本文件面向在本仓库工作的 AI Coding / Research Agents，定义了项目的架构边界、工程红线、常用命令与已验证的 Death Stranding 2 (Decima) 引擎技术事实。

---

## 1. 项目定位与核心红线（Non-Negotiables）

`ChiralPacker` 是基于 **C# / .NET 10** 的《死亡搁浅 2》（Death Stranding 2 / Decima Engine）**通用实体资产闭环打包器**。给定任意实体的根对象或预设，自动完成跨组依赖抓取并导出可直接用于 DCC / Unity / Blender 的模型（`.cast`）、解包通道贴图（DDS + PNG）、特效与曲线、骨骼动画（SMD + 完整事件载荷）、去振动轨音频（WEM + 便携 TXTP + WAV）、组件逻辑 JSON 与原生状态机分析。

1. **保持 100% 通用，严禁特化硬编码**
   - `ChiralPacker.Core` 与 `ChiralPacker.Cli` 中**绝不允许**写死针对单一实体（如仅针对 Odradek 或 BB Pod）的对象 ID、魔数偏移或特判分支。
   - 实体特定的入口与状态机偏移配置一律放在 [`profiles/*.json`](profiles/)。
   - 一次性定向逆向/验证脚本一律放入 Agent 会话的 `scratch/` 临时目录，严禁污染主工程源码。
2. **游戏目录绝对只读**
   - 严禁修改、覆盖或写入游戏安装目录（`--game-dir` / `CHIRALPACKER_GAME_DIR`）下的任何文件（`.core`、`.stream`、`DS2.exe`、`LocalCacheWinGame\fullgame.dll` 等）。
3. **跨环境可移植性（无本机硬依赖）**
   - 可以自动探测本机便利路径（例如同级目录的 `..\Odradek-wwise-namer\sound_wem_mapping*.json` 或本地工具目录），但**必须支持参数/环境变量覆盖**，且在新环境缺失外部文件时通过 `doctor` / `setup-tools` 或清晰的报错优雅降级。
4. **UTF-8 无 BOM**
   - 所有导出的 JSON、TXTP、清单与报告文件统一使用 **UTF-8 without BOM**（代码中复用 `PackerJson.Utf8NoBom`）。
5. **干净的 Git 提交边界**
   - 提交前用 `git status --short` 核对，**只暂存与本次任务相关的追踪文件**；不要擅自提交根目录下的用户本地研究草稿、测试 `.txtp` 或压缩包（如 `out.zip`），不要随意改动 `OdradekSharp` 子模块指针（除非明确同步子模块更新）。

---

## 2. 仓库目录结构

```text
ChiralPacker/
├─ ChiralPacker.sln
├─ OdradekSharp/                 # Git Submodule: Decima 包读取、RTTI、ReferenceScanner、PE/Iced 反汇编 (OdradekSharp.Exe)
├─ profiles/                     # 抗补丁偏移的实体预设 (推荐用 seedTypes 反查所属 EntityResource)
│  ├─ bb_pod.json
│  └─ odradek.json
├─ src/
│  ├─ ChiralPacker.Core/
│  │  ├─ Config/                 # EntityProfile, ToolLocator, ToolBootstrapper, EnvironmentDoctor, PackerJson
│  │  ├─ Crawling/               # EntityCrawler (跨组 BFS), TraversalPolicy, EntityFinder, AudioNameFinder
│  │  ├─ Streaming/              # StreamingPayloadResolver (高分辨率流式 Mip / 顶点与索引缓冲)
│  │  ├─ Formats/                # CastWriter, DdsWriter, PngTextureWriter, EdgeAnimRunner, WwiseBankIndexer/WwiserService/PortableTxtpRewriter
│  │  ├─ Exporters/              # Model, TextureMaterial, Fx, Animation, Audio, EntityLogic, StateMachine 导出器
│  │  └─ Manifest/               # ManifestBuilder (全产物 SHA-256 清单)
│  └─ ChiralPacker.Cli/          # CLI 入口 (Program.cs) + 内置零依赖 HttpListener Web 服务 (UiServer.cs)
├─ tools/
│  └─ wwiser/wwiser_cli.py       # wwiser 批量生成 TXTP 桥接脚本（二进制工具本身被 .gitignore 忽略）
├─ ui/
│  ├─ index.html                 # 单文件零依赖前端 GUI（支持本地服务流式运行 + file:// 静态命令生成双模式）
│  └─ start-gui.bat              # Windows 一键启动脚本
└─ out/                          # 默认输出目录（.gitignore 忽略；默认启用 out/_shared 归档跨实体公共贴图）
```

---

## 3. 构建与 CLI 命令速查

### 构建
```powershell
dotnet build ChiralPacker.sln -c Release
```
> **Windows 进程锁注意**：若用户正开着 `chiralpacker ui` 本地 GUI，`bin\Release\net10.0\chiralpacker.exe` 会被锁定。**不要强杀用户的 `chiralpacker` 进程**；如需仅验证代码编译，可指定独立输出路径 `-p:OutputPath=obj\verify_out\` 并在验证后删除临时目录。

### 子命令一览
```powershell
# 1. 环境与外部工具链检查 / 自动下载 (wwiser, vgmstream 等)
chiralpacker doctor [--game-dir <dir>] [--tools-dir <dir>] [--json]
chiralpacker setup-tools [--tools-dir <dir>] [--force]

# 2. 按 RTTI 类型关键词搜索并自动反查所属 EntityResource
chiralpacker find <pattern> --game-dir <dir> [--exact] [--parents] [--no-owners] [--limit N] [--save-profile <name>]

# 3. 按音频文件名 / WEM ID / TXTP 名查 sound_wem_mapping*.json 并默认动态跨多层父组向上反查所属 EntityResource
chiralpacker find-audio <audio_name_or_file> [--game-dir <dir>] [--sound-map <path>] [--exact] [--no-parents] [--no-owners] [--max-hops 6]

# 4. 仅预览资产依赖闭包（不解包大文件）
chiralpacker crawl --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <file.json>] [--edges]

# 5. 快速导出指定坐标的原始未经改名 JSON（支持可选 JointID UUID 反查）
chiralpacker dump --game-dir <dir> --ids <g:i,...> [--resolve-uuids <uuid,...>] [--out <dir>]

# 6. 完整资产包导出（默认启用 <out>/_shared 共享目录；显式关闭传 --no-shared）
chiralpacker pack --game-dir <dir> (--root <g:i>... | --profile <name|path>) [--out <dir>] [--name <bundle>] [--shared-dir <dir> | --no-shared] [--exclude-common-paint] [--all-lods] [--no-png] [--flip-normal-y] [--audio-variants default|all|none] [--random-samples 3] [--export-haptics] [--export-audio-layers]

# 7. 启动本地 HTML GUI（默认 http://127.0.0.1:5290/）
chiralpacker ui [--port 5290] [--game-dir <dir>] [--no-open]
```

> **选 `--root` 的实战提醒**：
> - 打包独立装备/载具/挂件时，应传入其自身的 `EntityResource` 坐标（或使用 `--profile`）。
> - **切勿盲目对 `DSPlayerEntityResource`（如 `31126:64` Sam 玩家主实体）执行全量 `pack`**，否则会顺着引用把玩家全身换装、海量共用动画与常驻音效一并拉出。若某组音效（如雨衣音效）直接挂在玩家主实体字段上，可先 `dump --ids 31126:64` 查看字段，再仅将目标 `GraphSoundResource` 或 `ArtPartsModelResource` 坐标传入 `pack --root`。

---

## 4. 已验证的 DS2 / Decima 引擎技术事实

后续开发或考据时请直接复用以下已实锤结论，避免走弯路：

1. **贴图通道与法线 Z 分量重建**
   - DS2 材质通过 `TextureSet` 的 `PackingInfo` 将多张灰度/通道贴图打包在 RGBA 各通道中；导出时应以 `PackingInfo` 为准拆出语义通道 PNG，同时保留原始无损 `packed_dds/`。
   - 法线贴图在包内仅存双通道 XY（BC5），导出 PNG 时**不能将蓝色通道填死为 128**，必须按单位法线向量重建：$Z = \sqrt{\max(0, 1 - X^2 - Y^2)}$（支持 `--flip-normal-y` 切换 DirectX/OpenGL 绿通道方向）。
   - 特效贴图与关联的 `RenderEffect`、粒子及曲线资源单独归档至 `fx/`；跨模型复用的通用损伤/血迹/锈迹贴图默认提取到 `<out>/_shared/`。
2. **Wwise 音频与 DualSense 手柄振动轨剥离**
   - Decima 导出的 `.bnk` 末尾可能带对齐补零，解析前需按 chunk 实际长度裁剪；调用 `wwiser` 生成 `.txtp` 时需连同 `Init` bank（`1355168291`）一并载入以完整解析总线与状态引用。
   - 许多事件在同一个 `.txtp` 中混入了输出给手柄马达的振动音频轨。判定标准为路由至 `CAkAudioDevice`（`eHircType = 21`）且插件 ID 为 **`Wwise Motion` (`0x01FB0007`)** 的总线分支；默认自动剥离该分支（仅在 `--export-haptics` 时导出）。
   - 复杂随机容器不做笛卡尔积全排列，默认保留分轨/结构并按 `--random-samples` 渲染代表性混音。
3. **`LocalCacheWinGame\fullgame.dll` 原生节点图符号注册协议**
   - `GraphProgramResource` / `AnimationGraphProgramResource` / `PoseDeformerGraphProgramResource` 的编译后机器码位于 `LocalCacheWinGame\fullgame.dll`，DLL 内**不保留**明文 `EntryPoint_*` 字符串。
   - `fullgame.dll` 的 PE 导出函数 `CacheLibraryExports`（序号 1）向主程序回调传入位于 `.data` 段的注册表数组，每条记录 **24 字节**：
     ```c
     struct LibraryExportEntry {
         uint64_t murmur3_h1; // MurmurHash3_x64_128(entry_point_ascii_without_null, seed = 42) 低 64 位
         uint64_t murmur3_h2; // MurmurHash3_x64_128(entry_point_ascii_without_null, seed = 42) 高 64 位
         uint64_t func_va;    // 目标函数在 fullgame.dll 中的 VA (减去 ImageBase 0x180000000 即 RVA)
     };
     ```
4. **动画事件与 Decima 组件消息派发**
   - 并非所有动画事件标签（如 `SkeletonAnimationEventText`）都会在 `DS2.exe` 的 `.rdata` 中留下明文字符串交叉引用；原生组件常在 `ComponentResource` 中直接持有目标事件 Payload 的 `Ref`，并在 `MsgAnimationEventStarts` 消息处理器中直接对 `msg->Payload` 做**对象指针相等比较**。
   - Decima 原生组件的 `Msg*` 消息处理器表位于 `DS2.exe` `.data` 段的组件 RTTI 元数据附近，成对存放 `{ MsgRTTI*, HandlerThunk* }`。

---

## 5. 原生逆向与证据补全规范

当任务涉及 `DS2.exe` / `fullgame.dll` 逆向考据时：

- **先验构建指纹**：执行任何固定地址分析前，先校验目标二进制文件的字节大小、PE Timestamp、`ImageBase` 与 **SHA-256**；若构建不同，必须先重新定位再分析，严禁盲套旧 RVA。
- **每个函数记录要素**：模块名、RVA、VA（含 `ImageBase`）、文件偏移、函数边界依据（如 `.pdata` `RUNTIME_FUNCTION`）、直接调用者/被调用者、关键寄存器与结构体偏移。
- **严格证据分级**：
  - **直接证据（Grade A）**：原始未改名对象 JSON 字段、反汇编确认的读写偏移、明确的条件跳转与调用链。
  - **强推断（Grade B）**：多处独立直接证据交叉吻合，但尚缺最后一跳动态执行确认（须写明前提假设）。
  - **工程适配（Grade C）**：面向目标引擎（如 Unity/Blender）的等价近似实现，须与原版事实明确区分。
  - **未知（Grade U）**：证据不足项**必须诚实保留为未知**，写明已尝试路径、阻塞点与下一步所需的最小材料，严禁靠字段同名或视觉猜测填空。
- **增量原则**：先核查 `out/` 下已有报告与原始 JSON，只补缺口，不重复批量解包已导出的大型资产包。

---

## 6. Windows / PowerShell 环境注意事项

- 默认终端为 **Windows PowerShell 5.1**（非 bash、非 pwsh 7）：命令串联请使用 `;` 并检查 `$LASTEXITCODE`，不要使用 `&&` / `||` 或 POSIX 工具链假设。
- 涉及复杂花括号、引号转义或多行逻辑的 Python / C# 诊断分析，**优先写成 `scratch/` 下的独立脚本文件再执行**，避免 PowerShell `python -c "..."` 引号吞字报错。
