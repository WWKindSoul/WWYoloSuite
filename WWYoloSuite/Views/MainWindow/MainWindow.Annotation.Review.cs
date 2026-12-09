using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace WWYoloSuite;

/// <summary>
/// M4.4b 标注审核：当前图片一键标记「已通过 / 取消通过」，按钮态随图片切换同步。
/// 审核状态持久化在 LabelMe JSON 顶层 checked（见 <see cref="LabelmeIO.SetLabelmeChecked"/>），
/// 与是否存在标注框解耦（空标注负样本也可标记为已通过）。
/// </summary>
public partial class MainWindow
{
    /// <summary>工具栏「标记已通过 / 取消通过」按钮。</summary>
    private void ReviewApproveButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentImagePath))
        {
            StatusTextBlock.Text = "尚未打开图片，无法标记审核";
            return;
        }

        bool currentlyApproved = LabelmeIO.TryReadLabelmeChecked(_currentImagePath, _datasetRoot) == true;
        bool nextApproved = !currentlyApproved;

        LabelmeIO.SetLabelmeChecked(_currentImagePath, _datasetRoot, nextApproved,
                                    _imagePixelWidth, _imagePixelHeight);

        // 同步左侧文件列表对应行的审核徽标
        var row = _fileRows.FirstOrDefault(r =>
            string.Equals(r.FullPath, _currentImagePath, StringComparison.OrdinalIgnoreCase));
        if (row != null)
            row.ReviewStatus = nextApproved ? LabelmeIO.ReviewApproved : LabelmeIO.ReviewPending;

        UpdateReviewApproveButton();
        RefreshFileFilter();

        StatusTextBlock.Text = nextApproved
            ? "已标记为「已通过」"
            : "已取消「已通过」，恢复为待复核";
    }

    /// <summary>按当前图片的审核状态刷新标记按钮的文案、颜色与可用性。</summary>
    private void UpdateReviewApproveButton()
    {
        if (ReviewApproveButton == null) return;

        bool hasImage = !string.IsNullOrEmpty(_currentImagePath);
        ReviewApproveButton.IsEnabled = hasImage;

        bool approved = hasImage &&
                         LabelmeIO.TryReadLabelmeChecked(_currentImagePath!, _datasetRoot) == true;

        if (ReviewApproveIcon != null)
            ReviewApproveIcon.Symbol = approved ? SymbolRegular.CheckmarkCircle16 : SymbolRegular.Circle16;
        ReviewApproveButton.ToolTip = approved
            ? "已标记为「已通过」，点击取消（写入 LabelMe JSON 的 checked 字段）"
            : "把当前图片标记为「已通过」（写入 LabelMe JSON 的 checked 字段）；再次点击取消";
        if (approved)
            ReviewApproveButton.Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x8E, 0x3E));
        else
            ReviewApproveButton.ClearValue(Control.ForegroundProperty);
    }
}
