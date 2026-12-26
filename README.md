# DeadlockHelper

Windows 桌面助手。从玩家画面识别小地图与 HUD，利用最近约 30 秒的观测估计接下来 30 秒遇到 Gank 的风险。支持实时提醒、本地录像回放和反制规则配置。[DeadlockForecast](https://github.com/Saguraaa/DeadlockForecast) 提供 ST A2 的训练代码。

## 下载和启动

1. 在 [Releases](https://github.com/Saguraaa/DeadlockHelper/releases/latest) 下载 `DeadlockHelper-v0.1.0-win-x64.zip` 和 `SHA256SUMS.txt`。在 PowerShell 中用 `Get-FileHash .\DeadlockHelper-v0.1.0-win-x64.zip` 核对 SHA-256。确认来源后，如果压缩包属性中有“解除锁定”，先勾选并应用。
2. 把整个 ZIP 解压到有写入权限的独立目录。双击根目录的 **DLAssistant.Desktop.exe** 即可打开界面、编辑规则或查看已有的播放文件。程序自带 .NET 运行时。请保留子目录结构。
3. 首次使用画面识别时，先安装 Steam 版 Deadlock、64 位 Python 3.11 和支持 CUDA 12.8 的 NVIDIA 驱动。双击 **Setup.cmd**。脚本从本机游戏提取识别模板，并在解压目录的 `.venv` 安装 PyTorch 等依赖。首次需要联网下载 Python 包，请预留数 GB 空间。出现 `A2 ready` 后启动程序。

目标平台为 Windows 10/11 x64。遇到 OpenCvSharp 原生组件加载失败时，请检查 Microsoft Visual C++ x64 运行库。发布包未经代码签名。程序不附带游戏素材、示例录像或个人配置。

### 手动指定位置

如果未能自动发现 Steam 库，按提示输入 `pak01_dir.vpk` 的完整路径，或在解压目录执行以下命令，按实际位置调整盘符。

```powershell
.\Setup.ps1 -Vpk 'D:\SteamLibrary\steamapps\common\Deadlock\game\citadel\pak01_dir.vpk'
```

已有满足 [requirements.txt](requirements.txt) 的 CUDA 环境时，可在同一个 PowerShell 窗口执行以下命令，跳过安装。

```powershell
.\Setup.ps1 -UseExisting -Python 'D:\envs\helper\python.exe'
.\DLAssistant.Desktop.exe
```

手动指定的 `DLASSISTANT_PYTHON` 只在当前会话及其子进程生效。程序优先读取这个变量，然后查找包内的 `.venv\Scripts\python.exe` 和 PATH 中的 Python。日常双击启动建议使用默认配置。

## 使用

- **实时助手**。使用标准 HUD 和无边框窗口，选择匹配的画面比例，点击“启动实时助手”，再切回游戏。只有游戏位于前台时才采集。等待积累足够历史后查看提醒。识别失败、切出或历史不足期间可能没有预测。
- **录像回放**。点击“分析录像”，选择包含完整玩家 HUD 的恒定帧率 MP4、MKV、AVI 或 MOV。保留原始画面比例，避免黑边与裁切。已有 `playback.json` 可直接打开。游戏的 `.dem` 回放用于训练仓库，无法作为视频导入。
- **本地文件**。分析结果、日志、配置和本地提取的模板位于 `artifacts`。录像分析会生成预览帧。分享诊断或录像前请自行检查内容。升级时请另建目录，保留旧版的个人配置和分析结果。

此版本面向试用，主要针对 16:9 与 16:10 的常见分辨率，如 1920×1080、2560×1440、1920×1200 和 2560×1600。游戏更新、HUD 设置、遮挡和压缩会影响识别。游戏模板校验失败时，使用与当前游戏版本匹配的发布包。提醒可能漏报或误报，请独立判断并遵守游戏规则。

## 从源码构建

需要 .NET 10 SDK、Visual Studio C++ x64 构建工具和带 C++/WinRT 的 Windows SDK 10.0.26100.0 或更新版本。将**同版本** Windows 发布包的 `artifacts/model` 和 `artifacts/research` 复制到仓库对应位置。GitHub 自动生成的源码压缩包不含权重。

```powershell
.\build.ps1
.\dist\DeadlockHelper-win-x64\Setup.cmd
```

构建脚本检查 [模型清单](contracts/weights.json) 和 [视觉输入清单](contracts/vision-runtime.json)，编译捕获组件、桌面程序、视频分析器和资源读取器。可通过 `-Output` 指定一个尚不存在的目录。修改清单所列文件后，需要同步核验运行时代码中的哈希和模型兼容性。

| 路径 | 内容 |
| --- | --- |
| `src` | WPF 界面、窗口采集、实时会话、提醒和录像处理 |
| `runtime/src/dlassistant_runtime` | 观测序列、模型推理、校准与本地通信 |
| `research/vision` | 运行时使用的小地图识别模块 |
| `tools` | 本地游戏资源读取、视频 HUD 识别和坐标提取 |
| `data` | 英雄与物品名称、预警参数 |

第三方运行库的声明和许可文本见 [notices](notices/README.md)。本项目为独立开发的非官方工具。
