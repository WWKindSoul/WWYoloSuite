using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace WWYoloSuite;

/// <summary>
/// M4.4b / M8 标注审核：三态单选组（未验收 / 合格 / 不合格）；M9 起迁移到画布左下角浮层，
/// M11 起状态卡片常驻左下角、不随画布调整折叠。
/// 状态持久化在 LabelMe JSON 顶层 checked（false / true / "failed"，与 X-AnyLabeling 互通），
/// 与是否存在标注框解耦（空标注负样本也可标记为合格）。
/// </summary>
public partial class MainWindow
{
    /// <summary>代码同步单选组选中项时置位，避免触发 Checked 事件回写。</summary>
    private bool _syncingReviewStatus;

    /// <summary>工具栏三态单选：用户点击某一状态时写入当前图片并同步文件列表。</summary>
    private void ReviewStatusRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingReviewStatus || string.IsNullOrEmpty(_currentImagePath)) return;
        if (sender is not RadioButton radio) return;

        string status =
            radio == ReviewApprovedRadio ? LabelmeIO.ReviewApproved
            : radio == ReviewFailedRadio ? LabelmeIO.ReviewFailed
            : LabelmeIO.ReviewPending;

        LabelmeIO.SetReviewStatus(_currentImagePath!, _datasetRoot, status,
                                 _imagePixelWidth, _imagePixelHeight);

        // 同步左侧文件列表对应行的审核徽标
        var row = _fileRows.FirstOrDefault(r =>
            string.Equals(r.FullPath, _currentImagePath, StringComparison.OrdinalIgnoreCase));
        if (row != null)
            row.ReviewStatus = status;

        RefreshFileFilter();

        // 审核状态（checked）直接决定训练页「仅训练合格」口径与合格/未验收/不合格分布，
        // 必须失效训练统计缓存；切到训练页时 MainTabControl_SelectionChanged 会按最新 JSON 重扫。
        InvalidateDatasetStatsCache();

        StatusTextBlock.Text = status switch
        {
            LabelmeIO.ReviewApproved => "已标记为「合格」",
            LabelmeIO.ReviewFailed => "已标记为「不合格」",
            _ => "已恢复为「未验收」"
        };
    }

    /// <summary>按当前图片的审核状态同步工具栏三态单选组的选中项与可用性。</summary>
    private void UpdateReviewApproveButton()
    {
        if (ReviewStatusGroup == null) return;

        bool hasImage = !string.IsNullOrEmpty(_currentImagePath);
        ReviewStatusGroup.IsEnabled = hasImage;

        string status = LabelmeIO.ReviewPending;
        _syncingReviewStatus = true;
        try
        {
            if (!hasImage)
            {
                ReviewPendingRadio.IsChecked = false;
                ReviewApprovedRadio.IsChecked = false;
                ReviewFailedRadio.IsChecked = false;
            }
            else
            {
                status = LabelmeIO.GetReviewStatus(_currentImagePath!, _datasetRoot);
                ReviewPendingRadio.IsChecked = status == LabelmeIO.ReviewPending;
                ReviewApprovedRadio.IsChecked = status == LabelmeIO.ReviewApproved;
                ReviewFailedRadio.IsChecked = status == LabelmeIO.ReviewFailed;
            }
        }
        finally
        {
            _syncingReviewStatus = false;
        }
    }
}
