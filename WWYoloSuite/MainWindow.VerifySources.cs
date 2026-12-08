using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WWYoloSuite;

/// <summary>
/// 验证页的三种检测源：图片（一次性）/ 视频（逐帧实时）/ 窗口（屏幕捕捉）。
/// 三者共用同一个常驻 worker、模型下拉框、预览区与结果区。
/// </summary>
public partial class MainWindow
{
    /// <summary>切换检测源：停掉当前检测、复位预览与结果，并显示对应面板。</summary>
    private void VerifySource_Changed(object sender, RoutedEventArgs e)
    {
        // XAML 加载期 RadioButton.Checked 可能早于后面几个面板注入
        if (VerifyImageSourcePanel == null || VerifyVideoSourcePanel == null ||
            VerifyWindowSourcePanel == null || VerifyControlPanel == null) return;

        VerifySource previous = _verifySource;
        _verifySource = VerifySourceImageRadio.IsChecked == true ? VerifySource.Image
            : VerifySourceVideoRadio.IsChecked == true ? VerifySource.Video
            : VerifySource.Window;

        // 离开视频源时释放 worker 里的 VideoCapture，不把句柄留到下次
        if (previous == VerifySource.Video && _verifySource != VerifySource.Video)
        {
            _verifyVideoOpened = false;
            ResetVerifyVideoSeekUi();
            if (_verifyWorker != null) SendVerifyCommand("{\"cmd\":\"close_video\"}");
        }

        StopVerifyLoop();
        _verifyFramePending = false;
        _verifyWaitingImage = false;

        UpdateVerifySourceUi();

        VerifyPreviewImage.Source = null;
        VerifyPreviewHintTextBlock.Visibility = Visibility.Visible;
        VerifyResultListBox.ItemsSource = null;
        VerifyCountTextBlock.Text = "目标 0 个";
        VerifyElapsedTextBlock.Text = "耗时 0 ms";
        _verifyDetections.Clear();
        UpdateVerifyOverlay();
        UpdateVerifyButtons();
        SetVerifyStatus("就绪");
    }

    /// <summary>只刷新面板可见性与提示文案（构造末尾兜底调用）。</summary>
    private void UpdateVerifySourceUi()
    {
        if (VerifyImageSourcePanel == null || VerifyVideoSourcePanel == null ||
            VerifyWindowSourcePanel == null || VerifyControlPanel == null) return;

        VerifyImageSourcePanel.Visibility = _verifySource == VerifySource.Image ? Visibility.Visible : Visibility.Collapsed;
        VerifyVideoSourcePanel.Visibility = _verifySource == VerifySource.Video ? Visibility.Visible : Visibility.Collapsed;
        VerifyWindowSourcePanel.Visibility = _verifySource == VerifySource.Window ? Visibility.Visible : Visibility.Collapsed;
        VerifyControlPanel.Visibility = _verifySource == VerifySource.Image ? Visibility.Collapsed : Visibility.Visible;

        VerifyControlTitleTextBlock.Text = _verifySource == VerifySource.Video ? "视频实时检测" : "实时检测";
        VerifyMainWindowHintTextBlock.Text = _verifySource switch
        {
            VerifySource.Image => "图片 → 选择 ONNX 模型 → 检测图片",
            VerifySource.Video => "视频 → 选择 ONNX 模型 → 开始检测",
            _ => "窗口 → 选择 ONNX 模型 → 开始检测",
        };
        VerifyPreviewHintTextBlock.Text = _verifySource switch
        {
            VerifySource.Image => "选择图片后点击「检测图片」",
            VerifySource.Video => "选择视频后点击「开始检测」",
            _ => "绑定窗口后点击「开始检测」",
        };
    }

    /// <summary>复位视频时间轴（换视频或切走视频源时）。</summary>
    private void ResetVerifyVideoSeekUi()
    {
        if (VerifyVideoSeekSlider == null) return;
        VerifyVideoSeekSlider.IsEnabled = false;
        VerifyVideoSeekSlider.Maximum = 0;
        SetVerifyVideoPosition(0);
        VerifyVideoProgressTextBlock.Text = "00:00 / 00:00";
    }

    // ---------------- 图片 ----------------

    private void VerifySelectImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.webp|所有文件|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(dlg.FileName);
            bi.EndInit();
            bi.Freeze();

            _verifyImageFrame = bi;
            VerifyImagePathTextBlock.Text = dlg.FileName;
            VerifyRunImageButton.IsEnabled = true;
            VerifyPreviewImage.Source = bi;
            VerifyPreviewHintTextBlock.Visibility = Visibility.Collapsed;
            SetVerifyStatus("图片已选择");
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开图片：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void VerifyRunImage_Click(object sender, RoutedEventArgs e)
    {
        if (_verifyImageFrame == null || _verifyFramePending) return;
        _verifyModelPath = GetSelectedVerifyModel();
        if (string.IsNullOrWhiteSpace(_verifyModelPath) || !File.Exists(_verifyModelPath))
        {
            MessageBox.Show("请先选择模型（在「选择模型」下拉框里选一个 ONNX 模型）",
                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
        {
            SetVerifyStatus("未找到可用的 Python");
            return;
        }
        if (!EnsureVerifyWorker(pythonExe))
        {
            SetVerifyStatus("推理服务启动失败");
            return;
        }

        if (!_verifyModelLoaded)
        {
            string loadJson = JsonSerializer.Serialize(new
            {
                cmd = "load",
                model = _verifyModelPath,
                device = GetSelectedDeviceText(),
            });
            _verifyWaitingImage = true;
            if (!SendVerifyCommand(loadJson))
            {
                _verifyWaitingImage = false;
                SetVerifyStatus("加载命令发送失败");
                return;
            }
            SetVerifyStatus("正在加载模型，加载完成后自动检测图片…");
            AppendVerifyLog("图片检测：模型加载中");
            return;
        }

        SendImageForDetect();
    }

    /// <summary>把选中的图片编码后发给 worker 推理（模型已加载时调用）。</summary>
    private void SendImageForDetect()
    {
        if (_verifyImageFrame == null || _verifyWorker == null || !_verifyModelLoaded) return;

        string b64;
        try
        {
            b64 = EncodeVerifyFrame(_verifyImageFrame);
        }
        catch (Exception ex)
        {
            AppendVerifyLog("图片编码失败：" + ex.Message);
            SetVerifyStatus("图片编码失败");
            return;
        }

        _verifyFramePending = true;
        _verifyLastRaw = _verifyImageFrame;
        SendVerifyCommand(JsonSerializer.Serialize(new
        {
            cmd = "detect",
            frame = b64,
            conf = VerifyConfidenceSlider.Value,
            iou = VerifyIouSlider.Value,
        }));
        SetVerifyStatus("正在检测图片…");
    }

    // ---------------- 视频 ----------------

    private async void VerifySelectVideo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择视频",
            Filter = "视频文件|*.mp4;*.avi;*.mkv;*.mov;*.flv;*.wmv|所有文件|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        StopVerifyLoop();
        _verifyVideoPath = dlg.FileName;
        _verifyVideoOpened = false;
        _verifyVideoIndex = 0;
        VerifyVideoPathTextBlock.Text = dlg.FileName;
        ResetVerifyVideoSeekUi();
        VerifyVideoProgressTextBlock.Text = "正在打开…";

        string pythonExe = await EnsurePythonAsync();
        if (string.IsNullOrWhiteSpace(pythonExe) || !File.Exists(pythonExe))
        {
            SetVerifyStatus("未找到可用的 Python");
            return;
        }
        if (!EnsureVerifyWorker(pythonExe))
        {
            SetVerifyStatus("推理服务启动失败");
            return;
        }

        if (!SendVerifyCommand(JsonSerializer.Serialize(new { cmd = "open_video", path = _verifyVideoPath })))
        {
            SetVerifyStatus("打开视频命令发送失败");
            return;
        }
        SetVerifyStatus("视频已选择，点击「开始检测」");
    }
}
