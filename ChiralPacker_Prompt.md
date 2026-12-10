# ChiralPacker — 项目架构与启动提示词（Carbon 修订版 v3：新环境自举与零预置可移植）

> 将本文件放进 `ChiralPacker` 工作区，或直接作为新对话的首条指令。本版本已结合 `OdradekSharp`、`DS2EdgeAnimDealer` 与 `Odradek-wwise-namer` 真实源码，集成了 `wwiser` + `.txtp` 事件级混音管线，并确立了**「新环境零预置冷启动自举 + 本机已有缓存可选加速」**的可移植工程架构。

---

## 一、项目目标

开发 **`ChiralPacker`**（C# / .NET 10 原生实现，可独立发布为便携发行包，辅以下游独立 Python / Blender / Unity 导入脚本）：

**核心定位**：在**任何仅安装了《死亡搁浅 2》游戏本体的全新 Windows 环境**下，给定**一个或多个根对象**（`EntityResource` / `EntityComponentResource` / `Config` 的 `group:index`），在有界依赖图策略下自动递归收集并**一键打包导出**该实体的完整资产闭环：

1. **模型与骨架（原生 C# `.cast` 导出，运行期零 Java 依赖）**：
   - 开发期对照 `ShadelessFox/odradek`（`odradek-viewer-model`）算法，在 C# 中原生实现 `.cast` 模型与骨架序列化，完整保留 LOD 网格（默认最高清 LOD0 + 可选全 LOD）、骨骼层级、局部/全局 Bind Pose、蒙皮权重、UV 多通道、顶点色与材质槽位绑定；
   - **流式几何缓冲拼接**：当 `VertexArrayResource` / `IndexArrayResource` / `DataBufferResource` 的 `IsStreaming == true` 时，直接从游戏 `.core.stream`（`StreamingDataSource`）读取真实顶点/索引字节。
2. **全分辨率贴图（原生 C# `.dds` + 可选 `.png`）**：
   - 沿 `ShadingGroup` → `KJPRTMatResource` / `TextureSet` → `Texture`（及 `TextureList` / `UITexture`）收集贴图；
   - **流式高精度 Mip 拼接**：合并外部 `StreamingDataSource` 中的顶层高清 `StreamedMips` 与内联尾部 `EmbeddedData`，输出全分辨率 `.dds`（及按需解码 `.png`）。
3. **标准化材质与采样语义（`materials.json`）**：
   - 导出标准化 `materials.json` + 原始 `KJPRTMatResource` / `ShadingGroup` / `TextureSet` JSON；
   - 显式记录每张贴图的 `pixel_format`（如 `BC5` 双通道法线需重建 Z）、`color_space`（`sRGB` vs `Linear`）、法线 Y 轴朝向与通道打包提示，消除下游 Blender / Unity（PBR / LilToon / Poiyomi）重建时的 Gamma 发白与法线反相问题。
4. **动画、EdgeAnim 解码与事件时间轴**：
   - 收集挂接的 `DSSimpleAnimationComponentResource`（严格保留 `AnimationResources[0..N-1]` 下标顺序）与独立 `SkeletonAnimationResource`；
   - **EdgeAnim 解码主链路与优雅降级**：由 C# 提取 `EdgeAnimSkeleton`（`.edgeskel`）+ `AnimationData`（`.edgeanim`），调用随包 `tools/edgeanim/` 下的 `edgeanimdecompiler64.exe` → `Edgetosmd_i.exe` 产出 `.smd`，并**由 C# 自动根据 `SkeletonResource.Joints` 注入完整的 `nodes` 骨骼名头**（可选转为 `.cast` Animation）；若新环境未放置闭源 EdgeAnim 工具，则自动降级导出 `animation_map.json` + `.edgeskel`/`.edgeanim` 原始流并在 `manifest.json` 明确标记 `skipped (missing edgeanim toolchain)`，绝不整包崩溃；
   - **骨架与坐标系契约**：确保模型 `.cast` 的骨骼命名、索引、Bind Pose 与动画 `.smd`/`.cast` 严格同源且坐标系一致。
5. **基于 `wwiser` + `.txtp` + `vgmstream` 的双层音频闭环（支持冷启动按需自举）**：
   - 覆盖**动画事件驱动**（`SkeletonAnimationEventSound` + `MorphemeEventMappingsResource`）与**实体/组件/NodeGraph 挂载驱动**两条链路，沿 `GraphSoundResource` → `GraphProgramResource` → `NodeConstantsResource` → `WwiseID` 解析目标 Wwise Event ID；
   - **冷启动零预置按需生成（默认主路径，无需预跑全游戏 10GB 音频）**：
     1. 首次运行时自动在本地缓存目录（`<cache>/audio_<graph_hash>/`）建立轻量的 `BankIndex`（74 个 `WwiseBankResource` 的 HIRC Event/Media 清单）与 `WemIndex`（`WemID -> WwiseWemResource ObjectId` 坐标表，绑定 `streaming_graph.core` 哈希，游戏更新自动重建）；
     2. 仅将当前实体命中的**那少数几个（通常 1~3 个）`WwiseBankResource`** 导出临时 `.bnk`，调用内置 `wwiser_cli.py` + `wwiser.pyz`（若存在 `wwnames.db3` 则自动加载还原可读名，不存在也完全正常生成 ID 版 `.txtp`）秒级生成局部 `.txtp`；
     3. 同时兼容 `--wwiser-cache <dir>`：若用户已有预生成的 `Extracted_Banks/txtp` 目录，可直接挂载跳过 `wwiser` 调用；
   - **双层自包含音频产物**：
     1. **事件混音层（`events_wav/` + 便携重写版 `txtp/`）**：把 `.txtp` 依赖的内嵌 `.bnk #index` 与流式 `WwiseWemResource` 统一提取至包内 `wem/<mediaId>.wem`，改写为脱离大 `.bnk` 的包内相对路径 `../wem/<mediaId>.wem`，再用 `vgmstream-cli.exe` 渲染出完整多层混音 `.wav`；
     2. **原子素材层（`wem/` + 可选 `layers_wav/`）**：保留去重 `.wem` 与单轨 `.wav`；
   - 输出 `audio_event_map.json` 与 `unresolved_audio_refs.json`。
6. **原生状态机证据（可选插件化 Profile）**：
   - 当实体包含 `DSSimpleAnimationComponentResource` 且游戏目录存在 `DS2.exe` 时，基于 `PeImage` + `MsvcRttiScanner` + `X64StateAnimAnalyzer` 按 `StateMachineProfile`（如 `profiles/odradek.json`）或 RTTI 探测提取状态机证据；未命中确定 Profile 时诚实标记 `skipped`。
7. **统一清单与严格证据分级（`manifest.json`）**：
   - 无 BOM UTF-8 输出，完整记录 `resource_group`、`object_index`、`resource_type`、`source_id`、`source_path`、`ref_chain`、`export_path`、`sha256`、`status`、`evidence`（`exact_reference` / `code_inference` / `heuristic` / `unresolved`）、`unresolved_reason`。

---

## 二、可移植性与新环境自举原则（必须遵守）

1. **严禁硬编码任何本机绝对路径或跨盘源码引用**：
   - 代码中**绝不允许**出现 `K:\...`、`E:\DS2EdgeAnimDealer`、`E:\Odradek-wwise-namer`、`D:\下载` 等本机路径；所有路径均通过 CLI 参数、环境变量、`chiralpacker.json` 配置文件或相对于 `<AppContext.BaseDirectory>` 的标准目录解析。
   - **仓库自包含编译**：将 `OdradekSharp` 核心代码（连同 `Data/types.json`、`Data/extensions.json`）直接纳入 `ChiralPacker` 仓库内部（如 `src/OdradekSharp` 或 git submodule），确保任何新机器 `git clone` 后仅凭 `.NET 10 SDK` 执行 `dotnet build` 即可一次编译通过，不依赖外部兄弟文件夹。
2. **外部工具链统一收敛至 `./tools/` + 一键自举命令 `chiralpacker setup-tools`**：
   - 统一工具查找优先级：`CLI 显式参数 / 配置文件` → `<exe目录>/tools/` → `系统 PATH`；
   - 内置 `chiralpacker setup-tools` 子命令（参考 `WemLabeler` 的自动装工具机制），在新环境下可一键从官方 GitHub / Python 源自动下载并校验解压开源工具链至 `tools/`：
     - `tools/vgmstream/vgmstream-cli.exe`（来自 `vgmstream/vgmstream-releases` 的 `vgmstream-win64.zip`）；
     - `tools/wwiser/wwiser.pyz`（来自 `bnnm/wwiser` Release）；
     - `tools/python/python.exe`（来自 `python.org` 的 Windows x64 Embeddable Package，**免除新环境安装系统 Python 的要求**）；
     - `tools/wwiser/wwiser_cli.py`（直接随仓库源码内置，绕开 `wwiser.pyz` 对 `tkinter` 的依赖）；
     - `tools/wwiser/wwnames.db3`（可选增强项：有则还原可读事件/Switch 名，**无则自动无感退回十六进制/十进制 ID 命名，绝不报错**）；
     - `tools/edgeanim/`（存放 `edgeanimdecompiler64.exe`、`Edgetosmd_i.exe`：提供 `chiralpacker doctor` 环境自检命令提示缺失项；若缺失则仅跳过 `.smd` 转换并保留 `.edgeskel`/`.edgeanim` 原始动画流，不阻塞模型/贴图/音频导出）。
3. **所有缓存必须具备「冷启动按需生成 + 版本哈希校验」能力**：
   - `%LOCALAPPDATA%\Odradek\links-*.db`、`Extracted_Banks/txtp`、`wem_index.json` 均定位为**可选外部加速源**；
   - 新环境没有任何预置缓存时，`ChiralPacker` 必须完全依靠直读游戏目录下的 `LocalCacheWinGame\package\streaming_graph.core` 与 `.core` / `.core.stream` 独立完成全部爬取、局部 BNK 提取、按需 `wwiser` 解析与导出，并在自身的 `.cache/<graph_hash>/` 下按需沉淀轻量索引供后续复用。
4. **只读零侵入 & 包产物 100% 自包含**：
   - 绝不修改游戏目录任何字节；导出的资产包目录（包括重写后的 `.txtp`）不残留任何指向宿主机绝对路径的引用，打包发给第三方机器即可直接使用。

---

## 三、开发机现有资源映射（仅供当前开发/测试阶段加速与种子拷贝，不写入代码默认值）

在当前开发机上，我们可直接利用以下现成资源用于**初始化仓库 `src/OdradekSharp`、`tools/` 目录**以及**阶段 2 算法对照和阶段 4 回归校验**：

- **当前测试用游戏目录（通过 CLI `--game-dir` 传入）**：`K:\SteamLibrary\steamapps\common\DEATH STRANDING 2 - ON THE BEACH`
- **用于迁入/同步至仓库内的 `OdradekSharp` 源码种子**：`e:\DS2EdgeAnimDealer\OdradekSharp`
- **仅开发期查阅的 `ShadelessFox/odradek` Java 源码（用于 1:1 编写原生 C# `.cast` 与贴图解码，运行期无需）**：`E:\Odradek-wwise-namer\utils\_odradek_src\odradek-master`
- **可拷入本地测试 `tools/` 或通过 `--wwiser-cache` 对比测试的工具与数据**：
  - `vgmstream-cli.exe`：`D:\下载\odradek\vgmstream-r2083\vgmstream-cli.exe`
  - `wwiser.pyz` / `wwnames.db3` / `wwiser_cli.py`：`E:\Odradek-wwise-namer\`
  - `edgeanimdecompiler64.exe` / `Edgetosmd_i.exe`：`e:\DS2EdgeAnimDealer\utiles\`
  - 本机现成预热缓存（可用于对比验证冷启动按需模式与缓存模式产物完全一致）：`E:\Odradek-wwise-namer\Extracted_Banks`、`C:\Users\laiyoi\AppData\Local\Odradek\links-3b11a80e0c3b582e808cf07fc8266ddc.db`

---

## 四、已验证的 DS2 底层技术事实（防踩坑铁律）

1. **`OdradekSharp` 的 `readSubgroups: false` 跨组断链陷阱**：
   - `StreamingObjectReader.ReadGroupInternal` 中 `_resolveLinks = readSubgroups;`。调用 `ReadObject(id, readSubgroups: false)` 时，**所有指向 `SubGroups` 子组的跨组指针（`StreamingLink`）都会变成 `null`！**
   - `EntityCrawler` 必须确保跨组链接正确解析，同时按 `GroupId` 单趟聚合所需下标批量读取（`ReadGroupFiltered` + 有界 LRU 组缓存），既不断链又不反复重读大组。
2. **`wwiser` 调用的两条致命铁律**：
   - **铁律 A（`-go` 必须传相对路径）**：进程 `WorkingDirectory` 必须设为 `.bnk` 所在目录，且 `-go "txtp"` 传相对路径，避免 `wwiser` 拼出飞出盘根的 `../../../../X.bnk`；
   - **铁律 B（必须走内置 `wwiser_cli.py` 绕开 `tkinter`）**：避免嵌入式 Python 因无 `tkinter` 导入 `wwiser.wgui` 崩溃；同时必须测试**有 `wwnames.db3` 与无 `wwnames.db3` 两种场景**均能稳定解析 `.txtp` 的 Event ID。
3. **依赖图边界剪枝（防止 Graph Explosion）**：
   - 采用类型分层路由：渲染链、骨骼动画链、音频链全量深挖；未知业务 `EntityComponentResource` 与 `NodeGraph` 限深嗅探（`maxDepth <= 3` 仅捕获视觉/动画/音频叶子）；全局 AI/世界/物理材质库只记引用不展开。
4. **流式载荷与 `TextureCallback` 偏移铁律**：
   - `TypeCallbacks.TextureData` 中 `EmbeddedData` 长度固定为 `totalSize - 12`；
   - `TextureData.StreamedSize > 0` 或 `VertexArrayResource` / `IndexArrayResource` 的 `IsStreaming == true` 时，必须通过 `DecimaGame.ReadDataSource` 读取 `.core.stream` 流式数据并合并。
5. **状态机 Profile 去硬编码化 & 无 BOM UTF-8**：
   - `vslot = 0x68` / `curOffset = 0x9c` 置于 `profiles/odradek.json`，不硬编码为全局常量；
   - 所有 JSON 一律无 BOM UTF-8，路径分隔符统一为 `/`。

---

## 五、推荐的解决方案结构与标准输出目录

### 5.1 `ChiralPacker` 自包含仓库结构

```text
ChiralPacker/
├── ChiralPacker.sln
├── src/
│   ├── OdradekSharp/                 # 仓库内聚的 Decima 读取/BNK/PE 分析底层库（含 Data/types.json, extensions.json）
│   ├── ChiralPacker.Core/            # 核心打包引擎
│   │   ├── Config/                   # ToolLocator、PackerOptions、EnvironmentDoctor（工具探测、自动下载与降级判定）
│   │   ├── Cache/                    # GraphScopedCache（按 streaming_graph 哈希自动管理轻量 wem_index / bank_index）
│   │   ├── Crawling/                 # EntityCrawler、TraversalPolicy、OptionalLinkDbAccelerator
│   │   ├── Streaming/                # StreamingPayloadResolver（流式顶点/索引/贴图 Mip 拼接）
│   │   ├── Formats/
│   │   │   ├── Cast/                 # 原生 C# CastWriter（Mesh/Skeleton/Material/Anim）
│   │   │   ├── Dds/                  # 原生 C# Decima EPixelFormat -> DXGI DDS Header 封装与 PNG 解码
│   │   │   ├── EdgeAnim/             # EdgeAnimRunner（外部工具探测、并发调度、SMD nodes 头修复、缺失优雅降级）
│   │   │   └── Wwise/                # WwiserService（局部按需 BNK 生成 TXTP / 可选外部缓存）、PortableTxtpRewriter、VgmstreamRenderer
│   │   ├── Exporters/                # ModelExporter、TextureMaterialExporter、AnimationExporter、AudioExporter、StateMachineExporter
│   │   └── Manifest/                 # ManifestBuilder、Sha256Hasher、EvidenceLevel
│   └── ChiralPacker.Cli/             # CLI 入口：doctor / setup-tools / crawl / pack / verify
├── tools/                            # 运行时外部工具目录（内置 wwiser_cli.py；其余由 setup-tools 自动拉取或用户放入）
│   └── wwiser/
│       └── wwiser_cli.py
├── profiles/                         # 状态机与复合实体预设（odradek.json, bb_pod.json 等）
├── integrations/                     # 下游消费端独立脚本（Blender / Unity 导入器）
└── tests/
    └── ChiralPacker.Tests/           # 包含「零外部缓存冷启动模式」与「预热缓存模式」双路径回归测试
```

### 5.2 标准资产包输出目录结构

```text
<output>/<bundle_name>/
├── model/
│   └── <name>.cast                   # 网格 + 骨架 + 蒙皮 + 材质槽引用（含 LOD 标识）
├── textures/                         # 去重全分辨率贴图 (.dds 及可选 .png)
├── materials/
│   ├── materials.json                # 标准化 PBR/Toon 槽位映射 + 贴图编码元数据(BC5/sRGB/Mip状态)
│   └── raw_json/                     # 原始 ShadingGroup / KJPRTMatResource / TextureSet JSON
├── animations/
│   ├── animation_map.json            # 动画清单、下标顺序、帧率/时长/帧数、事件时间轴、关联骨架
│   ├── clips/                        # 修复完整骨骼头后的 .smd（及可选 .cast 动画；若缺 EdgeAnim 工具则降级跳过）
│   └── raw_edge/                     # (可选或降级时自动保留) 原始 .edgeskel / .edgeanim
├── audio/
│   ├── events_wav/                   # [主推] 由 vgmstream 渲染便携 .txtp 产出的事件级多层混音 .wav
│   ├── txtp/                         # 重写为包内 ../wem/<id>.wem 相对路径的自包含便携 .txtp
│   ├── wem/                          # 去重后的底层原子 .wem（内嵌 DIDX 与流式 WwiseWemResource 统一落盘）
│   ├── layers_wav/                   # (可选 --export-audio-layers) 单轨原子 .wem 解码出的独立 .wav
│   ├── audio_graph_json/             # GraphSound / GraphProgram / NodeConstants / WwiseID JSON
│   ├── audio_event_map.json          # 动画/装备 -> GraphSound -> WwiseID -> TXTP -> WAV/WEM 完整映射
│   └── unresolved_audio_refs.json    # 未闭环引用及确切原因
├── state_machine/                    # 仅当匹配或指定 StateMachineProfile 时生成
│   └── native_state_evidence.json
├── raw_entity_json/                  # 根实体、子实体与核心组件原始 JSON
└── manifest.json                     # 顶层打包元数据（含工具链状态）+ 全量文件 SHA256 清单与 evidence 分级
```

---

## 六、分阶段推进计划（先确认设计，再动手写代码）

1. **阶段 1（自包含仓库骨架 + `doctor` / `setup-tools` + 跨组依赖图爬虫 `EntityCrawler`）**：
   - 搭建 `ChiralPacker.sln`，将 `OdradekSharp`（含 `Data/types.json`、`extensions.json`）内聚纳入 `src/OdradekSharp`，确保新机器 `git clone` 即可独立构建；
   - 实现 `ToolLocator`、`chiralpacker doctor`（环境与工具链自检）及 `chiralpacker setup-tools`（自动拉取 `vgmstream`、`wwiser.pyz`、嵌入式 `python`）；
   - 实现不依赖任何外部预生成缓存的跨组安全 `EntityCrawler` 与 `crawl` 预览子命令。
2. **阶段 2（原生 C# 流式载荷拼接 + 模型 `.cast` + 全清贴图 + `materials.json`）**：
   - 纯 C# 实现 `StreamingPayloadResolver`、`CastWriter`、`DdsWriter`/PNG 解码与 `materials.json`（运行期零 Java / `odradek.exe` 依赖）。
3. **阶段 3（冷启动按需 `wwiser` TXTP 音频闭环 + EdgeAnim 动画管线 + 状态机 Profile + `manifest.json`）**：
   - 实现 `GraphScopedCache`（冷启动几秒内自建 `bank_index` 与 `wem_index`）+ 局部按需导出目标 `.bnk` 跑 `wwiser` 生成 `.txtp`（兼容无 `wwnames.db3` 场景，同时支持可选 `--wwiser-cache` 挂载外部缓存）；
   - 实现 `PortableTxtpRewriter` + `VgmstreamRenderer`、`EdgeAnimRunner`（含缺失工具优雅降级）、插件化 `StateMachineProfile` 与 `manifest.json`。
4. **阶段 4（双标杆实体验收 +「纯净冷启动模式」回归验证）**：
   - 分别在**完全禁用外部缓存（模拟全新机器冷启动）**与**挂载缓存**两种条件下，对 **Odradek (`31126:88` + `31126:46497`)** 和 **BB Pod (`31126:23506` / `31126:32393`)** 跑通端到端验收，确保新环境下零报错一键出包。

---

请审阅这套「新环境零预置可自举」的修订版方案；确认无误后我们立即进入 **阶段 1**。
