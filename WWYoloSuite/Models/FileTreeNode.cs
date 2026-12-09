using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace WWYoloSuite;

/// <summary>
/// 文件列表中的一行。
/// 列表中只显示图片文件、不显示文件夹，因此没有展开/折叠与层级缩进。
/// </summary>
internal sealed class FileTreeRow : INotifyPropertyChanged
{
    private bool _hasAnnotation;
    private int _annotationCount;
    private string _reviewStatus = LabelmeIO.ReviewPending;
    private ImageSource? _thumbnail;

    public FileTreeRow(string fullPath, string name, string sizeText, string timeText, DateTime sortTime,
                       bool hasAnnotation = false, int annotationCount = 0, string? reviewStatus = null)
    {
        FullPath = fullPath;
        Name = name;
        SizeText = sizeText;
        TimeText = timeText;
        SortTime = sortTime;
        _hasAnnotation = hasAnnotation;
        _annotationCount = annotationCount;
        ReviewStatus = reviewStatus ?? LabelmeIO.ReviewPending;
    }

    /// <summary>图片完整路径。</summary>
    public string FullPath { get; }

    /// <summary>文件名。</summary>
    public string Name { get; }

    /// <summary>文件大小（已格式化的可读文本）。</summary>
    public string SizeText { get; }

    /// <summary>创建时间，形如 15:22:31。</summary>
    public string TimeText { get; }

    /// <summary>创建时间（完整值），列表按它从小到大排序。</summary>
    public DateTime SortTime { get; }

    /// <summary>
    /// 该图片是否已有标注（存在实际标注框）。
    /// 列表里已标注的文件名显示为绿色，未标注保持黑色。
    /// </summary>
    public bool HasAnnotation
    {
        get => _hasAnnotation;
        set
        {
            if (_hasAnnotation == value) return;
            _hasAnnotation = value;
            OnPropertyChanged();
        }
    }

    /// <summary>该图片已有的标注框数量，用于列表里显示「已标注 N 项」。</summary>
    public int AnnotationCount
    {
        get => _annotationCount;
        set
        {
            if (_annotationCount == value) return;
            _annotationCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AnnotationStatusText));
        }
    }

    /// <summary>标注状态文案：已标注 N 项 / 未标注。</summary>
    public string AnnotationStatusText => _annotationCount > 0 ? $"已标注 {_annotationCount} 项" : "未标注";

    /// <summary>
    /// 审核状态："approved"（已通过）或 "pending"（待复核，默认）。
    /// 与有无标注框解耦：空标注的负样本也可以是 approved。
    /// </summary>
    public string ReviewStatus
    {
        get => _reviewStatus;
        set
        {
            string normalized =
                string.Equals(value, LabelmeIO.ReviewApproved, StringComparison.OrdinalIgnoreCase) ? LabelmeIO.ReviewApproved
                : string.Equals(value, LabelmeIO.ReviewFailed, StringComparison.OrdinalIgnoreCase) ? LabelmeIO.ReviewFailed
                : LabelmeIO.ReviewPending;
            if (_reviewStatus == normalized) return;
            _reviewStatus = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReviewStatusText));
            OnPropertyChanged(nameof(IsApproved));
            OnPropertyChanged(nameof(IsFailed));
        }
    }

    /// <summary>是否合格（用于列表徽标绿色触发器）。</summary>
    public bool IsApproved => _reviewStatus == LabelmeIO.ReviewApproved;

    /// <summary>是否不合格（用于列表徽标红色触发器）。</summary>
    public bool IsFailed => _reviewStatus == LabelmeIO.ReviewFailed;

    /// <summary>审核状态文案：✓ 合格 / ✗ 不合格 / 未验收。</summary>
    public string ReviewStatusText =>
        IsApproved ? "✓ 合格"
        : IsFailed ? "✗ 不合格"
        : "未验收";

    /// <summary>
    /// 列表缩略图（小尺寸解码，避免加载原图占用大量内存）。
    /// 由后台线程生成后回填，生成前为 null。
    /// </summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
