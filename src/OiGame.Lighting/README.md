# OiGame.Lighting

灯效模块面向 .NET 11，使用 `ManagedLightingBackend`。仅测试项目下的 Legacy 保留旧封送布局和桥接逻辑作为回归对照。构建和设备支持见 [OiGame.Hardware](../../../OiGame.Hardware/README.md)。

运行时使用 C# 15 的 `LightingMode` 联合类型。`LightingRequest.Effect` 接受 `DeviceLighting`、`GlobalLighting` 或 `SpatialLighting`。前两者使用 `EasyEffectParameters`，空间模式使用 `SpaceEffectParameters`。`Mode` 由当前分支推导。旧 C# 调用方需要改为给 `Effect` 赋值，例如 `new LightingRequest { DeviceKeys = new[] { key }, Effect = new DeviceLighting(new() { Effect = EasyEffect.Breath }) }`。磁盘配置继续使用 v1 的 `DeviceCalc`、`EasyCalc` 和 `SpaceCalc`，原有预设和校色数据无需迁移。

`LightingApplyResult` 使用封闭类型层次。调用方可匹配 `Rejected` 并读取其 `Issue`，或在 `Failed` 时提示部分设备可能已收到命令。`Simulated`、`SubmittedUnverified` 与 `VerifiedByReadback` 分别表示模拟、未读回的提交和读回验证。现有硬件后端只报告未读回的提交。温度联动通过 `WithTemperature` 同时绑定传感器和首个样本，界面从 `LightingCoordinator.ActiveTemperature` 获取当前绑定。

- LightingCoordinator 在同一个工作线程执行初始化、动画时钟、下发、暂停和释放。动画按单调时间跳过错过的帧，静态场景无定时刷新。
- 单设备、全局、空间三种模式保留旧配置字段。全局或空间场景移除设备时恢复之前提交的单设备场景，没有历史设置时使用彩虹。逐灯颜色不一致时使用完整帧。
- 支持 RGB 顺序和校正、温度阈值及过期策略、WASAPI 播放回环。没有 Chroma 或沉浸输入源时拒绝提交。硬件写入结果只标记为 SubmittedUnverified。
- 独占互斥量和进程冲突检查沿用原应用规则。启动、休眠恢复和手动刷新共用显卡型号查询流程。每次重新枚举都会分配新的设备代号。调用方如需单次被动读取，可显式传入 `RefreshAsync(queryIdentity: false)`。

[ChannelCorrection](ChannelCorrection.cs) 在创建场景时为每个通道准备好 RGB 字节顺序。支持 SSSE3 时每轮处理 5 颗灯珠，向量末字节保持原值，剩余灯珠按 `Rgb.Correct` 处理。1 至 5 颗灯珠、超出向量计算范围的增益和不支持 SSSE3 的处理器使用标量实现。默认 RGB 顺序且无校色时跳过处理。

从 OiGame 目录运行 `dotnet run --project tests/OiGame.Lighting.Tests -c Release -- --bench` 可测量 6 种实际渲染路径。计时不包括设备写入，详见[基准方法与结果](../../validation/phase3/README.md)。

真实设备上的颜色、分区、空间坐标、音乐和热插拔待验。测试命令为 OiGame 目录下的 ./test.ps1。
