using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Data;
using System.Windows.Threading;

namespace WWYoloSuite;

/// <summary>
/// 界面外壳相关逻辑：顶部导航胶囊、标题栏按页切换、底部状态栏、
/// 文件列表搜索 / 筛选、标注撤销重做、上下张切换、采集选项。
/// </summary>
public partial class MainWindow
{
    /// <summary>底部缩略图条的数据源（最近采集的图片）。</summary>
    public ObservableCollection<CaptureThumbItem> RecentCaptures { get; } = new();

    private FeedbackService? _feedback;

    /// <summary>统一操作反馈服务（Snackbar / ContentDialog）；懒加载，依赖 XAML 中的宿主控件。</summary>
    internal FeedbackService Feedback =>
        _feedback ??= new FeedbackService(this, SnackbarPresenter, ContentDialogHost);

    /// <summary>文件列表当前是否按「全部」显示。</summary>
    private const string FilterAll = "全部";
    private const string FilterUnlabeled = "未标注";
    private const string FilterLabeled = "已标注";

    private const string ReviewFilterAll = "全部审核";
    private const string ReviewFilterPending = "未验收";
    private const string ReviewFilterApproved = "合格";
    private const string ReviewFilterFailed = "不合格";

    /// <summary>搜索框与筛选条件（文件列表过滤）。</summary>
    private string _fileSearchText = "";
    private string _fileFilterMode = FilterAll;
    private string _reviewFilterMode = ReviewFilterAll;

    /// <summary>标注撤销 / 重做栈。</summary>
    private readonly Stack<List<ShapeSnapshot>> _undoStack = new();
    private readonly Stack<List<ShapeSnapshot>> _redoStack = new();

    /// <summary>标注页是否处于「全屏预览」模式（隐藏左右面板）。</summary>
    private bool _annotationFullScreen;

    /// <summary>采集页预览缩放比例。</summary>
    private double _capturePreviewScale = 1.0;

    /// <summary>上一次自动保存完成的时间（状态栏显示）。</summary>
    private string _lastAutoSaveText = "—";

    /// <summary>界面是否已完成初始化（避免 XAML 加载阶段的联动触发空引用）。</summary>
    private bool _uiReady;

    // ============================================================
    // 导航胶囊
    // ============================================================

    /// <summary>标题栏导航胶囊点击：切换主页面。</summary>
    private void NavRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (_suppressNavPillSync) return;
        if (sender is not RadioButton radio) return;
        if (radio.Tag is not string tagText) return;
        if (!int.TryParse(tagText, out int index)) return;

        if (MainTabControl.SelectedIndex != index)
            MainTabControl.SelectedIndex = index;

        UpdatePageChrome();
    }

    private const string ProjectUrl = "https://github.com/WWKindSoul/WWYoloSuite";

    /// <summary>顶部「帮助」下拉菜单：快捷键说明。</summary>
    private void HelpDoc_Click(object sender, RoutedEventArgs e)
    {
        HelpMenuPopup.IsOpen = false;
        OpenHelpDocWindow();
    }

    /// <summary>顶部「帮助」下拉菜单：赞助（占位，赞助方式待配置）。</summary>
    private void HelpSponsor_Click(object sender, RoutedEventArgs e)
    {
        HelpMenuPopup.IsOpen = false;
        ShowSponsorWindow();
    }

    /// <summary>顶部「帮助」下拉菜单：关于。</summary>
    private void HelpAbout_Click(object sender, RoutedEventArgs e)
    {
        HelpMenuPopup.IsOpen = false;
        ShowAboutWindow();
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 无默认浏览器或链接无效时静默，不影响主流程
        }
    }

    /// <summary>文档窗口：分组展示软件内真实快捷键，并提供全局截图热键设置入口。</summary>
    private void OpenHelpDocWindow()
    {
        var win = new Window
        {
            Title = "快捷键与使用说明",
            Width = 580,
            Height = 640,
            MinWidth = 500,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.CanResize,
            Background = Brushes.White,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
        };

        var root = new DockPanel { Margin = new Thickness(18, 16, 18, 14) };

        // 顶部标题
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(new TextBlock
        {
            Text = "快捷键与使用说明",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)),
        });
        header.Children.Add(new TextBlock
        {
            Text = "标注页快捷键需先进入标注模式（W）；全局截图热键在任意界面可用。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x79)),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // 底部操作栏
        var footer = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEE, 0xF0, 0xF3)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 0),
            Margin = new Thickness(0, 10, 0, 0),
        };
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hotkeyText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x79)),
            Text = $"全局截图热键：{_hotkey.Display}",
        };
        Grid.SetColumn(hotkeyText, 0);
        footerGrid.Children.Add(hotkeyText);
        var changeHotkeyBtn = new Button
        {
            Content = "修改全局截图热键…",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        changeHotkeyBtn.Click += (_, _) =>
        {
            win.Close();
            SettingsButton_Click(this, new RoutedEventArgs());
        };
        Grid.SetColumn(changeHotkeyBtn, 1);
        footerGrid.Children.Add(changeHotkeyBtn);
        footer.Child = footerGrid;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // 中间滚动清单
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var list = new StackPanel();

        void AddGroup(string title, (string Key, string Desc)[] rows)
        {
            list.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x5F, 0xA9)),
                Margin = new Thickness(0, 12, 0, 6),
            });
            foreach (var (key, desc) in rows)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(172) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var keyBadge = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF4, 0xF7)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = key,
                        FontSize = 12,
                        FontFamily = new FontFamily("Consolas"),
                        Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)),
                    },
                };
                Grid.SetColumn(keyBadge, 0);
                row.Children.Add(keyBadge);

                var descText = new TextBlock
                {
                    Text = desc,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(10, 0, 0, 0),
                };
                Grid.SetColumn(descText, 1);
                row.Children.Add(descText);

                list.Children.Add(row);
            }
        }

        AddGroup("标注工具（进入标注模式 W 后可用）", new[]
        {
            ("V", "选择 / 编辑（箭头工具）"),
            ("R", "矩形框"),
            ("P", "多边形"),
            ("Q", "四边形"),
            ("C", "圆形"),
            ("O", "旋转框"),
            ("M", "魔棒选区"),
            ("G", "智能抠图（GrabCut）"),
            ("I", "运行自动标注"),
            ("W", "进入 / 退出标注模式"),
        });

        AddGroup("编辑与导航", new[]
        {
            ("Ctrl + Z", "撤销"),
            ("Ctrl + Y / Ctrl + Shift + Z", "重做"),
            ("Delete", "删除选中形状"),
            ("空格 / PageDown", "下一张"),
            ("Backspace / PageUp", "上一张"),
            ("← / →", "上一张 / 下一张（未选中形状时）"),
            ("↑ ↓ ← →", "微调选中形状位置"),
            ("Esc", "取消当前绘制 / 退出标注模式"),
        });

        AddGroup("多边形 / 魔棒 / 抠图绘制中", new[]
        {
            ("Enter / 空格", "闭合多边形 / 确认选区"),
            ("Esc", "取消当前绘制"),
            ("Backspace / Delete", "撤销上一个顶点"),
        });

        AddGroup("全局截图", new[]
        {
            (_hotkey.Display, "全局截图热键（默认 Alt + E，可在底部修改；窗口未聚焦也可触发）"),
        });

        scroll.Content = list;
        root.Children.Add(scroll);

        win.Content = root;
        win.Show();
    }

    /// <summary>赞助窗：并排展示微信 / 支付宝收款码（打包为资源），点击图片可放大。</summary>
    private void ShowSponsorWindow()
    {
        var win = new Window
        {
            Title = "赞助 WWYoloSuite",
            Width = 780,
            Height = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
        };

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 18) };

        // 顶部标题
        var header = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M12 21.35l-1.45-1.32C5.4 15.36 2 12.28 2 8.5 2 5.42 4.42 3 7.5 3c1.74 0 3.41.81 4.5 2.09C13.09 3.81 14.76 3 16.5 3 19.58 3 22 5.42 22 8.5c0 3.78-3.4 6.86-8.55 11.54L12 21.35z"),
            Width = 24,
            Height = 24,
            Fill = new SolidColorBrush(Color.FromRgb(0x1E, 0x88, 0xE5)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = "支持 WWYoloSuite",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = "本软件开源免费。如果它帮到了你，欢迎扫码赞助，感谢支持！点击图片可放大。",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x79)),
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // 底部按钮
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var repoBtn = new Button
        {
            Content = "访问项目仓库（GitHub）",
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        repoBtn.Click += (_, _) => OpenExternalUrl(ProjectUrl);
        Grid.SetColumn(repoBtn, 0);
        footer.Children.Add(repoBtn);
        var closeBtn = new Button
        {
            Content = "关闭",
            Padding = new Thickness(26, 6, 26, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        closeBtn.Click += (_, _) => win.Close();
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // 中间两张收款码
        var codes = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        codes.Children.Add(BuildQrCard(win, "pack://application:,,,/Assets/wechatpay.png", "微信支付"));
        codes.Children.Add(BuildQrCard(win, "pack://application:,,,/Assets/alipay.jpg", "支付宝"));
        root.Children.Add(codes);

        win.Content = root;
        win.ShowDialog();
    }

    /// <summary>构建一张收款码卡片（海报图 + 平台标签），点击图片放大预览。</summary>
    private Border BuildQrCard(Window owner, string packUri, string label)
    {
        var img = new Image
        {
            Source = new BitmapImage(new Uri(packUri, UriKind.Absolute)),
            Height = 408,
            Stretch = Stretch.Uniform,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        img.MouseLeftButtonUp += (_, _) => ShowImagePreview(owner, packUri, label);

        var tag = new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        };

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE3, 0xE6, 0xEB)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Margin = new Thickness(8, 0, 8, 0),
            Child = new StackPanel { Children = { img, tag } },
        };
    }

    /// <summary>收款码大图预览（点击任意处关闭）。</summary>
    private void ShowImagePreview(Window owner, string packUri, string title)
    {
        var preview = new Window
        {
            Title = title,
            Width = 520,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = new SolidColorBrush(Color.FromRgb(0x20, 0x23, 0x28)),
            ResizeMode = ResizeMode.CanResize,
        };
        var img = new Image
        {
            Source = new BitmapImage(new Uri(packUri, UriKind.Absolute)),
            Stretch = Stretch.Uniform,
            Margin = new Thickness(12),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        preview.Content = img;
        preview.MouseLeftButtonUp += (_, _) => preview.Close();
        preview.ShowDialog();
    }

    /// <summary>关于窗：应用名、版本、技术栈与仓库链接。</summary>
    private void ShowAboutWindow()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = version == null
            ? "1.1.0"
            : (version.Build > 0 ? $"{version.Major}.{version.Minor}.{version.Build}" : $"{version.Major}.{version.Minor}");

        var win = new Window
        {
            Title = "关于 WWYoloSuite",
            Width = 440,
            Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
        };

        var panel = new StackPanel { Margin = new Thickness(26, 24, 26, 22) };

        var topRow = new StackPanel { Orientation = Orientation.Horizontal };
        var aboutIcon = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/Assets/app.png", UriKind.Absolute)),
            Width = 44,
            Height = 44,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(aboutIcon, BitmapScalingMode.HighQuality);
        topRow.Children.Add(aboutIcon);
        var titleCol = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titleCol.Children.Add(new TextBlock
        {
            Text = "WWYoloSuite",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)),
        });
        titleCol.Children.Add(new TextBlock
        {
            Text = $"版本 {versionText}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x79)),
            Margin = new Thickness(0, 3, 0, 0),
        });
        topRow.Children.Add(titleCol);
        panel.Children.Add(topRow);

        panel.Children.Add(new TextBlock
        {
            Text = "标注 · 训练 · 验证一体化桌面工具",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47)),
            Margin = new Thickness(0, 16, 0, 4),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "WPF / .NET 11 / WPF-UI / Ultralytics，支持 Detect、Segment、OBB 与多边形 / 圆形 / 旋转框标注。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x79)),
        });

        var repoBtn = new Button
        {
            Content = ProjectUrl,
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x5F, 0xA9)),
            Cursor = System.Windows.Input.Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        repoBtn.Click += (_, _) => OpenExternalUrl(ProjectUrl);
        panel.Children.Add(repoBtn);

        var closeBtn = new Button
        {
            Content = "确定",
            Margin = new Thickness(0, 20, 0, 0),
            Padding = new Thickness(26, 6, 26, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        closeBtn.Click += (_, _) => win.Close();
        panel.Children.Add(closeBtn);

        win.Content = panel;
        win.ShowDialog();
    }

    private bool _suppressNavPillSync;

    /// <summary>把导航胶囊与主页面保持同步（页面被代码切换时调用）。</summary>
    private void SyncNavPills()
    {
        if (MainTabControl == null) return;
        int index = MainTabControl.SelectedIndex;
        // 顺序必须和 MainTabControl 的 TabItem 顺序一致
        RadioButton?[] pills = { NavCaptureRadio, NavVideoRadio, NavAnnotationRadio, NavTrainingRadio, NavVerifyRadio };

        _suppressNavPillSync = true;
        try
        {
            for (int i = 0; i < pills.Length; i++)
            {
                RadioButton? pill = pills[i];
                if (pill == null) continue;
                bool want = i == index;
                if (pill.IsChecked != want)
                    pill.IsChecked = want;
            }
        }
        finally
        {
            _suppressNavPillSync = false;
        }
    }

    /// <summary>目录输入框内容变化：同步标题栏与状态栏里的路径显示。</summary>
    private void DirectoryTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateDirectoryTexts();
    }

    /// <summary>当前标签下拉框切换：刷新画布胶囊与状态栏。</summary>
    private void CurrentLabelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateCurrentLabelCaption();
    }

    // ============================================================
    // 标题栏 / 状态栏按页切换
    // ============================================================

    /// <summary>按当前页签切换标题栏操作区与底部状态栏字段。</summary>
    private void UpdatePageChrome()
    {
        // XAML 加载过程中控件可能尚未创建，此时直接跳过
        if (CaptureTitleActions == null || MainTabControl == null ||
            AnnotationTitleActions == null || GenericTitleActions == null ||
            CaptureStatusItems == null || AnnotationStatusItems == null ||
            StatusOpenDirectoryButton == null) return;

        int index = MainTabControl.SelectedIndex;

        bool capture = index == 0;
        bool annotation = index == 1;

        CaptureTitleActions.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        AnnotationTitleActions.Visibility = annotation ? Visibility.Visible : Visibility.Collapsed;
        GenericTitleActions.Visibility = (!capture && !annotation) ? Visibility.Visible : Visibility.Collapsed;

        CaptureStatusItems.Visibility = capture ? Visibility.Visible : Visibility.Collapsed;
        AnnotationStatusItems.Visibility = annotation ? Visibility.Visible : Visibility.Collapsed;

        StatusOpenDirectoryButton.Visibility = capture ? Visibility.Collapsed : Visibility.Visible;

        UpdateDirectoryTexts();
        UpdateCaptureSummary();
    }

    /// <summary>刷新所有展示当前目录路径的文本。</summary>
    private void UpdateDirectoryTexts()
    {
        string dir = DirectoryTextBox.Text.Trim();
        string display = dir.Length == 0 ? "未选择目录" : dir;

        CaptureSaveDirTextBlock.Text = display;
        CaptureSaveDirTextBlock.ToolTip = display;
    }

    /// <summary>刷新底部状态栏里的采集信息。</summary>
    private void UpdateCaptureSummary()
    {
        if (CaptureStatusItems == null) return;

        string source = CaptureSourceWindowRadio?.IsChecked == true
            ? (TargetWindowTextBlock?.Text ?? "指定窗口")
            : "整个屏幕";
        StatusCaptureSourceTextBlock.Text = source;

        int seconds = int.TryParse(IntervalTextBox?.Text.Trim(), out int s) ? s : 0;
        StatusCaptureIntervalTextBlock.Text = seconds > 0 ? $"{seconds}s" : "—";
        StatusCaptureModeTextBlock.Text = IntervalModeRadio?.IsChecked == true ? "定时连续" : "单张";
        StatusCaptureSavedTextBlock.Text = $"{_fileRows.Count} 张";
        StatusCaptureResolutionTextBlock.Text = CaptureResolutionTextBlock?.Text ?? "—";

        // 采集设置摘要面板已移除，不再更新 CaptureSummary* 字段
    }

    // ============================================================
    // 文件列表：搜索与筛选
    // ============================================================

    /// <summary>搜索框内容变化：立即刷新列表过滤。</summary>
    private void FileSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _fileSearchText = FileSearchTextBox?.Text.Trim() ?? "";
        RefreshFileFilter();
    }

    /// <summary>筛选下拉切换：全部 / 未标注 / 已标注。</summary>
    private void FileFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FileFilterComboBox?.SelectedItem is ComboBoxItem item && item.Content is string text)
            _fileFilterMode = text;
        else
            _fileFilterMode = FilterAll;

        RefreshFileFilter();
    }

    /// <summary>审核状态筛选下拉切换：全部审核 / 待复核 / 已通过。</summary>
    private void ReviewFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReviewFilterComboBox?.SelectedItem is ComboBoxItem item && item.Content is string text)
            _reviewFilterMode = text;
        else
            _reviewFilterMode = ReviewFilterAll;

        RefreshFileFilter();
    }

    /// <summary>重新应用搜索 + 筛选条件。</summary>
    private void RefreshFileFilter()
    {
        if (_fileRows == null) return;

        var view = CollectionViewSource.GetDefaultView(_fileRows);
        view.Filter = row =>
        {
            if (row is not FileTreeRow file) return false;

            if (_fileSearchText.Length > 0 &&
                !file.Name.Contains(_fileSearchText, StringComparison.OrdinalIgnoreCase))
                return false;

            // 审核状态维度（与有无标注解耦）：未验收 / 合格 / 不合格
            if (_reviewFilterMode == ReviewFilterPending &&
                file.ReviewStatus != LabelmeIO.ReviewPending)
                return false;
            if (_reviewFilterMode == ReviewFilterApproved &&
                file.ReviewStatus != LabelmeIO.ReviewApproved)
                return false;
            if (_reviewFilterMode == ReviewFilterFailed &&
                file.ReviewStatus != LabelmeIO.ReviewFailed)
                return false;

            return _fileFilterMode switch
            {
                FilterUnlabeled => !file.HasAnnotation,
                FilterLabeled => file.HasAnnotation,
                _ => true
            };
        };
    }

    // ============================================================
    // 上下张切换
    // ============================================================

    /// <summary>切换到上一张 / 下一张图片。</summary>
    private void GoToRelativeImage(int offset)
    {
        if (_fileRows.Count == 0) return;

        int index = -1;
        if (FileListBox.SelectedItem is FileTreeRow current)
            index = _fileRows.IndexOf(current);

        if (index < 0)
        {
            // 没有选中项时：向后取第一张，向前取最后一张
            index = offset > 0 ? -1 : _fileRows.Count;
        }
        else
        {
            index += offset;
        }

        if (index < 0 || index >= _fileRows.Count) return;

        var row = _fileRows[index];
        FileListBox.SelectedItem = row;
        FileListBox.ScrollIntoView(row);
    }

    private void AnnotationPrevButton_Click(object sender, RoutedEventArgs e) => GoToRelativeImage(-1);

    private void AnnotationNextButton_Click(object sender, RoutedEventArgs e) => GoToRelativeImage(1);

    // ============================================================
    // 撤销 / 重做
    // ============================================================

    /// <summary>一个标注框的快照。</summary>
    private readonly record struct ShapeSnapshot(
        string Label, double X, double Y, double Width, double Height, bool Visible,
        string ShapeType, List<List<double>>? PolygonPoints);

    /// <summary>在修改标注之前调用：记录当前状态以便撤销。</summary>
    private void PushUndoSnapshot()
    {
        var snapshot = _shapes.Select(s => new ShapeSnapshot(s.Label, s.X, s.Y, s.Width, s.Height, s.Visible,
                    s.ShapeType, s.PolygonPoints?.Select(p => p.ToList()).ToList())).ToList();
        _undoStack.Push(snapshot);
        if (_undoStack.Count > 100) _undoStack.Pop();   // 最多保留 100 步
        _redoStack.Clear();
        UpdateUndoRedoButtons();
    }

    /// <summary>标题栏「保存」：立即把当前标注写盘。</summary>
    private void AnnotationSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImagePath == null)
        {
            StatusTextBlock.Text = "尚未打开图片，无法保存";
            return;
        }

        FlushAutoSave();
        SaveAnnotationToDisk();
        StatusTextBlock.Text = $"已保存 {_shapes.Count} 个标注框";
    }

    /// <summary>撤销一步。</summary>
    private void AnnotationUndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0)
        {
            StatusTextBlock.Text = "没有可撤销的操作";
            return;
        }

        var current = _shapes.Select(s => new ShapeSnapshot(s.Label, s.X, s.Y, s.Width, s.Height, s.Visible,
                    s.ShapeType, s.PolygonPoints?.Select(p => p.ToList()).ToList())).ToList();
        ApplyShapeSnapshot(_undoStack.Pop());
        _redoStack.Push(current);

        UpdateUndoRedoButtons();
        StatusTextBlock.Text = "已撤销";
    }

    /// <summary>重做一步。</summary>
    private void AnnotationRedoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_redoStack.Count == 0)
        {
            StatusTextBlock.Text = "没有可重做的操作";
            return;
        }

        var current = _shapes.Select(s => new ShapeSnapshot(s.Label, s.X, s.Y, s.Width, s.Height, s.Visible,
                    s.ShapeType, s.PolygonPoints?.Select(p => p.ToList()).ToList())).ToList();
        ApplyShapeSnapshot(_redoStack.Pop());
        _undoStack.Push(current);

        UpdateUndoRedoButtons();
        StatusTextBlock.Text = "已重做";
    }

    /// <summary>把标注框列表替换为给定快照，并刷新界面。</summary>
    private void ApplyShapeSnapshot(List<ShapeSnapshot> snapshot)
    {
        _shapes.Clear();
        foreach (var s in snapshot)
        {
            _shapes.Add(new AnnotationShape
            {
                Label = s.Label,
                X = s.X,
                Y = s.Y,
                Width = s.Width,
                Height = s.Height,
                Visible = s.Visible,
                ShapeType = s.ShapeType ?? "rectangle",
                PolygonPoints = s.PolygonPoints?.Select(p => p.ToList()).ToList()
            });
        }

        _selectedShape = null;
        RenderAnnotations();
        RefreshObjectPanel();
        UpdateLabelPanelStates();
        UpdateShapeCount();
        ScheduleAutoSave();
    }

    /// <summary>更新撤销 / 重做按钮的可用状态。</summary>
    private void UpdateUndoRedoButtons()
    {
        bool canUndo = _undoStack.Count > 0;
        bool canRedo = _redoStack.Count > 0;

        if (AnnotationToolUndoButton != null) AnnotationToolUndoButton.IsEnabled = canUndo;
        if (AnnotationToolRedoButton != null) AnnotationToolRedoButton.IsEnabled = canRedo;
    }

    // ============================================================
    // 画布工具
    // ============================================================

    /// <summary>左侧浮动工具条：选择模式（退出标注）。</summary>
    private void AnnotationToolSelectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_annotationMode) ToggleAnnotationMode();
    }

    /// <summary>左侧浮动工具条：矩形标注模式。</summary>
    private void AnnotationToolRectButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_annotationMode) ToggleAnnotationMode();
    }

    /// <summary>画布放大。</summary>
    private void AnnotationZoomInButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(1.25);

    /// <summary>画布缩小。</summary>
    private void AnnotationZoomOutButton_Click(object sender, RoutedEventArgs e) => ChangeZoom(1 / 1.25);

    /// <summary>按倍率调整缩放（1 = 原始大小）。</summary>
    private void ChangeZoom(double factor)
    {
        if (PreviewImage?.Source == null) return;

        _zoomFactor = Math.Clamp(_zoomFactor * factor, 0.1, 8.0);
        _fitMode = false;
        ApplyZoom();
        UpdateZoomStatus();
    }

    /// <summary>全屏预览：隐藏左右两侧面板。</summary>
    private void AnnotationFullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        _annotationFullScreen = !_annotationFullScreen;

        if (_annotationFullScreen)
        {
            AnnotationLeftColumn.Width = new GridLength(0);
            AnnotationRightColumn.Width = new GridLength(0);
        }
        else
        {
            AnnotationLeftColumn.Width = new GridLength(252);
            AnnotationRightColumn.Width = new GridLength(258);
        }

        ApplyZoomDeferred();
        StatusTextBlock.Text = _annotationFullScreen ? "已进入全屏预览" : "已退出全屏预览";
    }

    /// <summary>切换自动标注工具条的显示状态。</summary>
    private void AutoLabelToggleTitleButton_Click(object sender, RoutedEventArgs e)
    {
        if (AutoLabelToolbar == null) return;

        bool show = AutoLabelToolbar.Visibility != Visibility.Visible;
        AutoLabelToolbar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        StatusTextBlock.Text = show ? "已展开自动标注工具条" : "已收起自动标注工具条";
    }

    /// <summary>标题栏「视图」按钮：展开视图菜单。</summary>
    private void ViewMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.ContextMenu == null) return;

        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    /// <summary>右侧「标签 / 对象」页签切换：滚动到对应面板并高亮。</summary>
    private void AnnotationSideTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        if (sender is not RadioButton radio) return;
        if (radio.IsChecked != true) return;

        bool labels = radio == LabelSideTabButton;
        LabelPanelCard.BorderBrush = labels
            ? (Brush)FindResource("AccentBrush")
            : (Brush)FindResource("CardBorderBrush");
        ObjectPanelCard.BorderBrush = labels
            ? (Brush)FindResource("CardBorderBrush")
            : (Brush)FindResource("AccentBrush");
    }

    // ============================================================
    // 标注页状态栏
    // ============================================================

    /// <summary>刷新底部状态栏中与当前标注相关的信息。</summary>
    public void UpdateAnnotationStatus()
    {
        if (StatusShapeCountTextBlock == null) return;

        int total = _fileRows.Count;
        int index = -1;
        if (FileListBox?.SelectedItem is FileTreeRow row)
            index = _fileRows.IndexOf(row);

        StatusProgressTextBlock.Text = total > 0
            ? $"{Math.Max(index + 1, 0)}/{total}"
            : "0/0";

        StatusCurrentLabelTextBlock.Text = GetCurrentLabelText();
        StatusShapeCountTextBlock.Text = _shapes.Count.ToString();

        UpdateZoomStatus();
    }

    /// <summary>刷新缩放比例显示。</summary>
    public void UpdateZoomStatus()
    {
        if (StatusZoomTextBlock == null) return;
        StatusZoomTextBlock.Text = $"{_displayScale * 100:0}%";
    }

    /// <summary>刷新标注框数量显示（工具条、画布胶囊、状态栏）。</summary>
    public void UpdateShapeCount()
    {
        int count = _shapes.Count;

        if (AnnotationCountTextBlock != null)
            AnnotationCountTextBlock.Text = $"{count} 个框";
        if (CurrentShapeCountTextBlock != null)
            CurrentShapeCountTextBlock.Text = $"{count} 个框";
        if (StatusShapeCountTextBlock != null)
            StatusShapeCountTextBlock.Text = count.ToString();
    }

    /// <summary>刷新当前标签显示（画布胶囊 + 状态栏）。</summary>
    public void UpdateCurrentLabelCaption()
    {
        string label = GetCurrentLabelText();

        if (CurrentLabelCaptionTextBlock != null)
            CurrentLabelCaptionTextBlock.Text = label;
        if (StatusCurrentLabelTextBlock != null)
            StatusCurrentLabelTextBlock.Text = label;
    }

    /// <summary>取得当前选中的标签名。</summary>
    private string GetCurrentLabelText()
    {
        if (CurrentLabelComboBox?.SelectedItem is string s && s.Length > 0) return s;
        if (CurrentLabelComboBox?.SelectedItem is ComboBoxItem item && item.Content is string c) return c;
        return "-";
    }

    /// <summary>记录一次自动保存完成的时间，供状态栏显示。</summary>
    public void MarkAutoSaved()
    {
        _lastAutoSaveText = DateTime.Now.ToString("HH:mm:ss");
    }

    // ============================================================
    // 采集页
    // ============================================================

    /// <summary>采集来源切换：整个屏幕 / 指定窗口。</summary>
    private void CaptureSourceRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        bool isWindow = CaptureSourceWindowRadio?.IsChecked == true;

        // 切回「整个屏幕」时必须清掉句柄，否则 Capture() 还会截窗口
        if (!isWindow && _targetHandle != IntPtr.Zero)
        {
            _targetHandle = IntPtr.Zero;
            _targetTitle = "";
        }

        if (CaptureTargetPanel != null)
            CaptureTargetPanel.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
        if (TargetWindowTextBlock != null)
            TargetWindowTextBlock.Visibility = isWindow ? Visibility.Visible : Visibility.Collapsed;
        if (ResetTargetButton != null)
            ResetTargetButton.Visibility = isWindow && _targetHandle != IntPtr.Zero
                ? Visibility.Visible : Visibility.Collapsed;

        UpdateTargetDisplay();
        UpdateCaptureSummary();
    }

    /// <summary>保存格式切换（PNG / JPG）。</summary>
    private void SaveFormatRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateCaptureSummary();
    }

    /// <summary>开始定时截图。</summary>
    private void StartTimerButton_Click(object sender, RoutedEventArgs e)
    {
        IntervalModeRadio.IsChecked = true;
        if (_timer == null) StartTimer();
        UpdateCaptureSummary();
    }

    /// <summary>暂停定时截图。</summary>
    private void PauseTimerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_timer != null) StopTimer();
        UpdateCaptureSummary();
    }

    /// <summary>全屏截图：忽略已绑定窗口，截整个屏幕。</summary>
    private void CaptureFullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        bool hadTarget = _targetHandle != IntPtr.Zero;
        IntPtr saved = _targetHandle;
        string savedTitle = _targetTitle;

        _targetHandle = IntPtr.Zero;
        _targetTitle = "";
        try
        {
            Capture();
        }
        finally
        {
            if (hadTarget)
            {
                _targetHandle = saved;
                _targetTitle = savedTitle;
                UpdateTargetDisplay();
            }
        }
    }

    /// <summary>窗口截图：只截已绑定的窗口。</summary>
    private void CaptureWindowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_targetHandle == IntPtr.Zero)
        {
            StatusTextBlock.Text = "尚未绑定窗口，请先「拾取窗口」或「选择进程」";
            return;
        }

        Capture();
    }

    /// <summary>采集预览缩放：切换原始大小 / 适应窗口。</summary>
    private void CapturePreviewZoomButton_Click(object sender, RoutedEventArgs e)
    {
        if (CapturePreviewImage?.Source == null) return;

        _capturePreviewScale = _capturePreviewScale >= 2.0 ? 1.0 : 2.0;
        CapturePreviewImage.Stretch = _capturePreviewScale >= 2.0 ? Stretch.None : Stretch.Uniform;
        StatusTextBlock.Text = _capturePreviewScale >= 2.0 ? "预览：原始大小" : "预览：适应窗口";
    }

    /// <summary>打开截图保存目录。</summary>
    private void OpenCaptureDirButton_Click(object sender, RoutedEventArgs e)
    {
        string dir = DirectoryTextBox.Text.Trim();
        if (dir.Length == 0)
        {
            StatusTextBlock.Text = "尚未设置目录";
            return;
        }

        try
        {
            string root = LabelmeIO.ResolveRoot(dir);
            string images = LabelmeIO.GetImagesDirectory(root);
            Directory.CreateDirectory(images);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{images}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "打开目录失败：" + ex.Message;
        }
    }

    /// <summary>「全部导出」：把当前目录下的图片复制到同级的 exported 目录。</summary>
    private void CaptureExportAllButton_Click(object sender, RoutedEventArgs e)
    {
        string dir = DirectoryTextBox.Text.Trim();
        if (dir.Length == 0 || _fileRows.Count == 0)
        {
            StatusTextBlock.Text = "没有可导出的图片";
            return;
        }

        try
        {
            string root = LabelmeIO.ResolveRoot(dir);
            string images = LabelmeIO.GetImagesDirectory(root);
            string target = Path.Combine(root, "exported");
            Directory.CreateDirectory(target);

            int count = 0;
            foreach (var row in _fileRows)
            {
                if (!File.Exists(row.FullPath)) continue;
                string dest = Path.Combine(target, Path.GetFileName(row.FullPath));
                File.Copy(row.FullPath, dest, overwrite: true);
                count++;
            }

            StatusTextBlock.Text = $"已导出 {count} 张到 {target}";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "导出失败：" + ex.Message;
        }
    }

    /// <summary>「清空」：清空右侧列表（只清界面，不删除文件）。</summary>
    private void CaptureClearButton_Click(object sender, RoutedEventArgs e)
    {
        RecentCaptures.Clear();
        CaptureThumbStrip.ItemsSource = null;
        CaptureThumbStrip.ItemsSource = RecentCaptures;
        CaptureCountTextBlock.Text = "本次已采集 0 张";
        CaptureListCountTextBlock.Text = "共 0 条";
        StatusTextBlock.Text = "已清空本次采集列表";
    }

    /// <summary>底部缩略图条：点击缩略图切换到该图片。</summary>
    private void CaptureThumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is not string path) return;

        var row = _fileRows.FirstOrDefault(r => string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;

        FileListBox.SelectedItem = row;
        FileListBox.ScrollIntoView(row);
    }

    /// <summary>右侧列表行：预览。</summary>
    private void CaptureRowPreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is not string path) return;

        var row = _fileRows.FirstOrDefault(r => string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;

        FileListBox.SelectedItem = row;
        FileListBox.ScrollIntoView(row);
        MainTabControl.SelectedItem = CaptureTabItem;
    }

    /// <summary>右侧列表行：去标注（跳到标注页并选中该图片）。</summary>
    private void CaptureRowAnnotate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is not string path) return;

        var row = _fileRows.FirstOrDefault(r => string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;

        MainTabControl.SelectedItem = AnnotationTabItem;
        FileListBox.SelectedItem = row;
        FileListBox.ScrollIntoView(row);
    }

    /// <summary>右侧列表行：删除该图片。</summary>
    private async void CaptureRowDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        if (button.Tag is not string path) return;

        var row = _fileRows.FirstOrDefault(r => string.Equals(r.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;

        if (!await Feedback.ConfirmAsync(
                "确认删除",
                $"确定要删除「{row.Name}」吗？\n\n此操作不可撤销。",
                primaryText: "删除", secondaryText: "取消", danger: true))
            return;

        try
        {
            File.Delete(row.FullPath);
            string json = Path.ChangeExtension(row.FullPath, ".json");
            if (File.Exists(json)) File.Delete(json);

            for (int i = RecentCaptures.Count - 1; i >= 0; i--)
            {
                if (string.Equals(RecentCaptures[i].FullPath, row.FullPath, StringComparison.OrdinalIgnoreCase))
                    RecentCaptures.RemoveAt(i);
            }
            LoadFileTree();

            // 删除图片及同名标注 JSON 后，训练页数据集概要需按磁盘最新状态重扫
            InvalidateDatasetStatsCache();

            StatusTextBlock.Text = $"已删除 {row.Name}";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = "删除失败：" + ex.Message;
        }
    }

    /// <summary>采集页「帮助」：显示使用说明。</summary>
    private void CaptureHelpButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            "截图采集\n\n" +
            "1. 在「保存目录」中选择数据集根目录，截图会自动存入 <根>\\images。\n" +
            "2. 「采集来源」选择整个屏幕或指定窗口，拾取窗口按钮需要按住拖动到目标窗口。\n" +
            "3. 「采集方式」选择单张截图或定时连续，间隔秒数决定定时频率。\n" +
            "4. 「保存选项」可设置图片格式、命名前缀、自动编号与采集后是否直接进入标注。\n" +
            "5. 顶部「快捷键」可修改全局截图热键（默认 ALT+E）。",
            "使用说明", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ============================================================
    // 采集文件命名与缩略图条
    // ============================================================

    /// <summary>
    /// 按「保存选项」生成截图文件名：
    /// 命名前缀 +（自动编号时追加序号）+ 时间戳。
    /// </summary>
    private string BuildCaptureFilePath(string imagesDir)
    {
        string prefix = (CapturePrefixTextBox?.Text ?? "").Trim();
        if (prefix.Length == 0) prefix = "截图";

        string ext = SaveFormatJpgRadio?.IsChecked == true ? ".jpg" : ".png";
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");

        if (CaptureAutoNumberSwitch?.IsChecked == true)
        {
            int index = 1;
            string candidate;
            do
            {
                candidate = Path.Combine(imagesDir, $"{prefix}_{index:D3}_{stamp}{ext}");
                index++;
            } while (File.Exists(candidate) && index < 10000);

            return candidate;
        }

        return Path.Combine(imagesDir, $"{prefix}_{stamp}{ext}");
    }

    /// <summary>把刚采集的图片登记到底部缩略图条（最多保留 40 张）。</summary>
    private void RegisterRecentCapture(string path, BitmapSource bitmap)
    {
        ImageSource? thumb = null;
        try
        {
            var preview = new TransformedBitmap(bitmap, new ScaleTransform
            {
                ScaleX = Math.Min(1.0, 86.0 / Math.Max(1, bitmap.PixelWidth)),
                ScaleY = Math.Min(1.0, 52.0 / Math.Max(1, bitmap.PixelHeight))
            });
            preview.Freeze();
            thumb = preview;
        }
        catch
        {
            // 缩略图生成失败不影响采集主流程
        }

        int number = RecentCaptures.Count + 1;
        var info = new FileInfo(path);
        var item = new CaptureThumbItem
        {
            FullPath = path,
            Thumbnail = thumb,
            Caption = $"{number} · {info.CreationTime.ToString("HH:mm:ss")}"
        };

        RecentCaptures.Insert(0, item);
        while (RecentCaptures.Count > 40)
            RecentCaptures.RemoveAt(RecentCaptures.Count - 1);

        // 重新编号，保证序号连续
        for (int i = 0; i < RecentCaptures.Count; i++)
            RecentCaptures[i].Caption = $"{i + 1} · {new FileInfo(RecentCaptures[i].FullPath).CreationTime.ToString("HH:mm:ss")}";

        CaptureCountTextBlock.Text = $"本次已采集 {RecentCaptures.Count} 张";
        CaptureListCountTextBlock.Text = $"共 {RecentCaptures.Count} 条";
    }
}

/// <summary>底部缩略图条中的一项。</summary>
public sealed class CaptureThumbItem
{
    /// <summary>图片完整路径。</summary>
    public string FullPath { get; set; } = "";

    /// <summary>小尺寸预览图。</summary>
    public ImageSource? Thumbnail { get; set; }

    /// <summary>序号与时间戳文案。</summary>
    public string Caption { get; set; } = "";
}
