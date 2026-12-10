using System.Windows;

namespace QP11.Wpf.Views;

/// <summary>
/// 新版财务管理窗口壳：三个内页签（外地月结 / 虹梅月结 / 散单占位），
/// 页签内容为 MonthlyFinanceControl（按 Category 参数化复用同一套对账逻辑）。
/// </summary>
public partial class MonthlyFinanceWindow : Window
{
    public MonthlyFinanceWindow()
    {
        InitializeComponent();
    }
}
