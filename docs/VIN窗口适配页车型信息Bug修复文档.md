# VIN 查询窗口 Bug 修复文档（适配页车型信息）

> 来源项目：QP11（2026-12-08 修复，未随 v2.2.57 发版，随下次发版提交）
> 适用：其他项目中存在相同结构的 VIN 查询窗口（聊天式结果流 + 配件适配列表页）

本次修复两个 bug，都在"配件适配列表页顶部的车架号/车型信息"区域：

| # | Bug 现象 | 根因 |
|---|---|---|
| 1 | 切换车架号后，适配页上的车型信息还是上一个车架号的 | 顶部信息取全局"最后一次查询"字段，而不是当前展示列表的归属车架号 |
| 2 | 车型是 Aion S PLUS，适配页/复制出来的却只有 Aion | 车型展示与复制用的是「品牌+系列」字段，漏掉了「车型(Models)」字段，且系列与车型并存时出现重复 |

两个 bug 的修复都集中在 `ShowPartListView`（打开适配列表页的入口），互相配合，建议一起移植。

---

## Bug 1：切换车架号后适配页车型信息还是上一个车架号的

### 1.1 根因

适配页顶部车型信息从**全局字段** `_currentVin / _currentVehicleInfo`（最后一次查询的车架号）取值，但适配页有两种打开方式，其中一种的"列表内容"和这个字段**不归属同一辆车**：

```
查询车架号 A → 再查 B → 返回聊天流 → 点击 A 的历史结果气泡打开适配页
    → 列表是 A 的配件，顶部车型信息却是 B 的（_currentVin 最后赋值为 B）
```

另一个触发场景：查询 A 后做**关键词搜索**，切页时机在 `_currentVin = null` 清空之前，旧车架号信息挂在关键词搜索结果上。

### 1.2 修复思路

顶部信息必须跟随"当前展示的适配列表"的归属：

- 每条结果消息（`VinChatMessage`）创建时就记录了自带的 `Vin` / `VehicleInfo`——点历史气泡时用**消息自带的**归属
- 查询后自动切页时用 `_currentVin / _currentVehicleInfo`（此时就是最新查询）
- 新增 `_displayedVin / _displayedVehicleInfo` 字段记录适配页当前展示的车架号——**点击车架号复制、复制按钮**都改用它（页面上显示的是谁就复制谁）

### 1.3 代码修改

**① ShowPartListView 改为参数传入归属**（原来无参取全局字段）：

```csharp
private void ShowPartListView(List<VinPartCategoryGroup> categories, string? vin, VinDecodeResult? vehicleInfo)
{
    _currentPartCategories = categories;
    _isShowingPartList = true;
    _displayedVin = vin;
    _displayedVehicleInfo = vehicleInfo;

    // 顶部完整车架号信息两行（仅 VIN 查询结果时有；编号搜索时 vin 为空则隐藏）
    txtPartListVin.Inlines.Clear();
    txtPartListVehicle.Inlines.Clear();
    if (!string.IsNullOrEmpty(vin))
    {
        // ……原顶部信息构造逻辑，把内部的 _currentVin 换成 vin、_currentVehicleInfo 换成 vehicleInfo……
        txtPartListVin.Visibility = Visibility.Visible;
    }
    else
    {
        txtPartListVin.Visibility = Visibility.Collapsed;
        txtPartListVehicle.Visibility = Visibility.Collapsed;
    }

    // 复制按钮仅在 VIN 查询结果页显示（编号搜索无车架号信息可复制）
    btnCopyPartList.Visibility = string.IsNullOrEmpty(vin) ? Visibility.Collapsed : Visibility.Visible;

    // ……分类导航/汇总等原逻辑不变……
}
```

**② 字段声明**（与 `_currentVin` 并列）：

```csharp
// 当前查询状态
private string? _currentVin;
private VinDecodeResult? _currentVehicleInfo;

// 适配页当前展示的车架号/车型（来自对应结果消息，可能与最后一次查询不同——
// 打开历史结果气泡时二者会不一致，复制/点击复制必须用展示值而非最新查询值）
private string? _displayedVin;
private VinDecodeResult? _displayedVehicleInfo;
```

**③ 两个入口按归属传参**：

```csharp
// 入口一：点击聊天流里的结果气泡打开适配页——用消息自带归属
private void BtnPartSummary_Click(object sender, MouseButtonEventArgs e)
{
    if (sender is not FrameworkElement fe) return;
    var msg = fe.DataContext as VinChatMessage;
    if (msg?.PartCategories == null || msg.PartCategories.Count == 0) return;
    ShowPartListView(msg.PartCategories, msg.Vin, msg.VehicleInfo);
}

// 入口二：查询结束后停留在旧适配页时自动切换——用最新查询归属
private void SyncPartListViewAfterQuery(List<VinPartCategoryGroup>? categories)
{
    if (!_isShowingPartList) return;
    BackToChatView();
    if (categories != null && categories.Count > 0)
        ShowPartListView(categories, _currentVin, _currentVehicleInfo);
}
```

**④ 关键词搜索：清空时机提前到切页之前**（原代码在切页后才清空，导致旧车架号信息挂在搜索结果上）：

```csharp
// QueryByKeywordAsync 中，在添加结果消息 / SyncPartListViewAfterQuery 之前：
await _localMatchService.EnrichWithLocalDataAsync(allCategories.SelectMany(c => c.Products), null);

// 编号搜索不依赖车架号，先清空再切页，避免适配页顶部残留上一个车架号的车型信息
_currentVin = null;
_currentVehicleInfo = null;

Messages.Add(new VinChatMessage { IsUser = false, SearchKeyword = keyword, PartCategories = allCategories });
SyncPartListViewAfterQuery(allCategories);
// ……（原来"_currentVin = null"写在方法末尾，必须移到此处）
```

**⑤ 复制相关的两处改用 `_displayedVin`**（否则打开旧消息适配页时复制的是最后一次查询的车架号）：

```csharp
// 点击蓝色车架号复制
private void VinLink_Click(object sender, RoutedEventArgs e)
{
    if (string.IsNullOrEmpty(_displayedVin)) return;
    WinClipboard.SetText(_displayedVin);
    ShowCopyHint(txtPartListVin, "车架号已复制");
    e.Handled = true;
}

// 复制按钮组装文本
private string? BuildCopyText()
{
    if (_displayedVehicleInfo is not VinDecodeResult v || string.IsNullOrEmpty(_displayedVin)) return null;
    var lines = new List<string> { $"车架号:{_displayedVin}" };
    // ……后续不变……
}
```

---

## Bug 2：车型信息缺失/重复（Aion S PLUS 显示成 Aion）

### 2.1 根因

数据源（318car）的车型字段分三层：`Brand=广汽埃安`、`Series=Aion`、`Models=Aion S PLUS`。而：

- **复制文本第二行**只拼了 `Brand + Series` → "广汽埃安Aion 年款:2022-2023"，丢了 Models 里的 "S PLUS"
- **适配页顶部第一行**把 Brand/Series/Models 三个并列展示 → "广汽埃安  Aion  Aion S PLUS"，Series 和 Models 重复出现

### 2.2 修复思路

统一用一个"完整车型名"组装函数：**车型(Models)已包含系列(Series)开头时只显示车型；车型为空回退系列；车型不含系列时拼接两者**，品牌始终在最前。

### 2.3 代码修改

**① 新增去重组装函数**（VinQueryWindow 内静态方法）：

```csharp
/// <summary>
/// 组装完整车型名：品牌 + 系列/车型去重。车型(Models)已包含系列(Series)时只显示车型，
/// 避免出现「广汽埃安 Aion Aion S PLUS」这类重复；车型为空回退系列。
/// </summary>
private static string BuildVehicleDisplayName(VinDecodeResult v)
{
    var series = v.Series ?? "";
    var models = v.Models ?? "";

    var modelPart = models;
    if (string.IsNullOrEmpty(modelPart))
    {
        modelPart = series;
    }
    else if (!string.IsNullOrEmpty(series) && !models.StartsWith(series, StringComparison.Ordinal))
    {
        modelPart = series + models;
    }

    return $"{v.Brand}{modelPart}";
}
```

**② 复制文本第二行改用它**：

```csharp
// 修复前：brandSeries = $"{v.Brand}{v.Series}";
var line2 = string.Join(" ", new[]
{
    BuildVehicleDisplayName(v),
    string.IsNullOrEmpty(v.YearRange) ? "" : $"年款:{v.YearRange}",
}.Where(s => !string.IsNullOrEmpty(s)));
```

**③ 适配页顶部第一行改用它**（替换原来 Brand/Series/Models 三段并列）：

```csharp
// 修复前：new[] { v.Brand, v.Series, v.Models, 年款... }
var line1 = string.Join("  ", new[] { BuildVehicleDisplayName(v),
        string.IsNullOrEmpty(v.YearRange) ? "" : $"年款: {v.YearRange}" }
    .Where(s => !string.IsNullOrEmpty(s)));
```

### 2.4 修复效果对照

| 数据组合 | 修复前 | 修复后 |
|---|---|---|
| Brand=广汽埃安 Series=Aion Models=Aion S PLUS | 复制:"广汽埃安Aion"；顶部:"广汽埃安 Aion Aion S PLUS" | **广汽埃安Aion S PLUS** |
| Brand=江淮瑞风 Series=瑞风S3 Models=瑞风S3 | 江淮瑞风瑞风S3 | 江淮瑞风瑞风S3（不变） |
| Series=雅绅特 Models=1.4L 豪华型（车型不含系列） | 雅绅特 1.4L 豪华型 | 雅绅特1.4L 豪华型（拼接） |

---

## 移植注意事项

1. **两个 bug 的修复有依赖关系**：Bug 1 把顶部信息改为参数传入后，Bug 2 的 `BuildVehicleDisplayName` 才能在 `ShowPartListView` 里直接使用；建议按本文顺序一起改。
2. **归属原则**：适配页顶部信息、复制输出永远跟随"当前展示的适配列表"的归属，而不是最后一次查询——凡是打开适配列表的入口（历史气泡、查询后自动切页）都要按归属传参。
3. **VinChatMessage 需自带 Vin/VehicleInfo**：结果消息创建时必须记录 `Vin = vin; VehicleInfo = vehicleInfo`（QP11 中 VIN 查询路径已记录；关键词搜索消息两者为空，顶部信息自动隐藏）。
4. **去重规则用 StartsWith 而非相等判断**：车型比系列更细（Aion → Aion S PLUS）和相等（瑞风S3 = 瑞风S3）两种情况都覆盖；大小写敏感按原文比较即可。
5. **复制相关三处要一起换**：顶部显示、复制按钮（BuildCopyText）、点击车架号复制（VinLink_Click）必须同时改用 `_displayedVin`，只改显示不改复制会出现"显示 A 复制 B"。
6. **验证用例**：① 查 A → 查 B → 点 A 的历史气泡，顶部应显示 A；② 用 Aion 车架号查询，适配页顶部和复制文本第二行都应含完整车型 "Aion S PLUS"；③ 关键词搜索结果页顶部无车架号信息、复制按钮隐藏。
