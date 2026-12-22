# 快速入门

[English](../getting-started.md) | 简体中文

本指南介绍如何安装 `BetterRulesEngine` NuGet 包、传入规则参数、读取评估结果，以及如何在应用中正确管理引擎的生命周期。

## 安装与支持的框架

通过 .NET CLI 安装：

```bash
dotnet add package BetterRulesEngine
```

或在 `.csproj` 中添加 `PackageReference`：

```xml
<PackageReference Include="BetterRulesEngine" Version="0.2.1" />
```

`BetterRulesEngine` 同时面向 **`netstandard2.0`** 与 **`netstandard2.1`**，支持：

- .NET 8、.NET 9、.NET 10+
- .NET Core 2.0+
- .NET Framework 4.6.1+（包括 4.8）

依赖极为精简，仅包含 `System.Linq.Dynamic.Core` 与 `System.Text.Json`。

## 选择合适的入口类型

BetterRulesEngine 提供了三个主要入口，可按规则的组织形态选用：

| 类型 | 适用场景 |
|---|---|
| `RuleSet` | 平铺的规则列表（如从数据库表或后台规则编辑器加载），无需工作流命名与注入。 |
| `RuleEngine` | 管理一个或多个命名工作流 `Workflow`（来自 JSON 或 C#），支持工作流注入、动作、单表达式评估与模板格式化。 |
| `DecisionTable` | 表格型的条件与输出 —— 既可独立运行（`table.Evaluate(...)`），也可放入 `Workflow.DecisionTable`（`engine.EvaluateTable(...)`）。 |

## 编写你的第一批规则

### 使用 `RuleSet`

```csharp
using BetterRulesEngine;

public record Order(string Number, decimal Total, string Country, bool IsVip);

var rules = new RuleSet(new[]
{
    new Rule("VipFreeShipping", "order.IsVip && order.Total >= 50m")
    {
        Message = "Order {order.Number} qualifies for VIP free shipping",
        Output = "0m",
    },
    new Rule("HighValueReview", "order.Total > 5000m")
    {
        Guard = "order.Country != \"INTERNAL\"",
        Message = "Order {order.Number} ({order.Total:C}) requires manual review",
    },
});

var order = new Order("ORD-1042", 120m, "US", IsVip: true);
var result = rules.Evaluate(("order", order)).ThrowIfErrors();

foreach (var hit in result.Passed)
{
    Console.WriteLine($"{hit.RuleName}: {hit.Message}");
}
```

### 使用 `RuleEngine`

```csharp
var json = """
[
  {
    "WorkflowName": "Discount",
    "Rules": [
      {
        "RuleName": "BigOrder",
        "Expression": "order.Total >= 500m",
        "Output": "order.Total * 0.10m",
        "Message": "10% discount on {order.Number}"
      }
    ]
  }
]
""";

var engine = RuleEngine.FromJson(json);

// 同步评估（执行规则、Message 与 Output，不执行 Actions）：
var evalResult = engine.Evaluate("Discount", ("order", order));

// 异步评估（执行规则以及 OnSuccess / OnFailure 动作）：
var execResult = await engine.ExecuteAsync("Discount", ("order", order));
```

## 传入参数（`RuleInput`）

规则按名称引用输入参数。`RuleInput` 支持多种便捷传参方式：

```csharp
// 1. 命名元组（隐式转换为 RuleInput）
engine.Evaluate("Discount", ("order", order), ("limit", 1000m));

// 2. 显式构造 RuleInput
engine.Evaluate("Discount", new RuleInput("order", order));

// 3. 固定静态类型 —— 当值可能为 null 或具体实现类型不固定时非常重要
engine.Evaluate("Discount",
    RuleInput.Of<Customer?>("customer", maybeNullCustomer),
    RuleInput.Of<IReadOnlyList<OrderLine>>("lines", lines));

// 4. 使用运行时类型；值为 null 时使用静态类型（与 RuleParameter.Create 一致）
engine.Evaluate("Discount", RuleInput.Create("customer", maybeNullCustomer));

// 5. 位置参数（自动命名为 input1、input2...，兼容 microsoft/RulesEngine）
engine.Evaluate("LegacyWorkflow", RuleInput.Positional(customer, order));

// 6. 字典 / 键值对集合
var map = new Dictionary<string, object?> { ["order"] = order, ["limit"] = 1000m };
engine.Evaluate("Discount", RuleInput.From(map));
```

### 为什么 `RuleInput.Of<T>` 很重要

引擎会按照“输入名称 + 输入类型”的组合缓存编译后的执行计划。默认情况下，`("order", order)` 使用 `order` 的运行时类型。

在以下两种场景中，建议显式使用 `RuleInput.Of<T>(name, value)`：

1. **值可能为 `null`** —— 若直接传 `null`，其类型会退化为 `object`，导致表达式中的成员访问（如 `customer.Tier`）无法编译。
2. **运行时具体类型不固定** —— 例如某次传 `List<Line>`、下次传 `Line[]`、再下次传 LINQ 迭代器。将类型固定为 `IEnumerable<Line>` 或 `IReadOnlyList<Line>` 可避免为每种具体类型重复编译工作流。

> 注意：`RuleInput.Of<T>` 始终以静态类型 `T` 暴露给表达式（即使运行时对象是 `T` 的派生类型）。

如果值可能为 `null`，**同时**表达式又需要访问其派生运行时类型的成员，请改用 `RuleInput.Create(name, value)`：值非空时暴露运行时类型，仅在值为 `null` 时使用 `T`。请注意：

- 每种具体类型都会触发一次重新编译，因此对于集合等具体类型不固定的值，请优先使用 `RuleInput.Of<T>`。
- 值为 `null` 时只能得知类型 `T`。此时若表达式使用了仅派生类型才有的成员，即使前面写了判空也无法编译。

### 处理 `DataTable`、`DataRow`、字典与 `ExpandoObject`

> 请优先使用强类型输入。无类型的值可能在不报错的情况下得到错误结果，详见[已知限制与设计取舍](validation-and-tooling.md#已知限制与设计取舍)。

- **`ExpandoObject`** 开箱即用，属性会自动适配为强类型成员。但如果不同数据行里为 `null` 的列组合各不相同，每种组合都会生成不同的动态类型并触发重新编译。
- **`RowSchema`** 专门解决 `DataRow` 和 `IDictionary<string, object?>` 的这个问题：只需定义一次列名与列类型即可：

```csharp
// 定义一次并复用（线程安全）
var schema = new RowSchema(
    ("Number", typeof(string)),
    ("Total", typeof(decimal?)), // 可空列请使用 Nullable<T>
    ("Country", typeof(string)));

// 或直接从 DataTable 推断（AllowDBNull 为 true 的值类型列会自动转为 Nullable<T>）
var tableSchema = RowSchema.FromTable(dataTable);

// 若 AllowDBNull 不可信（临时 SQL、CSV 导入、透视表等），可将所有列都视为可空
var lenientSchema = RowSchema.FromTable(dataTable, allColumnsNullable: true);

// 无需运行时数据即可静态校验
var errors = rules.Validate(schema.InputType("order"));

// 评估 DataRow 或 Dictionary<string, object?>
var dict = new Dictionary<string, object?> { ["Number"] = "ORD-1", ["Total"] = 250m, ["Country"] = "DE" };
var result = rules.Evaluate(schema.Input("order", dict));
var rowResult = rules.Evaluate(tableSchema.Input("order", dataRow));
```

`RowSchema` 会自动转换兼容的列值（例如按 `CultureInfo.InvariantCulture` 进行字符串到枚举或数值转换），忽略 Schema 之外的多余列；若非空列缺失或值为 `DBNull`，则会抛出 `ArgumentException`。

如果无法预先得知有哪些列（临时 SQL、数据导入、透视表等），可以让引擎直接从每行所属的表中读取列信息：

```csharp
var options = new RuleEngineOptions().AddDataRowAdapter();
var rules = new RuleSet(new[] { new Rule("Large", "order.Total > 100") }, options);

var result = rules.Evaluate(("order", dataRow));
var errors = rules.Validate(RowSchema.FromTable(dataTable, allColumnsNullable: true).InputType("order"));
```

- 列相同的表共用已编译的规则；列或列的顺序不同时会重新编译。
- 无论 `AllowDBNull` 如何设置，所有列都可以为 `null`。对于 `bool` 列，请写成 `order.OnHold == true`。
- 这些行不再支持 `order["Total"]`，请写成 `order.Total`。
- 只转换直接作为输入传入的 `DataRow`，不转换 `DataTable` 或行的列表。

## 读取评估结果

`Evaluate` 与 `ExecuteAsync` 返回 `WorkflowResult`（实现了 `IReadOnlyList<RuleResult>`，按规则定义顺序排列）：

```csharp
var result = engine.Evaluate("Discount", ("order", order));

// 若任意层级（规则、子规则、Message、Output 或动作）发生错误，则抛出 AggregateException
result.ThrowIfErrors();

// 快捷判断
bool any = result.AnyPassed;
bool all = result.AllPassed;
RuleResult? first = result.FirstPassed;

// 按名称查找顶层规则结果
RuleResult vip = result["VipFreeShipping"];

// 按状态筛选
foreach (var r in result.Passed) { /* Status == RuleStatus.Passed */ }
foreach (var r in result.Failed) { /* Status == RuleStatus.Failed（不含 Skipped 和 Faulted） */ }
foreach (var err in result.Errors) { /* 涵盖规则、子规则、Message、Output 与动作的全部错误 */ }
```

### `RuleStatus` 状态说明

| 状态 | 含义 |
|---|---|
| `RuleStatus.Passed` | 条件求值为 `true`，`IsSuccess` 为 `true`，并计算 `Message` 和 `Output`（如已配置）。 |
| `RuleStatus.Failed` | 条件正常求值为 `false`，并填充 `ErrorMessage`（如已配置）。 |
| `RuleStatus.Skipped` | 规则的 `Guard` 求值为 `false`，主条件不会被执行；不会出现在 `result.Failed` 中。 |
| `RuleStatus.Faulted` | 规则定义无效（配合 `InvalidRuleMode.Fault`），或编译/运行时求值异常，详情见 `result.Exception`。 |

如果计算规则的 `Message`、`Output` 或执行动作（`OnSuccess` 或 `OnFailure`）时发生异常，该异常会记录在 `result.OutputException` 中（同时出现在 `result.Errors` 中，且 `RuleError.IsOutputError == true`）。

## 生命周期、线程安全与依赖注入

`RuleEngine` 与 `RuleSet` 都是**线程安全**的，并会在内部缓存已编译的表达式委托。如果每次 HTTP 请求都重新创建 `RuleEngine`，会导致表达式反复解析与编译。

输入对象由你的应用负责：[规则运行期间请勿修改它们](validation-and-tooling.md#已知限制与设计取舍)。

**请务必创建一次引擎实例并长期复用。**

### ASP.NET Core / `Microsoft.Extensions.DependencyInjection`

```csharp
builder.Services.AddSingleton(sp =>
{
    var json = File.ReadAllText("rules/discounts.json");
    var options = new RuleEngineOptions()
        .AddTypes(typeof(Regex));

    var engine = RuleEngine.FromJson(json, options);

    // 可选：在应用启动时完成校验并预热编译缓存
    var errors = engine.Validate("Discount", RuleInput.OfType("order", typeof(Order)));
    if (errors.Count > 0)
    {
        throw new InvalidOperationException(
            "Invalid discount rules:\n" + string.Join("\n", errors.Select(e => e.Message)));
    }

    return engine;
});
```

### 运行时热更新工作流

你可以在服务运行期间安全地新增、替换或移除工作流 —— 内部工作流字典会原子替换，正在进行中的评估仍会基于旧快照一致完成：

```csharp
// 新增工作流（若同名工作流已存在则抛出异常）
engine.AddWorkflow(Workflow.ParseJson(newWorkflowJson));

// 原子新增或替换现有工作流
engine.AddOrUpdateWorkflow(Workflow.ParseJson(updatedWorkflowJson));

// 查询与移除
bool exists = engine.ContainsWorkflow("Discount");
IReadOnlyCollection<string> names = engine.WorkflowNames;
engine.RemoveWorkflow("Discount");
engine.ClearWorkflows();
```

## 下一步

- [工作流、规则与表达式](workflows-and-rules.md) —— 深入了解 `HitPolicy`、`Guard`、`Message`、`Output`、嵌套规则、参数与工作流注入。
- [决策表](decision-tables.md) —— 用表格方式清晰表达多条件业务规则。
- [动作与扩展机制](actions-and-extensibility.md) —— 编写自定义动作、表达式语言与输入适配器。
- [校验、规则编辑器与生产实践](validation-and-tooling.md) —— 无数据静态校验、定位表达式失败原因、容错加载无效规则、JSON Schema、监控指标与安全实践。
