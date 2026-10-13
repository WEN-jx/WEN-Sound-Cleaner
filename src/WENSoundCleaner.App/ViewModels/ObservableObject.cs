using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// 视图模型的公共基类。
///
/// 存在的唯一理由：<see cref="INotifyPropertyChanged"/> 的样板代码
/// （字段比较 + 触发通知）在好几个视图模型里都要写一遍，抽出来只写一次。
///
/// 注意本类【只有界面通知机制】，没有任何业务逻辑，也不引用任何 WPF 控件。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 触发属性变更通知。
    ///
    /// 是 <c>virtual</c> 的，为的是让派生类能在【一处】把「由别的属性算出来的」
    /// 那些属性一起通知出去。
    ///
    /// 具体的坑：像「状态栏那一句」这种属性是从「有没有在扫描」「扫到第几个」
    /// 「进度百分比」等好几个属性拼出来的。如果每写一个底层属性就要记得
    /// 手动补一次 <c>OnPropertyChanged(nameof(状态栏那一句))</c>，
    /// 迟早会漏掉一处 —— 而漏掉的表现是「界面上那个数字不刷新」，
    /// 既不会报错也不会崩，只能靠人眼盯出来。
    /// </summary>
    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>
    /// 给字段赋值，值真的变了才触发通知。返回是否发生了变化。
    /// </summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
