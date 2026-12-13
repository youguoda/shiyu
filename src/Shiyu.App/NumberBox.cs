using System.Windows;
using System.Windows.Controls;

namespace Shiyu.App;

/// <summary>
/// 数值输入（票 19 共享组件）：值左对齐，单位后缀画在框内右侧的次级色；
/// Enter 或失焦才提交，非法输入保持旧值——把"正在输入"和"已经认可"
/// 分开，正是设置里保留天数/行数/延迟这类数值项需要的语义。
/// </summary>
internal sealed class NumberBox : TextBox
{
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(NumberBox), new FrameworkPropertyMetadata(string.Empty));

    /// <summary>单位后缀（如"天""毫秒"），空串则不画。</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    // The control knows when to submit, not whether a setting is valid
    // or saved. The owner validates against its schema and current store.
    public event Action? Submitted;

    public NumberBox()
    {
        // 键控样式而非隐式：TextBox 派生类按类型找隐式样式只认 TextBox 本身，
        // 这里从应用级字典按名取，换主题时随字典热换。
        SetResourceReference(StyleProperty, "NumberBox");
        LostFocus += (_, _) => Submitted?.Invoke();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                Submitted?.Invoke();
                e.Handled = true;
            }
        };
    }

}
