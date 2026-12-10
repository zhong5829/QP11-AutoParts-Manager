using System;
using System.Windows;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Constants;
using QP11.Core.Entities;
using QP11.Core.Interfaces;

namespace QP11.Wpf.Views;

/// <summary>
/// 开单页"客户未分类"提醒弹出的快捷分类设置小窗：只改客户分类，改完继续开单
/// </summary>
public partial class ClientCategoryEditWindow : Window
{
    private readonly ClientInfor _client;

    /// <summary>保存成功后的分类值（供调用方同步内存缓存）</summary>
    public string? SelectedCategory { get; private set; }

    public ClientCategoryEditWindow(ClientInfor client)
    {
        InitializeComponent();
        _client = client;
        txtClientName.Text = $"{client.Cid} - {client.Name}";
        cboCategory.ItemsSource = ClientCategory.All;
        cboCategory.SelectedItem = string.IsNullOrWhiteSpace(client.Level) ? null : client.Level;
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var cat = cboCategory.SelectedItem as string;
        if (string.IsNullOrEmpty(cat))
        {
            MessageBox.Show("请选择客户分类", "提示");
            return;
        }
        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            await db.ExecuteAsync("UPDATE client_infor SET [level]=@Lv WHERE cid=@Cid",
                new { Lv = cat, Cid = _client.Cid! });
            SelectedCategory = cat;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存分类失败: {ex.Message}", "错误");
        }
    }
}
