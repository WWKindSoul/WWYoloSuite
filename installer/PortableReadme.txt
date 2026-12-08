WWYoloSuite 绿色免安装版 v1.1.0（win-x64）
==========================================

【快速开始】
1. 把本文件夹解压到任意目录（建议非系统保护目录，例如 D:\Apps\WWYoloSuite）。
2. 双击其中的 WWYoloSuite.exe 即可运行。
3. 本包已内置 .NET 运行时，目标电脑无需额外安装 .NET；请勿直接在压缩包内运行，请先解压。

【Python 依赖（训练 / 视频抽帧 / 自动标注 / 实时验证需要）】
本绿色包仅包含 WPF 桌面程序，不包含 Python。使用上述功能前，请自行安装 Python 3.10+，
并在命令行执行（GPU 加速可选 onnxruntime-gpu）：

    pip install ultralytics torch opencv-python onnxruntime

程序会自动探测 Python 解释器；若未加入 PATH，可设置环境变量 WWYOLO_PYTHON 指向 python.exe。
仅使用截图采集、标注等界面功能时可不安装 Python。

【推荐工作流】
截图采集 / 视频抽帧 → 标注（可自动标注）→ 训练 → 验证（实时检测）。
数据集、模型权重与标注文件的目录约定详见项目 README.md。

【卸载】
绿色版不写系统注册表：直接删除解压目录即可；若在程序目录外生成过配置或日志，可一并删除。

【反馈与源码】
反馈邮箱：nnmmll5237@163.com
参考项目：
  https://github.com/wjjijifujiji-sys/yolo-trainer-
  https://github.com/CVHub520/X-AnyLabeling

版权所有 © 2026 WWYoloSuite
