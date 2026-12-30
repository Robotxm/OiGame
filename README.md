# OiGame

开源的 iGame Center 实现，支持硬件监控和灯效控制。

硬件交互部分重新实现的 [OiGame.Hardware](https://github.com/Robotxm/OiGame.Hardware) SDK。

## 兼容性

### 软件兼容性

- 最低支持 Windows 10 2004 (19041)

- 仅支持 x64 架构

### 硬件兼容性

在 RTX 4090 AD OC 上测试通过，包括雷蛇联动在内的全部灯效控制功能均可正常使用。

## 功能预览

| 硬件监控 | 灯效控制 |
| :---: | :---: |
| [![深色模式下的 CPU 温度曲线和传感器读数](res/monitoring-dark.png)](res/monitoring-dark.png) | [![深色模式下的呼吸灯效和颜色设置](res/lighting-dark.png)](res/lighting-dark.png) |

## 关于硬件监控

OiGame 使用 LibreHardwareMonitor 监控硬件。读取 CPU 温度、功耗等数据需要 PawnIO 驱动。发布版中随附官方安装程序，启动时若未检测到驱动，OiGame 会提示安装。

跳过安装仍可使用基础硬件监控和灯效控制。

## 第三方项目与许可

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)：采用 [Mozilla Public License 2.0（MPL-2.0）](third-party/licenses/MPL-2.0.txt)，OiGame 以 [NuGet 程序包](https://www.nuget.org/packages/LibreHardwareMonitorLib)的形式引入。
