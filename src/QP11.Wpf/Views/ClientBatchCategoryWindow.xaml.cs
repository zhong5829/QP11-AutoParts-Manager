using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using QP11.Core.Constants;
using QP11.Core.Entities;
using QP11.Core.Interfaces;

namespace QP11.Wpf.Views;

/// <summary>
/// 批量粘贴客户名单修改分类弹窗。
/// 每行一个客户名称，按名称精确匹配（客户名常带地址尾巴，需写全名才能命中）；
/// 预览分"命中列表/未匹配行"两部分，确认后一次性批量更新 client_infor.level。
/// 不做名称自动归类，全部人工确认。
/// </summary>
public partial class ClientBatchCategoryWindow : Window
{
    private readonly List<ClientInfor> _allClients;
    private List<ClientInfor> _matched = new();

    public ClientBatchCategoryWindow(List<ClientInfor> allClients)
    {
        InitializeComponent();
        _allClients = allClients ?? new List<ClientInfor>();
        cboCategory.ItemsSource = ClientCategory.All;
        cboCategory.SelectedIndex = -1;
    }

    /// <summary>解析名单行并按客户名称精确匹配，填充命中列表与未匹配行</summary>
    private void BtnPreview_Click(object sender, RoutedEventArgs e)
    {
        var lines = txtNames.Text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Distinct()
            .ToList();
        if (lines.Count == 0)
        {
            MessageBox.Show("请先粘贴客户名单（每行一个）", "提示");
            return;
        }

        _matched = new List<ClientInfor>();
        var unmatched = new List<string>();
        foreach (var line in lines)
        {
            // 精确匹配：与客户名称完全一致（同名客户全部命中）
            var hits = _allClients.Where(c => string.Equals(c.Name?.Trim(), line, StringComparison.Ordinal)).ToList();
            if (hits.Count > 0)
                _matched.AddRange(hits);
            else
                unmatched.Add(line);
        }

        dgMatched.ItemsSource = _matched.Select(c => new
        {
            c.Cid,
            c.Name,
            CurrentLevel = string.IsNullOrWhiteSpace(c.Level) ? "未分类" : c.Level
        }).ToList();
        txtUnmatched.Text = unmatched.Count > 0
            ? $"未匹配 {unmatched.Count} 行：\n" + string.Join("\n", unmatched)
            : "";

        btnConfirm.Content = $"确认修改({_matched.Count}个)";
    }

    /// <summary>确认把命中的客户分类批量改为目标分类</summary>
    private async void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        var cat = cboCategory.SelectedItem as string;
        if (string.IsNullOrEmpty(cat))
        {
            MessageBox.Show("请先选择目标分类", "提示");
            return;
        }
        if (_matched.Count == 0)
        {
            MessageBox.Show("请先点击「匹配预览」，命中客户后再确认修改", "提示");
            return;
        }
        if (MessageBox.Show($"确定将匹配到的 {_matched.Count} 个客户分类全部设为「{cat}」？",
                "确认", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        try
        {
            var dbFactory = App.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
            using var db = await dbFactory.CreateAsync();
            foreach (var c in _matched)
            {
                await db.ExecuteAsync("UPDATE client_infor SET [level]=@Lv WHERE cid=@Cid",
                    new { Lv = cat, Cid = c.Cid! });
            }
            MessageBox.Show($"已完成：{_matched.Count} 个客户分类设为「{cat}」", "提示");
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"批量修改失败: {ex.Message}", "错误");
        }
    }
}
