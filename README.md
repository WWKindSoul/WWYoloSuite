# WWYoloSuite

<div align="center">

**一站式 YOLO 目标检测桌面工作台**

截图采集 · 视频抽帧 · 标注 / 自动标注 · 模型训练 · ONNX 导出 · 实时验证

[![.NET](https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/WPF-Windows-0078D4?logo=windows&logoColor=white)](https://learn.microsoft.com/dotnet/desktop/wpf/)
[![WPF-UI](https://img.shields.io/badge/WPF--UI-4.3.0-8B5CF6)](https://github.com/lepoco/wpfui)
[![Python](https://img.shields.io/badge/Python-3.10%2B-3776AB?logo=python&logoColor=white)](https://www.python.org/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4?logo=windows&logoColor=white)](https://www.microsoft.com/windows)

</div>

WWYoloSuite 是一款面向 **Windows** 的 YOLO 目标检测桌面套件，把「数据采集 → 视频抽帧 → 标注 / 自动标注 → 训练 → 导出 ONNX → 实时验证」串成一条完整工作流。界面基于 **WPF + WPF-UI 4.3** 与设计令牌构建，训练、抽帧与推理由本机 **Python + Ultralytics** 驱动，无需额外部署服务。

> 本项目在**训练流程组织**与**标注 / 自动标注交互**上参考了 [yolo-trainer-](https://github.com/wjjijifujiji-sys/yolo-trainer-) 与 [X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling)，详见文末[参考项目与致谢](#参考项目与致谢)。

## 功能特性

- **截图采集**：整个屏幕 / 指定窗口 / 拖拽拾取进程，单张或定时连续截图，PNG/JPG、自动编号、快捷键 `Alt+E`，可采集后直接进入标注。
- **视频抽帧**：按帧率、按间隔、场景变化、运动检测四种模式，支持区间抽取、预览定位、JPG/PNG 质量设置，直接输出到数据集 `images` 目录。
- **标注工作台**：LabelMe 风格画框 / 选中 / 删除 / 撤销重做 / 快捷键，文件列表与已标注计数，右侧标签与对象坐标面板，支持标签新增与导入数据集。
- **自动标注**：加载 `detect/<模型名>/weights/best.onnx`（或 `.pt`）模型，常驻 Python 推理服务让模型驻留显存、后续推理秒回；可调置信度 / IoU、标签覆盖与标签过滤；打开数据集目录时自动加载最新模型。
- **模型训练**：数据集比例切分、Python 环境与 CUDA 设备自动探测，Epochs / Batch / Image Size / Workers / 类别等参数配置，配置可保存 / 导入 JSON；实时日志与进度，停止训练会清理整个进程树。训练完成自动导出 `best.onnx` 并生成 X-AnyLabeling 风格推理 `yaml`（置信度 / IoU 可在训练配置中预设）。
- **实时验证**：图片 / 视频 / 窗口三种检测源，窗口绑定与拖拽拾取，模型下拉切换，置信度 / IoU / 帧率运行中热调整；视频画面右下角悬浮实时检测结果，底部常驻日志控制台，参数调整即时联动日志。
- **工程细节**：全局异常兜底、后台统计扫描、缩略图 LRU 缓存、日志批量刷新、训练进程树清理、配置持久化、深色日志控制台与统一的按钮 / 对话框反馈。

## 软件截图

### 截图采集

支持全屏 / 指定窗口 / 拖拽拾取，单张或定时连续采集，右侧实时缩略图列表。

![截图采集](docs/screenshots/01-capture.png)

### 视频抽帧

按帧率 / 间隔 / 场景变化 / 运动检测抽帧，带视频预览、区间进度与实时日志。

![视频抽帧](docs/screenshots/02-video-extract.png)

### 标注与自动标注

左侧文件列表、中央标注画布、右侧标签与对象面板；顶部工具条可一键运行自动标注。

![标注与自动标注](docs/screenshots/03-annotation.png)

### 实时验证

图片 / 视频 / 窗口检测源，参数热调整，视频右下角悬浮检测输出，日志常驻底部。

![实时验证](docs/screenshots/04-verify.png)

## 环境要求

### 运行环境（使用已编译的 exe）

| 组件 | 要求 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows 10 1809 及以上 / Windows 11（x64） | WPF 仅支持 Windows |
| .NET 运行时 | **.NET 11 Desktop Runtime** | 运行 `WWYoloSuite.exe` 所需 |
| Python | **3.10+**（推荐 3.10–3.12） | 训练、抽帧、推理由 Python 执行 |
| Python 依赖 | `ultralytics`、`torch`、`opencv-python`、`onnxruntime` | 见下方安装命令 |
| GPU（可选） | NVIDIA 显卡 + 匹配的 CUDA / cuDNN | 训练与推理加速；无 GPU 可使用 CPU（较慢） |

### 开发环境（从源码构建）

- **.NET SDK 11.0.100**（`global.json` 已固定版本，`rollForward: latestFeature`）
- Windows 10/11 + Visual Studio 2022（17.14+）或 VS Code + C# Dev Kit
- NuGet 依赖 **WPF-UI 4.3.0**（构建时自动还原）

### Python 依赖安装

应用启动时会自动探测 Python 解释器（优先级：`WWYOLO_PYTHON` / `PYTHON_EXECUTABLE` / `PYTHON` 环境变量 → `CONDA_PREFIX` / `VIRTUAL_ENV` → `PATH` → 常见安装目录），并优先选择同时装有 `ultralytics` 与 `torch` 的解释器；也可在训练配置页的 **Env** 栏手动浏览选择。

> 应用设置了 `YOLO_AUTOINSTALL=false`，**不会在运行时自动 pip 安装依赖**，请提前在所选 Python 环境中安装。

```powershell
# 通用 CPU 版（ultralytics 会连带安装 torch、numpy、matplotlib、opencv-python 等）
python -m pip install -U ultralytics opencv-python onnxruntime
```

如有 NVIDIA GPU，建议先按 [PyTorch 官网](https://pytorch.org/get-started/locally/) 安装对应 CUDA 版 `torch`，再安装 GPU 版 ONNX Runtime（版本需与 CUDA 匹配，应用内提示参考 `<1.27`）：

```powershell
# GPU 推理加速（二选一，按本机 CUDA 版本选择）
python -m pip install "onnxruntime-gpu[cuda]<1.27"
```

> 视频抽帧依赖 `opencv-python`（`cv2`）；若 `ultralytics` 已附带则无需重复安装。训练导出 ONNX 时 Ultralytics 会按需使用 `onnx` 相关包。

## 快速开始

### 1. 构建

在仓库根目录（含 `WWYoloSuite.sln` 与 `WWYoloSuite/` 项目目录）执行：

```powershell
dotnet build WWYoloSuite/WWYoloSuite.csproj -c Release
```

### 2. 运行

```powershell
dotnet run --project WWYoloSuite/WWYoloSuite.csproj -c Release
```

或直接运行构建产物：

```text
WWYoloSuite/bin/Release/net11.0-windows/WWYoloSuite.exe
```

### 3. 典型工作流

1. **采集数据**：在「截图采集」页选择保存目录与采集来源，截图后可直接进入标注；或在「视频抽帧」页选择视频，按帧率 / 场景 / 运动模式抽取帧到数据集 `images` 目录。
2. **标注数据**：在「标注」页打开数据集根目录，使用画框工具标注（LabelMe JSON 格式）；也可加载 `detect/<模型名>/weights/best.onnx` 运行自动标注，再人工修正。
3. **训练模型**：进入「训练」页，在「数据」子页选择数据集并设置划分比例，在「配置」子页填写 Project / Name / Env / Model / Data / Device 与 Epochs、Batch、Image Size、Workers、类别等参数，可保存为 JSON 配置；点击开始训练，实时查看日志与进度。
4. **导出与推理配置**：训练完成后自动导出 `weights/best.onnx`，并在 `detect/<模型名>/` 下生成 X-AnyLabeling 风格的 `<模型名>.yaml`（置信度 / IoU 取训练配置中的推理阈值）。
5. **实时验证**：在「验证」页选择图片 / 视频 / 窗口检测源，绑定目标窗口并选择模型，调整置信度 / IoU / 帧率后开始检测，结果以悬浮框与日志形式实时呈现。

## 目录结构

```text
WWYoloSuite/
├─ WWYoloSuite.sln
├─ global.json                     # 固定 .NET SDK 版本
├─ README.md
├─ docs/
│  └─ screenshots/                 # README 截图
└─ WWYoloSuite/
   ├─ App.xaml / App.xaml.cs       # 应用入口与全局资源
   ├─ WWYoloSuite.csproj            # net11.0-windows + WPF-UI 4.3.0
   ├─ Themes/                      # 设计令牌 Tokens.xaml、控件样式 Controls.xaml
   ├─ Assets/                       # 应用图标 app.ico / app.png
   ├─ Views/
   │  ├─ MainWindow/               # 主窗口 XAML 与各功能 partial（Annotation / AutoLabel /
   │  │                             #   Training / Verify / VideoExtract / TrainingConfig 等）
   │  └─ *.xaml                    # 标签管理、类别选择、模型选择、快捷键等子窗口
   ├─ Models/                      # 训练配置、模型目录、标注形状、GPU 设备、文件树等数据模型
   ├─ Services/                     # Python 环境探测、进程管理、标签 IO、缩略图缓存、
   │                                #   训练数据集构建、反馈服务等
   ├─ Controls/                    # 自定义控件（RangeSlider、值转换器）
   └─ Infrastructure/             # AppSettings、NativeMethods 等基础设施
```

## 数据集与模型目录约定

- **标注数据**：图片与同名 `.json`（LabelMe 格式）放在同一目录。
- **训练数据集**：YOLO 风格 `images/` 与 `labels/`，训练前由数据集构建器按比例切分 train / val。
- **推理模型目录**（X-AnyLabeling 风格，自动标注 / 验证页扫描）：

```text
detect/
└─ <模型名>/
   ├─ weights/
   │  ├─ best.pt
   │  └─ best.onnx
   └─ <模型名>.yaml                # model_path / display_name / conf_threshold /
                                  # iou_threshold / max_det / provider / type / classes
```

- **训练输出**：`detect/<模型名>/` 下包含 `weights/best.pt`、`weights/best.onnx`、`<模型名>.yaml` 及训练日志 / 曲线等。

## 参考项目与致谢

本项目在训练流程与标注 / 自动标注设计上参考了以下开源项目，特此致谢：

- [yolo-trainer-](https://github.com/wjjijifujiji-sys/yolo-trainer-) —— YOLO 训练流程与 worker 组织参考。
- [X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling) —— 标注交互、自动标注常驻模型与推理配置（yaml）参考。

同时感谢底层开源生态：[Ultralytics YOLO](https://github.com/ultralytics/ultralytics)、[WPF-UI](https://github.com/lepoco/wpfui)、[.NET / WPF](https://dotnet.microsoft.com/)。

## 许可证与第三方依赖

本项目（WWYoloSuite）的 C# / WPF 源代码采用 [Apache License 2.0](LICENSE) 发布，版权所有 © 2026 WWKindSoul。完整第三方许可清单与 AGPL 边界说明见 [NOTICE](NOTICE)。

**本项目自身依赖（随安装包 / 绿色包分发）**

| 组件 | 许可证 | 说明 |
| --- | --- | --- |
| [WPF-UI](https://github.com/lepoco/wpfui) 4.3.0 | MIT | WPF 界面控件库 |
| .NET / WPF 运行时 | MIT | 自包含发布时随包附带 |

**外部 Python 依赖（不随本项目分发，由使用者自行 `pip install`）**

| 组件 | 许可证 | 说明 |
| --- | --- | --- |
| [Ultralytics YOLO](https://github.com/ultralytics/ultralytics) | **AGPL-3.0** | 训练 / 自动标注 / 推理核心，以独立子进程调用 |
| [OpenCV](https://github.com/opencv/opencv) | Apache-2.0 | 视频抽帧 / 图像处理 |
| [PyTorch](https://github.com/pytorch/pytorch) | BSD-3-Clause | 深度学习后端 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | MIT | ONNX 模型推理 |

> **Ultralytics（AGPL-3.0）边界**：本项目不包含、不复制、不重新分发 Ultralytics，而是通过独立的 `python.exe` 子进程、以标准输入 / 输出（JSON 与事件协议）调用使用者自行安装的版本；当前官方安装包与绿色包均**不内置 Python / Ultralytics**。若未来将 Python + Ultralytics 与本应用一起打包分发，或修改 Ultralytics 后通过网络提供服务，需分别遵守 AGPL-3.0 的源码开放义务与第 13 条网络服务条款；YOLO 权重 / ONNX 模型 / 数据集的许可可能与代码不同，使用前请自行确认。详见 [NOTICE](NOTICE)。

本项目仅参考 [yolo-trainer-](https://github.com/wjjijifujiji-sys/yolo-trainer-) 与 [X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling) 的设计与流程，未复制其源代码；二者许可证以各自仓库为准。

## 反馈与交流

如在使用中遇到问题，或有功能建议、数据集 / 模型兼容反馈，欢迎邮件联系：

- **反馈邮箱**：[nnmmll5237@163.com](mailto:nnmmll5237@163.com)

## 免责声明

本项目仅供学习与交流使用，按“现状”提供，不附带任何明示或暗示的担保（详见 [LICENSE](LICENSE) 第 7、8 条）。训练、推理所依赖的 Ultralytics、X-AnyLabeling 等第三方组件版权归原作者所有；请遵守所用数据集、预训练模型及相关软件的许可协议，由此产生的一切后果由使用者自行承担。第三方依赖清单与 AGPL 边界见 [NOTICE](NOTICE)。
