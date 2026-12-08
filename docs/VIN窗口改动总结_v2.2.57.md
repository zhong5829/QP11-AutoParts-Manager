# VIN 查询窗口改动总结（v2.2.57）

> 日期：2026-12-08 ｜ 来源项目：QP11（commit 715ec07，tag v2.2.57）
> 用途：将本次改动移植到其他项目的 VIN 查询窗口

本次共 4 项改动，均只涉及**桌面端展示层**，不影响 WebApi / 微信机器人：

| # | 功能 | 涉及文件 |
|---|---|---|
| 1 | 适配页分类合并展示（品牌路由 + 小分类标题条） | VinQueryWindow.xaml(.cs)、VinPartCard.cs |
| 2 | 左侧分类 Shift toggle 多选（「全部」独占） | VinQueryWindow.xaml(.cs) |
| 3 | 复制按钮：车架号信息 + 选中分类清单（Win32 剪贴板） | VinQueryWindow.xaml(.cs)、WinClipboard.cs |
| 4 | 蓝色车架号点击复制 + 悬浮气泡提示 | VinQueryWindow.xaml.cs |

---

## 一、适配页分类合并展示

### 1.1 背景

318car 数据源分类粒度太细（前/后减振器按品牌拆成 4 个分类等），按需求合并展示，合并分类内部再用小分类标题条分隔。**只改桌面端展示，机器人/WebApi 不受影响**。

### 1.2 合并规则全集

| 原分类 | 合并后 | 内部小分类 | 备注 |
|---|---|---|---|
| 前平衡杆 + 后平衡杆 | 稳定杆球头 | 前平衡杆球头 / 后平衡杆球头 | 仅携豹品牌；**同一分类混装前/后产品，小分类按产品名区分** |
| 内球头 + 外球头 | 转向拉杆球头 | 内球头 / 外球头 | |
| 前控制臂球头 + 前控制臂 | 控制臂 | 前控制臂球头 / 前控制臂 | |
| 前减振器 + 后减振器 | 恒稳减震器/总成 | 前减振器 / 后减振器 | 品牌恒稳HW |
| 前减震器 + 后减震器 | 四川减震器 | 前减震器 / 后减震器 | 品牌日昭（318car 新增品牌） |
| OPT前减震器 + OPT后减震器 | OPT减震器 | OPT前减震器 / OPT后减震器 | |
| 前轮毂轴承(前轮毂单元) + 后轮毂单元 + 后轮毂轴承 + 轮胎螺帽 + 轮胎螺杆 + 轮胎螺丝 + 油底壳螺丝 | 轮毂单元 | 各原分类名 | 318car 同义分类名都映射，授权变化不影响 |
| 后避震修理包 + 减震器附件 + 平面轴承 + 前减振器顶胶 | 减震器附件 | 后避震修理包 / 平面轴承 / 前减振器顶胶 | 原减震器附件产品与分类同名，省略标题 |
| 前平衡杆胶套 + 后平衡杆胶套 + 稳定杆衬套 | 稳定杆衬套 | 前平衡杆胶套 / 后平衡杆胶套 | 原稳定杆衬套产品省略标题 |

### 1.3 实现（VinQueryWindow.xaml.cs）

**合并规则与路由**（静态字典 + 两个解析函数）：

```csharp
// ===== 适配页分类合并（仅改桌面端展示，不影响机器人） =====
/// <summary>318car 原分类名 → 合并后目标分类名</summary>
private static readonly Dictionary<string, string> CategoryMergeMap = new(StringComparer.Ordinal)
{
    ["前平衡杆"] = "稳定杆球头",
    ["后平衡杆"] = "稳定杆球头",
    ["内球头"] = "转向拉杆球头",
    ["外球头"] = "转向拉杆球头",
    ["前控制臂球头"] = "控制臂",
    ["前控制臂"] = "控制臂",
    ["前减振器"] = "恒稳减震器/总成",
    ["后减振器"] = "恒稳减震器/总成",
    ["前减震器"] = "四川减震器",
    ["后减震器"] = "四川减震器",
    ["OPT前减震器"] = "OPT减震器",
    ["OPT后减震器"] = "OPT减震器",
    ["前轮毂轴承"] = "轮毂单元",
    ["前轮毂单元"] = "轮毂单元",
    ["后轮毂单元"] = "轮毂单元",
    ["后轮毂轴承"] = "轮毂单元",
    ["轮胎螺帽"] = "轮毂单元",
    ["轮胎螺杆"] = "轮毂单元",
    ["轮胎螺丝"] = "轮毂单元",
    ["油底壳螺丝"] = "轮毂单元",
    ["后避震修理包"] = "减震器附件",
    ["减震器附件"] = "减震器附件",
    ["平面轴承"] = "减震器附件",
    ["前减振器顶胶"] = "减震器附件",
    ["前平衡杆胶套"] = "稳定杆衬套",
    ["后平衡杆胶套"] = "稳定杆衬套",
    ["稳定杆衬套"] = "稳定杆衬套",
};

/// <summary>按产品品牌路由合并目标（分类里混放品牌时兜底），非减振器分类走分类名映射</summary>
private static string ResolveMergeTarget(string sourceName, VinPartCard card)
{
    var brand = card.TenantBrandName ?? "";
    switch (sourceName)
    {
        case "前减振器" or "后减振器" or "前减震器" or "后减震器":
            if (brand.Contains("日昭")) return "四川减震器";
            if (brand.Contains("恒稳") || brand.Contains("HW")) return "恒稳减震器/总成";
            break;   // 品牌无法识别时按分类名兜底
        case "前平衡杆" or "后平衡杆":
            if (brand.Contains("携豹")) return "稳定杆球头";
            return sourceName;   // 非携豹不合并，保持原分类（⚠必须显式return，否则掉进名称映射被错误合并）
    }
    return CategoryMergeMap[sourceName];
}

/// <summary>合并分类内的小分类标签：默认取原分类名；前/后平衡杆按产品名区分（同一分类里混装前后产品）</summary>
private static string ResolveSubLabel(string sourceName, VinPartCard card)
{
    if (sourceName is "前平衡杆" or "后平衡杆")
    {
        var text = $"{card.Model} {card.Name}";
        if (text.Contains("后平衡杆")) return "后平衡杆球头";
        if (text.Contains("前平衡杆")) return "前平衡杆球头";
    }
    return sourceName;
}
```

**合并主流程**（在所有分页加载完、本地库存匹配前调用；分类顺序保持首次出现位置）：

```csharp
/// <summary>合并同目标分类并保持首次出现顺序，原分类名不在映射表内的不动；
/// 合并后的卡片带 SubCategory 标签供列表小分类分组展示</summary>
private static List<VinPartCategoryGroup> MergeDisplayCategories(List<VinPartCategoryGroup> categories)
{
    if (categories.Count == 0) return categories;

    var result = new List<VinPartCategoryGroup>();
    var mergedIndex = new Dictionary<string, int>(StringComparer.Ordinal);

    foreach (var cat in categories)
    {
        var name = cat.CategoryName ?? "";
        if (!CategoryMergeMap.ContainsKey(name))
        {
            result.Add(cat);
            continue;
        }

        foreach (var card in cat.Products)
        {
            var target = ResolveMergeTarget(name, card);
            if (!mergedIndex.TryGetValue(target, out var idx))
            {
                mergedIndex[target] = result.Count;
                result.Add(new VinPartCategoryGroup
                {
                    TenantCategoryId = cat.TenantCategoryId,
                    CategoryName = target
                });
                idx = result.Count - 1;
            }
            if (target != name)
                card.SubCategory = ResolveSubLabel(name, card);
            result[idx].Products.Add(card);
        }
    }

    return result;
}
```

**调用位置**（两条查询路径各一处，在分页合并完成后、本地匹配前）：

```csharp
// QueryByVinAsync / QueryByKeywordAsync 中：
allCategories = MergeDisplayCategories(allCategories);
```

### 1.4 VinPartCard 运行时字段

```csharp
/// <summary>适配页展示：合并分类内的小分类标签（如"内球头"/"前减振器"），仅运行时使用</summary>
[System.Text.Json.Serialization.JsonIgnore]
public string? SubCategory { get; set; }

/// <summary>适配页展示：小分类标题行标记（伪配件卡片，仅用于列表分组展示），仅运行时使用</summary>
[System.Text.Json.Serialization.JsonIgnore]
public bool IsSubHeader { get; set; }

/// <summary>适配页展示：小分类标题行文字，仅运行时使用</summary>
[System.Text.Json.Serialization.JsonIgnore]
public string? SubHeaderName { get; set; }
```

⚠ `Products` 列表本身**不含**标题行——小分类只存在于展示层，顶部统计、复制输出、本地库存匹配、机器人都不受影响。

### 1.5 展示层分组（BuildPartDisplayList）

```csharp
/// <summary>配件列表展示：带 SubCategory 的卡片按小分类分组（组间插标题行，标题与分类名相同时省略），
/// 无标签的直接已匹配优先排序</summary>
private static List<VinPartCard> BuildPartDisplayList(List<VinPartCard> products, string categoryName)
{
    if (!products.Any(p => !string.IsNullOrEmpty(p.SubCategory)))
        return products.OrderByDescending(p => p.IsLocalMatched).ToList();

    var groups = new List<KeyValuePair<string, List<VinPartCard>>>();
    var index = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var p in products)
    {
        var sub = p.SubCategory ?? "";
        if (!index.TryGetValue(sub, out var i))
        {
            index[sub] = groups.Count;
            groups.Add(new(sub, new List<VinPartCard>()));
            i = groups.Count - 1;
        }
        groups[i].Value.Add(p);
    }

    var list = new List<VinPartCard>();
    foreach (var g in groups)
    {
        if (g.Key.Length > 0 && g.Key != categoryName)
            list.Add(new VinPartCard { IsSubHeader = true, SubHeaderName = g.Key });
        list.AddRange(g.Value.OrderByDescending(p => p.IsLocalMatched));
    }
    return list;
}
```

### 1.6 XAML：卡片模板切换（小分类标题条）

配件卡片外层 Border 用 Style DataTrigger 按 `IsSubHeader` 切换外观，内层 StackPanel 放「标题条 + 原卡片内容」两个互斥块：

```xml
<Border CornerRadius="6" Margin="0,3">
    <Border.Style>
        <Style TargetType="Border">
            <Setter Property="Background" Value="White"/>
            <Setter Property="BorderBrush" Value="#E0E0E0"/>
            <Setter Property="BorderThickness" Value="1"/>
            <Setter Property="Padding" Value="8"/>
            <Style.Triggers>
                <DataTrigger Binding="{Binding IsSubHeader}" Value="True">
                    <Setter Property="Background" Value="Transparent"/>
                    <Setter Property="BorderThickness" Value="0"/>
                    <Setter Property="Padding" Value="0,4,0,0"/>
                </DataTrigger>
            </Style.Triggers>
        </Style>
    </Border.Style>
    <StackPanel>
        <!-- 合并分类内的小分类标题行（仅伪卡片 IsSubHeader=true 时显示） -->
        <Border Background="#EAF2FB" CornerRadius="4" Padding="10,5"
                Visibility="{Binding IsSubHeader, Converter={StaticResource BoolToVis}}">
            <TextBlock Text="{Binding SubHeaderName}" FontSize="12" FontWeight="Bold" Foreground="#1565C0"/>
        </Border>
        <Grid Visibility="{Binding IsSubHeader, Converter={StaticResource InvBoolToVis}}">
            <!-- ……原有卡片三列内容（图片/信息/操作）不动…… -->
        </Grid>
    </StackPanel>
</Border>
```

⚠ 注意：Background/BorderThickness/Padding 必须放在 Style Setter 里，**不能写成 Border 的本地属性**——本地属性优先级高于触发器，标题行外观就切不过去了。

---

## 二、左侧分类 Shift toggle 多选（「全部」独占）

### 2.1 交互设计（用户明确要求）

- 单击分类：只选中该分类（替换之前的选择）
- **Shift 单击：加入/移出选中（toggle，一次一个，不做范围框选）**
- Ctrl 单击：无特殊行为（等同单击，Ctrl 多选已移除）
- 「全部」为独占项：Shift 多选中包含「全部」时自动移出；单独点它则显示全部配件

### 2.2 XAML

```xml
<ListBox x:Name="lstPartCategories" DisplayMemberPath="DisplayName"
         SelectionMode="Multiple" PreviewMouseLeftButtonDown="LstPartCategories_PreviewMouseLeftButtonDown"
         SelectionChanged="LstPartCategories_SelectionChanged"
         BorderThickness="0" FontSize="12" Padding="2"/>
```

### 2.3 点击拦截（无 Shift = 单选替换；Shift 放行原生 toggle）

```csharp
/// <summary>
/// 拦截分类点击：Shift（或 Shift+Ctrl 等）交给 Multiple 模式原生 toggle（加入/移出选中）；
/// 无 Shift 的点击（含 Ctrl，Ctrl 不再有特殊行为）替换为仅选中该分类。
/// </summary>
private void LstPartCategories_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
{
    var container = ItemsControl.ContainerFromElement(lstPartCategories, e.OriginalSource as DependencyObject) as ListBoxItem;
    if (container == null) return;
    if (container.DataContext is not VinCategoryNavItem item) return;

    if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        return;   // 放行：Multiple 模式原生点击 toggle

    e.Handled = true;
    _syncingCategorySelection = true;
    try
    {
        lstPartCategories.SelectedItems.Clear();
        lstPartCategories.SelectedItems.Add(item);
    }
    finally { _syncingCategorySelection = false; }
}
```

### 2.4 「全部」独占排除（⚠ 关键坑）

```csharp
private bool _syncingCategorySelection;

private void LstPartCategories_SelectionChanged(object sender, SelectionChangedEventArgs e)
{
    if (!_syncingCategorySelection)
    {
        // 延迟到 ListBox 完成本次内部选区更新之后再移除「全部」，避免与进行中的选择操作冲突
        Dispatcher.BeginInvoke(new Action(EnforceAllExclusiveSelection),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // 显示：优先最后一个非「全部」选中项（enforce 前的即时反馈），仅选「全部」时显示全部
    var item = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
        .LastOrDefault(i => !i.DisplayName.StartsWith("全部"))
        ?? lstPartCategories.SelectedItem as VinCategoryNavItem;
    if (item != null)
    {
        // DisplayName 形如 "减震器附件 (5/6)"，截掉计数后缀取纯分类名
        var catName = item.DisplayName;
        var idx = catName.LastIndexOf(" (");
        if (idx > 0) catName = catName[..idx];
        icPartItems.ItemsSource = BuildPartDisplayList(item.Products, catName);
    }
}

/// <summary>「全部」为独占项：Shift toggle 多选中包含「全部」时自动取消其选中，仅保留具体分类</summary>
private void EnforceAllExclusiveSelection()
{
    if (_syncingCategorySelection) return;
    if (lstPartCategories.SelectedItems.Count <= 1) return;

    var allItem = lstPartCategories.Items.OfType<VinCategoryNavItem>()
        .FirstOrDefault(i => i.DisplayName.StartsWith("全部"));
    if (allItem == null || !lstPartCategories.SelectedItems.Contains(allItem)) return;

    _syncingCategorySelection = true;
    try
    {
        lstPartCategories.SelectedItems.Remove(allItem);
        // 注意：此处禁止对 SelectedItem 赋值——多选 ListBox 下 SelectedItem 是单选语义，
        // 赋值会清空其他所有选中项（选区塌缩成单项的根因）
    }
    finally { _syncingCategorySelection = false; }
}
```

### 2.5 排查过程中踩过的三个坑（移植时避免重蹈）

1. **`SelectedItem = 某项` 会清空多选**：WPF 多选 ListBox 下 SelectedItem 是单选语义。第一版在 enforce 里赋值"显示焦点切到最后选中项"，直接把 Shift 选区清塌成一项。多选场景严禁赋值，显示焦点从 `SelectedItems` 推导。
2. **事件回调内直接改 `SelectedItems` 与进行中的选择操作冲突**：改用 `Dispatcher.BeginInvoke(DispatcherPriority.Background)` 延迟执行。
3. **Extended 模式 Shift 是范围框选**：用户要的是 toggle 语义，换 `Multiple` 模式 + Preview 阶段拦截，才能实现"Shift=加入单行、Ctrl 无效"。

调试技巧：给 SelectionChanged / enforce / 复制入口加 `[VinCat]` 前缀 Serilog 日志（本次排查后已移除），`SelectionChanged` 里打 `e.AddedItems`/`e.RemovedItems` 能直接暴露塌缩过程。

---

## 三、复制按钮（车架号信息 + 选中分类清单）

### 3.1 前置依赖：Win32 剪贴板封装

项目里已有 [WinClipboard.cs](src/QP11.Wpf/Utilities/WinClipboard.cs)（裸 user32 写入，兼容 MacDock 等剪贴板监听软件，OLE Clipboard.SetDataObject 在这类环境下 100% 失败）。目标项目若无此类，复制以下完整实现：

```csharp
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace QP11.Wpf.Utilities;

/// <summary>Win32剪贴板封装，避免WPF OLE剪贴板超时卡顿</summary>
internal static class WinClipboard
{
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 2;

    public static void SetText(string text)
    {
        for (int i = 0; i < 3; i++)
        {
            if (TrySetText(text)) return;
            Thread.Sleep(50);
        }
    }

    private static bool TrySetText(string text)
    {
        if (!OpenClipboard(IntPtr.Zero)) return false;
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hMem == IntPtr.Zero) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
            }
            finally { GlobalUnlock(hMem); }
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero) return false;
            return true;
        }
        finally { CloseClipboard(); }
    }
}
```

### 3.2 XAML：顶部信息条右侧按钮

```xml
<!-- 统计信息行（原 StackPanel 改 Grid，右侧加复制按钮） -->
<Grid>
    <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
    </Grid.ColumnDefinitions>
    <TextBlock FontSize="14" FontWeight="Bold" Foreground="#2196F3" VerticalAlignment="Center" Text="配件适配列表"/>
    <TextBlock x:Name="txtPartListSummary" Grid.Column="1" FontSize="12" Foreground="#888" Margin="16,0,0,0" VerticalAlignment="Center"/>
    <Button x:Name="btnCopyPartList" Grid.Column="2" Content="复制" Click="BtnCopyPartList_Click"
            FontSize="12" Padding="10,3" Margin="12,0,0,0" VerticalAlignment="Center"
            Background="#2196F3" Foreground="White" BorderThickness="0" Cursor="Hand"/>
</Grid>
```

按钮可见性在 `ShowPartListView` 里控制（编号搜索结果页无车架号信息，隐藏）：

```csharp
// 复制按钮仅在 VIN 查询结果页显示（编号搜索无车架号信息可复制）
btnCopyPartList.Visibility = string.IsNullOrEmpty(_currentVin) ? Visibility.Collapsed : Visibility.Visible;
```

### 3.3 复制逻辑与格式

复制格式（用户确认的规则：选「全部」只复制车架号信息；行3字段空格分隔；第三段取 InstallationLocation；空字段省略）：

```
车架号:LJ12EKR27F4923664
江淮瑞风瑞风S3 年款:2015-2016
发动机:HFC4GB2.3D 排量:1.5L 底盘号:xxx 驱动:前驱 变速箱:MT
-------------------------------
*********半轴*********
JA-8-024A 半轴 前桥左
JA-8-025A 半轴 前桥右

『请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈』
```

```csharp
/// <summary>复制按钮：Win32 剪贴板复制车架号信息 + 当前选中分类的配件清单</summary>
private void BtnCopyPartList_Click(object sender, RoutedEventArgs e)
{
    var text = BuildCopyText();
    if (string.IsNullOrEmpty(text)) return;

    WinClipboard.SetText(text);

    // 按钮短暂显示"已复制"反馈
    if (sender is Button btn)
    {
        btn.Content = "已复制";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (s, ev) => { btn.Content = "复制"; timer.Stop(); };
        timer.Start();
    }
}

/// <summary>
/// 组装复制文本：车架号信息三行 + 分隔线 + 选中分类的配件清单（选「全部」时仅车架号信息）。
/// 空字段自动省略。
/// </summary>
private string? BuildCopyText()
{
    if (_currentVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(_currentVin)) return null;

    var lines = new List<string> { $"车架号:{_currentVin}" };

    // 第二行：品牌系列 + 年款
    var brandSeries = $"{v.Brand}{v.Series}";
    var line2 = string.Join(" ", new[]
        {
            brandSeries,
            string.IsNullOrEmpty(v.YearRange) ? "" : $"年款:{v.YearRange}",
        }.Where(s => !string.IsNullOrEmpty(s)));
    if (line2.Length > 0) lines.Add(line2);

    // 第三行：发动机 / 排量 / 底盘号 / 驱动 / 变速箱
    var line3 = string.Join(" ", new[]
        {
            string.IsNullOrEmpty(v.EngineModel) ? "" : $"发动机:{v.EngineModel}",
            string.IsNullOrEmpty(v.DisplacementWithT) ? "" : $"排量:{v.DisplacementWithT}",
            string.IsNullOrEmpty(v.ChassisCode4) ? "" : $"底盘号:{v.ChassisCode4}",
            string.IsNullOrEmpty(v.DriveMode) ? "" : $"驱动:{v.DriveMode}",
            string.IsNullOrEmpty(v.GearboxType) ? "" : $"变速箱:{v.GearboxType}",
        }.Where(s => !string.IsNullOrEmpty(s)));
    if (line3.Length > 0) lines.Add(line3);

    // 选中具体分类（支持 Shift/Ctrl 多选，非「全部」）时追加分隔线 + 各分类配件清单
    var selectedCats = lstPartCategories.SelectedItems.OfType<VinCategoryNavItem>()
        .Where(i => i.Products.Count > 0 && !i.DisplayName.StartsWith("全部"))
        .ToList();
    if (selectedCats.Count > 0)
    {
        lines.Add("-------------------------------");   // 31 个横杠（原 63 减半）
        for (int i = 0; i < selectedCats.Count; i++)
        {
            var item = selectedCats[i];

            // DisplayName 形如 "半轴 (3/5)"，截掉计数后缀取分类名
            var name = item.DisplayName;
            var idx = name.LastIndexOf(" (");
            if (idx > 0) name = name[..idx];

            lines.Add($"*********{name}*********");
            foreach (var p in item.Products)
            {
                var partLine = string.Join(" ", new[]
                    {
                        p.Model ?? "",
                        p.Name ?? "",
                        p.InstallationLocation ?? "",
                    }.Where(s => !string.IsNullOrEmpty(s)));
                if (partLine.Length > 0) lines.Add(partLine);
            }
            if (i < selectedCats.Count - 1) lines.Add("");   // 分类块之间空行分隔
        }
        lines.Add("");
        lines.Add("『请核实车架号与实车是否一致，适配数据仅供参考，如有差异请及时反馈』");
    }

    return string.Join(Environment.NewLine, lines);
}
```

⚠ `Products` 列表不含小分类标题行，复制输出天然是合并后的分类名 + 纯配件行，无需额外过滤。

---

## 四、蓝色车架号点击复制 + 悬浮气泡

### 4.1 车架号改 Hyperlink（ShowPartListView 内）

```csharp
txtPartListVin.Inlines.Add(new System.Windows.Documents.Run("车架号：") { Foreground = gray });

// 蓝色车架号做成可点击链接：点击复制 VIN 并弹悬浮气泡提示
var vinLink = new System.Windows.Documents.Hyperlink(
    new System.Windows.Documents.Run(_currentVin) { FontWeight = FontWeights.Bold })
{
    Foreground = blue,
    TextDecorations = null,
    Cursor = Cursors.Hand,
};
vinLink.Click += VinLink_Click;
txtPartListVin.Inlines.Add(vinLink);
```

点击只对 VIN 文本生效（"车架号："前缀和后面的品牌信息不受影响）。

### 4.2 点击处理 + Popup 气泡（复用单例，1.5 秒自动关）

```csharp
/// <summary>点击蓝色车架号：复制 17 位 VIN 并弹出"车架号已复制"悬浮气泡</summary>
private void VinLink_Click(object sender, RoutedEventArgs e)
{
    if (string.IsNullOrEmpty(_currentVin)) return;
    WinClipboard.SetText(_currentVin);
    ShowCopyHint(txtPartListVin, "车架号已复制");
    e.Handled = true;
}

/// <summary>悬浮气泡提示（复用单例，1.5 秒自动关闭）</summary>
private System.Windows.Controls.Primitives.Popup? _copyHintPopup;
private System.Windows.Threading.DispatcherTimer? _copyHintTimer;

private void ShowCopyHint(System.Windows.FrameworkElement target, string text)
{
    if (_copyHintPopup == null)
    {
        _copyHintPopup = new System.Windows.Controls.Primitives.Popup
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
            AllowsTransparency = true,
            StaysOpen = true,
        };
        var border = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32)),
            CornerRadius = new System.Windows.CornerRadius(4),
            Padding = new System.Windows.Thickness(12, 6, 12, 6),
        };
        border.Child = new System.Windows.Controls.TextBlock
        {
            Text = text,
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 12,
        };
        _copyHintPopup.Child = border;
        _copyHintTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _copyHintTimer.Tick += (s, ev) =>
        {
            _copyHintTimer!.Stop();
            _copyHintPopup!.IsOpen = false;
        };
    }

    _copyHintPopup.PlacementTarget = target;
    _copyHintPopup.IsOpen = false;
    _copyHintPopup.IsOpen = true;
    _copyHintTimer!.Stop();
    _copyHintTimer.Start();
}
```

---

## 五、移植注意事项汇总

1. **分类合并是纯展示层**：在分页合并完成后、本地匹配前调用 `MergeDisplayCategories`；确认目标项目 `Products` 列表语义（统计/复制/匹配都基于它，保持纯净）。
2. **品牌路由 return sourceName 陷阱**：非对应品牌必须显式 `return sourceName`，掉到字典兜底会被错误合并。
3. **多选 ListBox 严禁 `SelectedItem =` 赋值**（清空其他选中项）；修改 `SelectedItems` 延迟到 `DispatcherPriority.Background`。
4. **XAML 触发器切换外观**：要切换的属性（Background/Padding 等）必须放 Style Setter，写成本地属性会压过触发器。
5. **复制必须走裸 Win32**：客户机装 MacDock/GameViewer 等剪贴板监听软件时，OLE `Clipboard.SetDataObject` 100% 失败，裸 user32 100% 成功。
6. **数据源分类是动态的**：318car 分类/品牌直出接口数据，代码不写死分类清单；新分类（如四川减震器/日昭品牌）受**账号授权**影响，授权后无需改码自动生效。
