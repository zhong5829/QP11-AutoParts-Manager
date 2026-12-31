using System.Windows;

namespace QP11.Wpf.Helpers;

/// <summary>
/// 子窗口 Owner 安全获取。
/// WindowHostControl 以"内容挂载"方式把窗口嵌入主窗口 Tab 时，被嵌入的窗口自身从未 Show，
/// 直接将其设为子窗口 Owner 会抛 "无法将 Owner 属性设置为之前未显示的 Window"。
/// 此时退回使用已显示的主窗口；正常独立显示的窗口仍返回自身。
/// </summary>
public static class DialogOwnerHelper
{
    public static Window? GetSafeOwner(Window window)
    {
        if (window.IsLoaded) return window;
        return Application.Current?.MainWindow is { IsLoaded: true } main ? main : null;
    }
}
