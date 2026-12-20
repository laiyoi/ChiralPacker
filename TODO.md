# ChiralPacker TODO

## 计划支持的功能

### 1. `AnimationStreamingEventResource` 过场流式动画导出（暂缓）
- **背景**：部分长过场动画（Sequence / Cutscene）不以单个 `SkeletonAnimationResource` 存在，而是打包在 `AnimationStreamingEventResource`（如 `19138:28`、`552:2`）中，包含整场过场所有角色、道具、镜头的多轨分块 EdgeAnim（魔数 `80AE`）数据。
- **已验证结构（样本 `19138:28`）**：
  - `InitialBlockInfo`（`BlockID = -1`）↔ `InitialAnimationBlock`：内联在 `.core` 中的第 `0..1` 帧开场姿态（防流式未就绪时 T-pose），长度与 `InitialBlockInfo.Size` 精确一致，开头为标准 EdgeAnim 魔数 `80AE`。
  - `AnimationBlockInfos[].BlockInfos[]` ↔ `StreamingDataSources[]`：外部 `.stream` 文件中的完整时间轴主体动画块（通常按 `NumFramesPerBlock = 300` 帧切块），各 Block `Offset + Size` 总和精确等于 `StreamingDataSources[].Length`。
  - 每个 Block 内的 `AnimInfos[]` 给出各动画轨道的 `UUID`、块内 `Offset`、`Size` 及 `StartFrame..StopFrame`；`AnimationEventInfos[]` 记录对应 `UUID` 的 `Duration`、`SampleRate`、`LoopMode` 等元数据；`LastInfoUUIDs` / `LastInfoTransforms` 记录过场结束时的世界空间终态变换。
- **后续实现思路**：
  1. 解析 `StreamingDataSources` 读出完整流字节，按 `Block.Offset + AnimInfo.Offset` 与 `AnimInfo.Size` 切出每个时间块的 `80AE` EdgeAnim 片段；
  2. 通过 `UUID` 关联到对应过场事件/实体所用的 `Skeleton`（获取 `.edgeskel` 与 `Joints` 名称表）；
  3. 用 EdgeAnim 工具链反编译各块并按同一 `UUID` 拼接 `StartFrame..StopFrame` 时间轴，输出完整 `.smd`。
