# ChiralPacker

**ChiralPacker** 是面向 **《死亡搁浅 2》（Death Stranding 2: On the Beach / Decima Engine）** 的通用实体资产闭环打包工具（基于 C# / .NET 10）。

只需指定任意实体的根对象坐标（`Group:Index`）或抗补丁偏移的预设（`profiles/*.json`），即可自动跨 `.core` / `.stream` 包完成依赖闭包抓取，并一键导出可直接导入 **Blender / Unity / Maya** 的完整资产包（模型、解包通道贴图、材质关系、特效曲线、骨骼动画及事件、去手柄振动轨音频、组件逻辑与原生状态机分析）。

内置**零依赖本地可视化 Web GUI** 与完整的命令行工具（CLI）。

---

## 核心特性

- **跨组依赖自动抓取（Cross-Group BFS）**：从 `EntityResource`（或任意子资源）出发，按类型语义边界自动收集下游资产，不会失控拖出整张地图或无关常驻资源。
- **零依赖可视化 HTML GUI**：运行 `chiralpacker ui` 或双击 [`ui/start-gui.bat`](ui/start-gui.bat) 即可在浏览器中使用图形界面勾选参数、搜索实体、按音频名反查坐标并实时查看流式日志；也支持离线双击打开 [`ui/index.html`](ui/index.html) 作为命令生成器使用。
- **3D 模型与骨骼（`.cast`）**：自动解析流式高模缓冲，结合 `EdgeAnimSkeleton` 基础绑定姿态与 `ModelPartResource` 部件名直出 `.cast` 模型。
- **材质与 `PackingInfo` 通道解包贴图（DDS + PNG）**：
  - 保留无损原始 `packed_dds/`，同时严格按 Decima `TextureSet` 的 `PackingInfo` 自动拆出语义通道 PNG（Color / Normal / Roughness / Reflectance / AO / Mask 等）。
  - 针对包内去掉蓝色通道的 BC5 双通道法线贴图，自动按单位向量公式 $Z = \sqrt{\max(0, 1 - X^2 - Y^2)}$ 重建 Z 分量（支持 `--flip-normal-y` 切换 DirectX / OpenGL 绿通道方向）。
  - 默认启用 `<out>/_shared` 共享目录，自动归并跨实体复用的公共损伤/血迹/锈迹贴图。
- **特效与曲线单独归档（`fx/`）**：将特效贴图及关联的 `RenderEffect`、粒子参数、曲线与渐变资源单独整理至 `fx/`。
- **骨骼动画与完整事件时间轴（SMD + JSON）**：调用 EdgeAnim 工具链将动画转换为 `.smd`，同时导出所有 `SkeletonAnimationEvent` 的精确时间轴、标签与原始载荷。
- **Wwise 音频闭环与 DualSense 振动轨自动剥离**：
  - 自动裁剪 `.bnk` 尾部对齐补零，连同 `Init` bank（`1355168291`）调用 `wwiser` 生成便携 `.txtp` 并由 `vgmstream` 渲染 `.wav`。
  - **自动识别并剥离输出到 DualSense 手柄马达的 `Wwise Motion` (`0x01FB0007`) 振动轨**（可通过 `--export-haptics` 显式导出）。
  - 对多层随机池容器保留分轨与结构，默认按 `--random-samples` 渲染代表性混音，避免笛卡尔积组合爆炸。
- **音频名逆向反查（`find-audio`）**：支持直接输入音频文件名（`.wav` / `.wem` / `.txtp`）或 WEM ID，配合 `sound_wem_mapping*.json` 自动沿引用链向上反查所属的 `EntityResource` 坐标。
- **组件逻辑与原生状态机分析**：导出原始未改名组件 JSON、灯光/显隐/材质语义摘要、`DS2.exe` 原生 C++ 组件虚表与动画事件交叉引用，以及全文件 SHA-256 校验清单 `manifest.json`。

---

## 快速上手

### 1. 环境要求
- **.NET 10 SDK**（Windows x64）
- 本地已安装正版 PC 版《死亡搁浅 2》（工具仅**只读**访问游戏目录）
- Python 3（用于运行 `wwiser` 生成 `.txtp`；也可由 `setup-tools` 检查）

### 2. 克隆与编译
仓库包含 [`OdradekSharp`](https://github.com/laiyoi/odradeksharp) 子模块，克隆时请加上 `--recurse-submodules`：

```powershell
git clone --recurse-submodules https://github.com/laiyoi/ChiralPacker.git
cd ChiralPacker
dotnet build ChiralPacker.sln -c Release
```

### 3. 检查与自动安装外部音频工具链
首次使用前可执行 `setup-tools` 自动下载 `wwiser.pyz` 与 `vgmstream-cli` 到本地 `tools/` 目录，并用 `doctor` 自检：

```powershell
.\src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe setup-tools
.\src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe doctor --game-dir "K:\SteamLibrary\steamapps\common\DEATH STRANDING 2 - ON THE BEACH"
```

### 4. 启动可视化 GUI（推荐）
直接双击 [`ui/start-gui.bat`](ui/start-gui.bat)，或在终端运行：

```powershell
.\src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe ui
```
浏览器会自动打开 `http://127.0.0.1:5290/`：
- 顶部填写一次游戏目录后自动记忆；
- 支持 **Pack / Find / Find Audio / Crawl / Dump / Doctor** 全功能标签页；
- 在 **Find** 或 **Find Audio** 中搜到的 `EntityResource` 坐标会生成可点击标签，一键填入 **Pack `--root`**。

---

## CLI 常用命令示例

> 可设置环境变量 `$env:CHIRALPACKER_GAME_DIR = "K:\SteamLibrary\steamapps\common\DEATH STRANDING 2 - ON THE BEACH"`，省去每次手写 `--game-dir`。

### 按内置预设一键打包（BB 舱 / 奥卓德克）
```powershell
chiralpacker pack --profile bb_pod --game-dir "<DS2目录>"
chiralpacker pack --profile odradek --game-dir "<DS2目录>"
```

### 搜索未知实体并打包
```powershell
# 1. 按类型关键词搜索并自动反查所属 EntityResource（可加 --save-profile 保存为预设）
chiralpacker find coffin --game-dir "<DS2目录>"

# 2. 先预览依赖规模（可选）
chiralpacker crawl --root 12345:67 --game-dir "<DS2目录>"

# 3. 打包目标 EntityResource（默认启用 out/_shared 归并公共贴图；加 --no-shared 可关闭）
chiralpacker pack --root 12345:67 --name coffin_board --game-dir "<DS2目录>"
```

### 输入已知音频文件名反查所属实体
```powershell
chiralpacker find-audio sd_sfx_odr_sam_mvmt_lp_slow.wav --game-dir "<DS2目录>" --sound-map "<sound_wem_mapping.json路径>"
```

### 快速导出指定对象的原始未改名 JSON（及骨骼 UUID 反查）
```powershell
chiralpacker dump --ids 31126:6696,31126:25275 --resolve-uuids 97f784e9-cd22-5c44-bc40-6e8abf539873 --out out/dump --game-dir "<DS2目录>"
```

> **提示**：请勿直接将玩家主实体 `DSPlayerEntityResource`（如 `31126:64`）作为 `pack --root` 全量打包，否则会把 Sam 全身换装、海量共用动画与常驻音效全部拉出。若只需提取直接挂在玩家主实体字段上的某组音效或部件，可先 `dump --ids 31126:64` 查看字段，再仅对目标 `GraphSoundResource` 或 `ArtPartsModelResource` 坐标执行 `pack --root`。

---

## 导出资产包目录结构

```text
out/
├─ _shared/                        # 跨实体复用的公共损伤/血迹/锈迹贴图（默认启用）
└─ <bundle_name>/
   ├─ model/                       # .cast 模型（含骨架绑定姿态与 ModelPart 网格命名）
   ├─ textures/
   │  ├─ packed_dds/               # 原始无损 BC1–BC7 DDS
   │  └─ *.png                     # 按 PackingInfo 拆通道后的语义贴图 & Z 重建法线贴图
   ├─ materials/                   # materials.json（ShadingGroup -> Shader / 贴图槽位映射）
   ├─ fx/                          # 特效专用贴图、RenderEffect、粒子配置与曲线 JSON
   ├─ animations/                  # .smd 骨骼动画 + animation_events.json（完整事件时间轴与载荷）
   ├─ audio/
   │  ├─ wem/                      # 从 BNK / 流文件中提取的去重 .wem
   │  ├─ txtp/                     # 剥离手柄振动轨后的便携相对路径 .txtp
   │  ├─ events_wav/               # 渲染好的事件混音 / 随机采样 .wav
   │  ├─ layers_wav/               # 分轨 .wav（--export-audio-layers 时生成）
   │  ├─ haptics_wav/              # DualSense 振动音频轨（--export-haptics 时生成）
   │  └─ audio_graph_json/         # 关联的音频图与参数 JSON
   ├─ raw_entity_json/             # 根实体与 components/ 原始未改名 JSON + 语义摘要
   ├─ state_machine/               # DS2.exe 原生 C++ 组件虚表、事件交叉引用与状态机报告
   ├─ crawl_summary.json           # 依赖闭包节点统计
   └─ manifest.json                # 全产物文件列表、工具版本与 SHA-256 校验和
```

---

## 自定义预设（`profiles/*.json`）

游戏补丁更新后，包内对象的 `Group:Index` 坐标可能发生漂移。`ChiralPacker` 支持使用 **`seedTypes`（组件 RTTI 类型名）** 自动反查所属 `EntityResource`，实现跨补丁稳定打包（详见 [`profiles/odradek.json`](profiles/odradek.json) 与 [`profiles/bb_pod.json`](profiles/bb_pod.json)）：

```json
{
  "name": "bb_pod",
  "description": "DS2 BB Pod entity preset",
  "seedTypes": [
    "DSBBPodComponentResource"
  ]
}
```

---

## 环境变量一览

| 环境变量 | 说明 |
| :--- | :--- |
| `CHIRALPACKER_GAME_DIR` | 默认《死亡搁浅 2》游戏根目录（等效于 `--game-dir`） |
| `CHIRALPACKER_TOOLS_DIR` | 外部工具目录（存放 `wwiser.pyz`、`vgmstream-cli`、`EdgeAnim` 工具） |
| `CHIRALPACKER_SOUND_MAP` | `Odradek-wwise-namer` 生成的 `sound_wem_mapping*.json` 路径（供 `find-audio` 使用） |

---

## 协作与开发

面向 AI Coding / Research Agents 的架构边界、工程红线与已验证 Decima 引擎技术事实，请参阅 **[AGENTS.md](AGENTS.md)**。

## 致谢与声明

- Decima 包解析、RTTI 与反汇编底层基于 [`OdradekSharp`](https://github.com/laiyoi/odradeksharp)
- Wwise `.bnk` / `.txtp` 解析与音频解码依赖 [wwiser](https://github.com/bnnm/wwiser) 与 [vgmstream](https://github.com/vgmstream/vgmstream)
- `.cast` 模型格式遵循 [Cast](https://github.com/dtzxporter/cast) 规范
- 本工具仅用于技术研究与个人学习，以只读方式读取用户本地合法拥有的游戏文件，不包含也不分发任何游戏本体资产。
