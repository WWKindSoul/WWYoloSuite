using System.Windows;
using System.Windows.Input;

namespace WWYoloSuite;

/// <summary>
/// M7.1 箭头选择/编辑工具：不绘制新框，专门用于选中、移动、缩放、拖顶点/旋转手柄。
/// 点中已有形状时复用 AnnotationCanvas_MouseLeftButtonDown 的 Move/Resize/Vertex/Rotate 链路；
/// 空白处点击取消选中。矩形工具仍保留画框与兼容点选，旧操作习惯不变。
/// </summary>
public partial class MainWindow
{
    /// <summary>工具栏「选择(V)」箭头按钮。</summary>
    private void SelectToolToggle_Click(object sender, RoutedEventArgs e)
    {
        bool want = SelectToolToggle.IsChecked == true;

        if (want && _currentImagePath == null)
        {
            StatusTextBlock.Text = "请先在左侧文件列表中选择一张图片";
            _annotationTool = AnnotationTool.Rectangle;
            SyncAnnotationToolToggles();
            return;
        }

        if (want)
        {
            if (!_annotationMode)
                ToggleAnnotationMode();

            _annotationTool = AnnotationTool.Select;
            SyncAnnotationToolToggles();

            CancelPolygonDrawing(silent: true);
            CancelCircleDrawing(silent: true);
            CancelRotationDrag(silent: true);
            CancelMagicWandDrawing(silent: true);
            CancelGrabCutDrawing(silent: true);
            MagicWandOptionsPanel.Visibility = Visibility.Collapsed;

            ImageCanvas.Cursor = Cursors.Arrow;
            StatusTextBlock.Text = "选择工具：点击选中框，拖动移动，拖控制点缩放，拖顶点/旋转手柄编辑；空白处点击取消选中（V 键切换）";
        }
        else
        {
            SelectRectangleTool();
        }
    }
}
