# WWYoloSuite

<div align="center">

**一站式 YOLO 检测 / 分割 / 旋转框桌面工作台**

截图采集 · 视频抽帧 · 多形状标注 / 自动标注 · Detect / Segment / OBB 训练 · 评估与错例分析 · ONNX 导出 · 实时验证

[![.NET](https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/WPF-Windows-0078D4?logo=windows&logoColor=white)](https://learn.microsoft.com/dotnet/desktop/wpf/)
[![WPF-UI](https://img.shields.io/badge/WPF--UI-4.3.0-8B5CF6)](https://github.com/lepoco/wpfui)
[![Python](https://img.shields.io/badge/Python-3.10%2B-3776AB?logo=python&logoColor=white)](https://www.python.org/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4?logo=windows&logoColor=white)](https://www.microsoft.com/windows)

</div>

WWYoloSuite 是一款面向 **Windows** 的 YOLO 视觉桌面套件，把「数据采集 → 视频抽帧 → 标注 / 自动标注 → 训练 → 评估与错例分析 → 导出 ONNX → 实时验证」串成一条完整工作流。界面基于 **WPF + WPF-UI 4.3** 与设计令牌构建，训练、抽帧、评估与推理由本机 **Python + Ultralytics** 驱动，无需额外部署服务。

> 本项目在**训练流程组织**与**标注 / 自动标注交互**上参考了 [yolo-trainer-](https://github.com/wjjijifujiji-sys/yolo-trainer-) 与 [X-AnyLabeling](https://github.com/CVHub520/X-AnyLabeling)，详见文末[参考项目与致谢](#参考项目与致谢)。

## 功能特性

- **截图采集**：整个屏幕 / 指定窗口 / 拖拽拾取进程，单张或定时连续截图，PNG/JPG、自动编号、全局快捷键 `Alt+E`（可在设置中修改），可采集后直接进入标注。
- **视频抽帧**：按帧率、按间隔、场景变化、运动检测四种模式，支持区间抽取、预览定位、JPG/PNG 质量设置，直接输出到数据集 `images` 目录；视频预览区放大、日志以右下角悬浮窗呈现、参数卡片紧凑布局。
- **多形状标注工作台**：LabelMe 风格画布，支持**矩形、多边形、四边形、圆形、旋转框（OBB）、魔棒连续选区、GrabCut 智能抠图**；多边形顶点增删拖拽、圆形半径手柄、旋转框角度手柄、整体包围盒缩放；撤销 / 重做、快捷键、文件列表与已标注计数，右侧标签与对象坐标面板，支持标签新增与导入。标注审核三态（合格 / 未验收 / 不合格）与文件列表三态徽标、过滤；另有填充不透明度、亮度 / 对比度、网格叠加、左下角调整浮层等显示调节。
- **自动标注**：加载 `detect/<模型名>/weights/best.onnx`（或 `.pt`）模型，常驻 Python 推理服务让模型驻留显存、后续推理秒回；可调置信度 / IoU、标签覆盖与标签过滤；支持 Detect / Segment / OBB 几何结果映射到画布并写盘；打开数据集目录时自动加载最新模型。
- **数据导入 / 导出 / 体检**：导入 **COCO / YOLO / LabelMe** 数据集；导出 **YOLO Detect / Segment / OBB、COCO、VOC、LabelMe**（VOC 等不支持多边形 / 旋转框的格式会自动转换并给出告警）；数据集体检检查空标注 / 缺失标注文件、未登记标签、越界框、未验收图片、缺失或重复图片、类别不平衡 / 零样本等问题，体检窗口可跳转定位到具体文件。
- **模型训练**：支持 **Detect / Segment / OBB** 三种任务，数据集比例切分、审核状态与空标注过滤、Python 环境与 CUDA 设备自动探测，Epochs / Batch / Image Size / Workers / 类别等参数配置，配置可保存 / 导入 JSON；实时日志与训练曲线（Box / Mask 双口径），停止训练会清理整个进程树。训练完成自动导出 `best.onnx` 并生成 X-AnyLabeling 风格推理 `yaml`（置信度 / IoU 可在训练配置中预设）。
- **训练评估与错例分析**：评估窗展示 mAP、逐类 P/R、Seg Mask 指标与历史最佳卡；错例 Tab 按 IoU 匹配采集漏检 / 误检，支持多边形 / 旋转框几何详情、错例详情窗渲染与跳转标注页高亮；错例置信度阈值（`error-conf`）与每类数量上限（`error-top-n`）可在评估窗直接调节。
- **实时验证**：图片 / 视频 / 窗口三种检测源，窗口绑定与拖拽拾取，模型下拉切换，置信度 / IoU / 帧率运行中热调整；视频画面右下角悬浮实时检测结果与日志；**Segment 模型叠加半透明 mask 与轮廓，OBB 模型叠加旋转框**。
- **帮助与快捷键**：顶部「帮助」下拉菜单提供分组快捷键说明、全局截图热键设置、关于与赞助入口；内置微信 / 支付宝赞助码。
- **工程细节**：全局异常兜底、后台统计扫描、缩略图 LRU 缓存、日志批量刷新、训练 / 评估进程树清理、配置持久化、深色日志控制台与统一的按钮 / 对话框反馈。

## 软件截图

### 截图采集

支持全屏 / 指定窗口 / 拖拽拾取，单张或定时连续采集，右侧实时缩略图列表。

![截图采集](docs/screenshots/01-capture.png)

### 视频抽帧

按帧率 / 间隔 / 场景变化 / 运动检测抽帧，带视频预览、区间进度与悬浮实时日志。

![视频抽帧](docs/screenshots/02-video-extract.png)

### 标注与自动标注

左侧文件列表、中央标注画布、右侧标签与对象面板；顶部工具条可一键运行自动标注，支持多边形 / 圆形 / 旋转框等多种形状。

![标注与自动标注](docs/screenshots/03-annotation.png)

### 实时验证

图片 / 视频 / 窗口检测源，参数热调整，视频右下角悬浮检测输出，支持 Seg mask 与 OBB 旋转框叠加。

![实时验证](docs/screenshots/04-verify.png)

> 注：以上截图为较早版本界面，视频抽帧布局、验证叠加、训练评估 / 错例分析与帮助菜单等页面已持续迭代，实际效果以最新程序为准。

## 环境要求

### 运行环境（使用已编译的 exe）

| 组件 | 要求 | 说明 |
| --- | --- | --- |
| 操作系统 | Windows 10 1809 及以上 / Windows 11（x64） | WPF 仅支持 Windows |
| .NET 运行时 | **.NET 11 Desktop Runtime** | 运行 `WWYoloSuite.exe` 所需 |
| Python | **3.10+**（推荐 3.10–3.12） | 训练、抽帧、评估、推理由 Python 执行 |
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
2. **标注数据**：在「标注」页打开数据集根目录，使用矩形 / 多边形 / 四边形 / 圆形 / 旋转框 / 魔棒 / 智能抠图等工具标注（LabelMe JSON 格式），可使用审核三态管理质量；也可导入 COCO / YOLO 数据集，或加载 `best.onnx` 运行自动标注后人工修正，最后导出为 YOLO Detect / Segment / OBB、COCO、VOC 或 LabelMe。
3. **训练模型**：进入「训练」页，在「数据」子页选择数据集、任务类型（Detect / Segment / OBB）与过滤条件（审核状态、空标注），设置划分比例；在「配置」子页填写 Project / Name / Env / Model / Data / Device 与 Epochs、Batch、Image Size、Workers、类别等参数，可保存为 JSON 配置；点击开始训练，实时查看日志与训练曲线。
4. **评估与错例分析**：训练完成后在「训练评估」窗查看 mAP、逐类 P/R、Seg Mask 指标与历史最佳；在「错例」Tab 查看按 IoU 匹配的漏检 / 误检详情，可调置信度阈值与数量上限，并可跳转标注页高亮对应样本。
5. **实时验证**：在「验证」页选择图片 / 视频 / 窗口检测源，绑定目标窗口并选择模型，调整置信度 / IoU / 帧率后开始检测；Segment 模型显示半透明 mask / 轮廓，OBB 模型显示旋转框，结果以悬浮形式实时呈现。

## 快捷键

标注页快捷键需先进入标注模式（按 `W`）；全局截图热键在任意界面可用。完整清单也可在应用内「帮助 → 快捷键」查看。

| 分组 | 按键 | 功能 |
| --- | --- | --- |
| 标注工具 | `V` | 选择 / 编辑（箭头工具） |
| 标注工具 | `R` | 矩形框 |
| 标注工具 | `P` | 多边形 |
| 标注工具 | `Q` | 四边形 |
| 标注工具 | `C` | 圆形 |
| 标注工具 | `O` | 旋转框（OBB） |
| 标注工具 | `M` | 魔棒选区 |
| 标注工具 | `G` | 智能抠图（GrabCut） |
| 标注工具 | `I` | 运行自动标注 |
| 标注工具 | `W` | 进入 / 退出标注模式 |
| 编辑与导航 | `Ctrl + Z` | 撤销 |
| 编辑与导航 | `Ctrl + Y` / `Ctrl + Shift + Z` | 重做 |
| 编辑与导航 | `Delete` | 删除选中形状 |
| 编辑与导航 | `空格` / `PageDown` | 下一张 |
| 编辑与导航 | `Backspace` / `PageUp` | 上一张 |
| 编辑与导航 | `←` / `→` | 上一张 / 下一张（未选中形状时） |
| 编辑与导航 | `↑` `↓` `←` `→` | 微调选中形状位置 |
| 编辑与导航 | `Esc` | 取消当前绘制 / 退出标注模式 |
| 绘制中 | `Enter` / `空格` | 闭合多边形 / 确认魔棒、抠图选区 |
| 绘制中 | `Esc` | 取消当前绘制 |
| 绘制中 | `Backspace` / `Delete` | 撤销上一个顶点 |
| 全局截图 | `Alt + E` | 全局截图热键（默认，可在「帮助 → 快捷键 → 修改全局截图热键」或截图采集设置中更改） |

## 目录结构

```text
WWYoloSuite/
├─ WWYoloSuite.sln
├─ global.json                     # 固定 .NET SDK 版本
├─ README.md
├─ LICENSE / NOTICE
├─ docs/screenshots/               # README 截图
├─ installer/                      # Inno Setup 安装包与绿色便携包构建脚本
└─ WWYoloSuite/
   ├─ App.xaml / App.xaml.cs       # 应用入口与全局资源
   ├─ WWYoloSuite.csproj           # net11.0-windows + WPF-UI 4.3.0
   ├─ Assets/                      # 应用图标 app.ico / app.png、微信 / 支付宝赞助码
   ├─ Themes/                      # 设计令牌 Tokens.xaml、控件样式 Controls.xaml
   ├─ Views/
   │  ├─ MainWindow/               # 主窗口 XAML 与各功能 partial（Annotation 各形状 /
   │  │                             #   AutoLabel / Training / Training.Eval / Verify /
   │  │                             #   VideoExtract / DatasetExport / DatasetHealth 等）
   │  └─ *.xaml                    # 训练评估、错例详情、数据导出 / 体检、热键设置、
   │                                #   标签管理、模型选择、进程拾取等子窗口
   ├─ Models/                      # 训练配置 / 评估结果 / 错例 / 标注形状 / 热键 / 文件树等
   ├─ Services/                    # Python 环境探测、进程管理、训练数据集构建 / 评估 /
   │                                #   报告、LabelMe IO、数据集体检、魔棒 / GrabCut、缩略图缓存等
   ├─ Controls/                    # LineChartControl、RangeSlider、值转换器
   └─ Infrastructure/             # AppSettings、NativeMethods 等基础设施
```

## 数据集与模型目录约定

- **标注数据**：图片与同名 `.json`（LabelMe 格式）放在同一目录，形状类型涵盖矩形、多边形、四边形、圆形、旋转框等。
- **训练数据集**：YOLO 风格 `images/` 与 `labels/`，训练前由数据集构建器按比例切分 train / val：
  - Detect：`class cx cy w h`（归一化）；
  - Segment：多边形顶点归一化坐标；
  - OBB：旋转框四个角点归一化坐标。
- **导入 / 导出**：支持 COCO、YOLO、LabelMe 导入；导出 YOLO Detect / Segment / OBB、COCO、VOC、LabelMe；VOC 等不支持多边形 / 旋转框的格式会做转换并在导出报告中告警。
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

- **训练输出**：`detect/<模型名>/` 下包含 `weights/best.pt`、`weights/best.onnx`、`<模型名>.yaml` 及训练日志 / 曲线 / 评估结果等。

## 支持项目

WWYoloSuite 开源免费。如果它帮到了你，欢迎自愿赞助，扫码即可：

| 微信支付 | 支付宝 |
| :---: | :---: |
| <img src="WWYoloSuite/Assets/wechatpay.png" alt="微信支付" width="220" /> | <img src="WWYoloSuite/Assets/alipay.jpg" alt="支付宝" width="220" /> |

> 赞助码图片随仓库分发，仅用于个人自愿支持；如不希望公开，可在发布前从 `Assets/` 与本小节移除。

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
