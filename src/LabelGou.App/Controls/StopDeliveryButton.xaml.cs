using System.Windows.Controls;

namespace LabelGou.App.Controls;

/// <summary>「取消当前任务 / 长按停止输送」这一组（按钮 + 按住进度 + 倒计时提示），两个窗口共用。</summary>
public partial class StopDeliveryButton : UserControl
{
    public StopDeliveryButton()
    {
        InitializeComponent();
    }
}