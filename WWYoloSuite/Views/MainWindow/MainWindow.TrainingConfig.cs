using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace WWYoloSuite;

/// <summary>
/// 训练配置页的「保存配置 / 导入配置」逻辑。
/// - 保存：把配置页所有参数写入「当前工作区目录/conf/&lt;Name&gt;.json」
/// - 导入：从 conf 目录（或用户指定位置）读取 JSON 并回填到界面
/// </summary>
public partial class MainWindow
{
    private const string ConfDirName = "conf";

    /// <summary>配置 JSON 的序列化选项：缩进 + 中文不转义，便于直接阅读。</summary>
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>「当前目录」：优先取当前打开的数据集根目录，未打开时退回 Project 的上级目录。</summary>
    private string? ResolveCurrentDirectory()
    {
        string dir = DirectoryTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            return LabelmeIO.ResolveRoot(dir);

        // 未打开数据集时，用 Project（<root>/detect）的父目录作为当前目录
        string project = TrainingProjectTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(project))
        {
            try
            {
                string? parent = Directory.GetParent(project)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent)) return parent;
            }
            catch { }
        }
        return null;
    }

    /// <summary>「保存配置」：保存到当前目录的 conf 子目录，JSON 格式，并提示保存位置。</summary>
    private void SaveTrainingConfig_Click(object sender, RoutedEventArgs e)
    {
        string? current = ResolveCurrentDirectory();
        if (string.IsNullOrWhiteSpace(current))
        {
            MessageBox.Show("请先打开数据集目录（或填写 Project 路径），才能确定配置保存位置。",
                "保存配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string name = TrainingNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("请先填写训练名称（Name），配置将保存为 conf\\<Name>.json。",
                "保存配置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string confDir = Path.Combine(current, ConfDirName);
        string filePath = Path.Combine(confDir, name + ".json");

        try
        {
            Directory.CreateDirectory(confDir);
            var config = CollectTrainingConfig();
            string json = JsonSerializer.Serialize(config, ConfigJsonOptions);
            File.WriteAllText(filePath, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存配置失败：{ex.Message}", "保存配置",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        MessageBox.Show($"配置已保存到：\n{filePath}", "保存配置",
            MessageBoxButton.OK, MessageBoxImage.Information);
        AppendLog($"配置已保存：{filePath}");
    }

    /// <summary>「导入配置」：从 conf 目录选择 JSON 并回填到配置页。</summary>
    private void ImportTrainingConfig_Click(object sender, RoutedEventArgs e)
    {
        string? current = ResolveCurrentDirectory();
        string confDir = string.IsNullOrWhiteSpace(current)
            ? "" : Path.Combine(current, ConfDirName);

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入训练配置",
            Filter = "JSON 配置 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(confDir) && Directory.Exists(confDir))
            dialog.InitialDirectory = confDir;

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            string json = File.ReadAllText(dialog.FileName);
            var config = JsonSerializer.Deserialize<TrainingConfig>(json);
            if (config == null)
            {
                MessageBox.Show("配置文件内容为空或格式不正确。", "导入配置",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ApplyTrainingConfig(config);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入配置失败：{ex.Message}", "导入配置",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        MessageBox.Show($"配置已导入：\n{dialog.FileName}", "导入配置",
            MessageBoxButton.OK, MessageBoxImage.Information);
        AppendLog($"配置已导入：{dialog.FileName}");
    }

    /// <summary>采集配置页当前所有参数。</summary>
    private TrainingConfig CollectTrainingConfig()
    {
        return new TrainingConfig
        {
            Basic = new BasicConfig
            {
                Project = TrainingProjectTextBox.Text.Trim(),
                Name = TrainingNameTextBox.Text.Trim(),
                Env = TrainingEnvTextBox.Text.Trim(),
                Model = TrainingModelTextBox.Text.Trim(),
                Data = TrainingDataTextBox.Text.Trim(),
                Device = GetSelectedDeviceText(),
                DeviceGpus = GetDeviceSelectionText(),
                DatasetRatio = DatasetRatioSlider.Value,
                InferConf = DecText(TrainInferConfTextBox.Text, 0.45),
                InferIou = DecText(TrainInferIouTextBox.Text, 0.45),
            },
            Train = new TrainConfig
            {
                Epochs = ParseInt(EpochsTextBox.Text, 150),
                Batch = ParseInt(BatchTextBox.Text, 8),
                ImageSize = ParseInt(ImageSizeTextBox.Text, 640),
                Workers = ParseInt(WorkersTextBox.Text, 2),
                Classes = ClassesTextBox.Text.Trim(),
                SingleClass = SingleClassCheckBox.IsChecked == true,
                TaskType = TrainingTaskKinds.ToKey(GetSelectedTrainingTask()),
                OnlyApproved = OnlyApprovedCheckBox.IsChecked == true,
                SkipEmptyFiles = SkipEmptyFilesCheckBox.IsChecked == true,
            },
            Advanced = new AdvancedConfig
            {
                Time = TimeComboBox.Text.Trim(),
                Patience = ParseInt(PatienceTextBox.Text, 100),
                CloseMosaic = ParseInt(CloseMosaicTextBox.Text, 10),
                Optimizer = OptimizerComboBox.Text.Trim(),
                CosLr = CosLrCheckBox.IsChecked == true,
                Amp = AmpCheckBox.IsChecked == true,
                MultiScale = DecText(MultiScaleComboBox.Text.Trim(), 0.0),

                Lr0 = DecText(Lr0TextBox.Text, 0.01),
                Lrf = DecText(LrfTextBox.Text, 0.01),
                Momentum = DecText(MomentumTextBox.Text, 0.937),
                WeightDecay = DecText(WeightDecayTextBox.Text, 0.0005),

                WarmupEpochs = DecText(WarmupEpochsTextBox.Text, 3.0),
                WarmupMomentum = DecText(WarmupMomentumTextBox.Text, 0.8),
                WarmupBiasLr = DecText(WarmupBiasLrTextBox.Text, 0.1),

                HsvH = DecText(HsvHTextBox.Text, 0.015),
                HsvS = DecText(HsvSTextBox.Text, 0.7),
                HsvV = DecText(HsvVTextBox.Text, 0.4),
                Degrees = DecText(DegreesTextBox.Text, 0.0),
                Translate = DecText(TranslateTextBox.Text, 0.1),
                Scale = DecText(ScaleTextBox.Text, 0.5),
                Shear = DecText(ShearTextBox.Text, 0.0),
                Perspective = DecText(PerspectiveTextBox.Text, 0.0),

                Dropout = DecText(DropoutTextBox.Text, 0.0),
                Fraction = DecText(FractionTextBox.Text, 1.0),
                Rect = RectCheckBox.IsChecked == true,

                Box = DecText(BoxLossTextBox.Text, 7.5),
                Cls = DecText(ClsLossTextBox.Text, 0.5),
                Dfl = DecText(DflLossTextBox.Text, 1.5),
                Pose = DecText(PoseLossTextBox.Text, 12.0),
                Kobj = DecText(KobjLossTextBox.Text, 2.0),
            },
        };
    }

    /// <summary>把 JSON 配置回填到界面（只覆盖 JSON 中存在的字段）。</summary>
    private void ApplyTrainingConfig(TrainingConfig config)
    {
        var basic = config.Basic;
        if (basic != null)
        {
            // Project 是只读的（自动生成），不覆盖用户当前打开的数据集路径
            if (!string.IsNullOrWhiteSpace(basic.Name)) TrainingNameTextBox.Text = basic.Name;
            if (!string.IsNullOrWhiteSpace(basic.Env)) TrainingEnvTextBox.Text = basic.Env;
            if (!string.IsNullOrWhiteSpace(basic.Model)) TrainingModelTextBox.Text = basic.Model;
            if (!string.IsNullOrWhiteSpace(basic.Data)) TrainingDataTextBox.Text = basic.Data;
            // 设备：下拉框选项由真实探测结果决定，这里只在下拉框存在该选项时才切换，
            // 显卡序号在探测完成后自动套用
            RestoreDeviceSelection(basic.Device ?? "", basic.DeviceGpus ?? "");
            if (basic.DatasetRatio.HasValue)
                DatasetRatioSlider.Value = Math.Clamp(basic.DatasetRatio.Value, 0, 1);
            if (basic.InferConf.HasValue)
                SetDec(TrainInferConfTextBox, basic.InferConf, 2);
            if (basic.InferIou.HasValue)
                SetDec(TrainInferIouTextBox, basic.InferIou, 2);
        }

        var train = config.Train;
        if (train != null)
        {
            if (train.Epochs.HasValue) EpochsTextBox.Text = train.Epochs.Value.ToString(CultureInfo.InvariantCulture);
            if (train.Batch.HasValue) BatchTextBox.Text = train.Batch.Value.ToString(CultureInfo.InvariantCulture);
            if (train.ImageSize.HasValue) ImageSizeTextBox.Text = train.ImageSize.Value.ToString(CultureInfo.InvariantCulture);
            if (train.Workers.HasValue) WorkersTextBox.Text = train.Workers.Value.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(train.Classes)) ClassesTextBox.Text = train.Classes;
            if (train.SingleClass.HasValue) SingleClassCheckBox.IsChecked = train.SingleClass.Value;
            if (!string.IsNullOrWhiteSpace(train.TaskType)) SetSelectedTrainingTask(train.TaskType);
            // 旧配置缺省这两个字段时保持 XAML 默认（均勾选），不把用户当前值清零
            if (train.OnlyApproved.HasValue) OnlyApprovedCheckBox.IsChecked = train.OnlyApproved.Value;
            if (train.SkipEmptyFiles.HasValue) SkipEmptyFilesCheckBox.IsChecked = train.SkipEmptyFiles.Value;
        }

        var adv = config.Advanced;
        if (adv == null) return;

        if (!string.IsNullOrWhiteSpace(adv.Time)) SelectComboBoxItem(TimeComboBox, adv.Time);
        if (adv.Patience.HasValue) PatienceTextBox.Text = adv.Patience.Value.ToString(CultureInfo.InvariantCulture);
        if (adv.CloseMosaic.HasValue) CloseMosaicTextBox.Text = adv.CloseMosaic.Value.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(adv.Optimizer)) SelectComboBoxItem(OptimizerComboBox, adv.Optimizer);
        if (adv.CosLr.HasValue) CosLrCheckBox.IsChecked = adv.CosLr.Value;
        if (adv.Amp.HasValue) AmpCheckBox.IsChecked = adv.Amp.Value;
        if (adv.MultiScale.HasValue) MultiScaleComboBox.Text = adv.MultiScale.Value.ToString("F3", CultureInfo.InvariantCulture);

        SetDec(Lr0TextBox, adv.Lr0, 6);
        SetDec(LrfTextBox, adv.Lrf, 6);
        SetDec(MomentumTextBox, adv.Momentum, 3);
        SetDec(WeightDecayTextBox, adv.WeightDecay, 6);

        SetDec(WarmupEpochsTextBox, adv.WarmupEpochs, 1);
        SetDec(WarmupMomentumTextBox, adv.WarmupMomentum, 3);
        SetDec(WarmupBiasLrTextBox, adv.WarmupBiasLr, 3);

        SetDec(HsvHTextBox, adv.HsvH, 3);
        SetDec(HsvSTextBox, adv.HsvS, 3);
        SetDec(HsvVTextBox, adv.HsvV, 3);
        SetDec(DegreesTextBox, adv.Degrees, 1);
        SetDec(TranslateTextBox, adv.Translate, 3);
        SetDec(ScaleTextBox, adv.Scale, 3);
        SetDec(ShearTextBox, adv.Shear, 1);
        SetDec(PerspectiveTextBox, adv.Perspective, 6);

        SetDec(DropoutTextBox, adv.Dropout, 3);
        SetDec(FractionTextBox, adv.Fraction, 3);
        if (adv.Rect.HasValue) RectCheckBox.IsChecked = adv.Rect.Value;

        SetDec(BoxLossTextBox, adv.Box, 2);
        SetDec(ClsLossTextBox, adv.Cls, 2);
        SetDec(DflLossTextBox, adv.Dfl, 2);
        SetDec(PoseLossTextBox, adv.Pose, 2);
        SetDec(KobjLossTextBox, adv.Kobj, 2);

        // 导入的优化器可能与当前不同，同步刷新「auto 覆盖」提示与置灰状态
        UpdateOptimizerHint();

        // 审核 / 空标注过滤开关回填后，按新口径刷新训练数据统计
        InvalidateDatasetStatsCache();
        RefreshTrainingSummary();
    }

    /// <summary>按文本内容选中下拉框选项；找不到时保持原值。</summary>
    private static void SelectComboBoxItem(ComboBox combo, string text)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Content?.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    /// <summary>按固定小数位回填数值（与界面默认显示格式一致）。</summary>
    private static void SetDec(TextBox box, double? value, int decimals)
    {
        if (!value.HasValue) return;
        box.Text = value.Value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);
    }
}
