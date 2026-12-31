# 校验、规则编辑器与生产实践

[English](../validation-and-tooling.md) | 简体中文

本指南介绍如何构建友好的规则编辑体验（静态校验、错误位置与拼写建议、字段依赖分析、JSON Schema），以及如何在生产环境中稳定运行 BetterRulesEngine（可观测性、取消控制、缓存、启动预热与安全模型）。

## 无需运行时数据的静态校验

在应用启动时、CI 流水线中或规则管理后台保存前，你可以仅传入类型信息（无需真实数据实例）完成全量校验：

```csharp
var errors = engine.Validate(
    "Discount",
    RuleInput.OfType("customer", typeof(Customer)),
    RuleInput.OfType("order", typeof(Order)));

if (errors.Count > 0)
{
    foreach (var error in errors)
    {
        Console.WriteLine($"[{error.RuleName}] {error.Message}");
    }
}
```

`Validate` 会检查：
- `GlobalParams` 与 `LocalParams`
- 每条规则的 `Guard`、`Expression`、`Message`、`Output` 以及所有嵌套子规则
- 内置动作与实现了 `Validate(ActionValidationContext)` 的自定义 `IRuleAction`
- `DecisionTable` 的每个输入列、`When` 条件单元格与 `Then` 输出单元格（以 `DecisionCellException` 返回）。如需查找空缺、重叠与无法到达的行，请使用 [`AnalyzeTable`](decision-tables.md#查找空缺重叠与无法到达的行)

对于 `DataTable` / 字典输入，传入 `RowSchema.InputType("order")` 即可（使用 `AddDataRowAdapter()` 时传入 `RowSchema.FromTable(dataTable, allColumnsNullable: true).InputType("order")`）。

## 构建规则编辑器

### 实时检查单条表达式（含位置与拼写建议）

使用 `CheckExpression<T>` 在用户输入表达式时提供即时校验反馈：

```csharp
RuleExpressionException? error = engine.CheckExpression<bool>(
    "order.Totl > 100",
    RuleInput.OfType("order", typeof(Order)));

if (error != null)
{
    Console.WriteLine(error.Message);
    // Exception while parsing expression `order.Totl > 100` - No property or field 'Totl' exists in type 'Order' (at position 6). Did you mean `Total`?

    int? pos = error.Position;             // 6（表达式内从 0 开始的字符索引）
    string? suggestion = error.Suggestion; // "Total"
}
```

表达式合法时，`CheckExpression<T>` 返回 `null`。

有时问题不在于名称拼写，而是 `.` 或 `[ ]` 不适用于该值，此时 `error.Hint` 会说明应该怎么写。提示同时包含在错误信息中，`DecisionCellException` 也提供该属性：

| 表达式 | `Hint` |
|---|---|
| `order.Lines.Sku == "A"` | `order.Lines` is a list. Use `order.Lines[0].Sku` for its first item, or `order.Lines.Any(x => x.Sku == ...)` to look for one that matches. |
| `order["Total"] > 1` | Use `order.Total`. |
| `order.Tags[region] == "EU"` | A key that is text needs quotes: `order.Tags["region"]`. |
| `order.ShippedAt.Year > 2020` | `order.ShippedAt` may be null. Check `order.ShippedAt != null`, then use `order.ShippedAt.Value.Year`. |
| `row["Total"] > 1`（`row` 为 `Dictionary<string, object>`） | The type of `row["Total"]` is not known in advance. Convert it first: `int(row["Total"])`. |

自定义表达式语言可以在抛出的 `ExpressionParseException` 上设置 `Hint`。

### 依赖与影响分析（`GetRuleReferences` / `GetExpressionReferences`）

无需运行规则，即可列出表达式或工作流实际读取了哪些输入和属性路径 —— 覆盖 Lambda 内部路径（如 `order.Lines.Any(l => l.Sku == "A")`）、`GlobalParams`、`LocalParams`、`Message`、`Output`、`ErrorMessage`、决策表单元格以及实现了 `Validate` 的动作：

```csharp
// 分析单个表达式
ExpressionReferences exprRefs = engine.GetExpressionReferences(
    "order.Lines.Any(l => l.Sku == \"ABC\") && customer.Tier == \"Gold\"",
    RuleInput.OfType("order", typeof(Order)),
    RuleInput.OfType("customer", typeof(Customer)));

// exprRefs.Inputs  -> ["customer", "order"]
// exprRefs.Members -> ["customer.Tier", "order.Lines", "order.Lines.Sku"]

// 分析整个工作流（或 RuleSet）
IReadOnlyList<RuleReferences> workflowRefs = engine.GetRuleReferences(
    "Discount",
    RuleInput.OfType("order", typeof(Order)),
    RuleInput.OfType("customer", typeof(Customer)));

foreach (var ruleRef in workflowRefs)
{
    Console.WriteLine($"{ruleRef.RuleName}: reads {string.Join(", ", ruleRef.Members)}");
    // ruleRef.Errors 包含该规则中无法解析的表达式错误
}
```

典型应用场景：
- 重命名或下线领域模型字段前，快速定位受影响的规则
- 按规则实际引用的字段裁剪数据库查询列（投影优化）
- 审计业务规则对各数据字段的依赖关系

### 编辑器 JSON Schema 补全与校验

NuGet 包内自带 `schema/workflow.schema.json`（仓库路径：[`schema/workflow.schema.json`](../../schema/workflow.schema.json)），覆盖单个工作流、工作流数组、规则、守卫、消息模板、动作以及决策表。

在 **VS Code** 的 `.vscode/settings.json` 中关联规则文件：

```json
{
  "json.schemas": [
    {
      "fileMatch": ["rules/**/*.json"],
      "url": "https://raw.githubusercontent.com/whynpc9/BetterRulesEngine/main/schema/workflow.schema.json"
    }
  ]
}
```

或直接在单个工作流 JSON 文件顶部声明 `$schema`：

```json
{
  "$schema": "https://raw.githubusercontent.com/whynpc9/BetterRulesEngine/main/schema/workflow.schema.json",
  "WorkflowName": "Shipping",
  "Rules": []
}
```

> 说明：JSON Schema 校验要求使用文档中的 PascalCase 属性名，而 `RuleEngine` 运行时解析 JSON 本身不区分大小写。

## 可观测性（`IRuleObserver`）

通过 `RuleEngineOptions.AddObserver` 注册一个或多个 `IRuleObserver`，即可为每条顶层规则评估和每次动作执行采集指标、结构化日志或链路追踪。未注册观察者时不会记录时间戳，无额外开销。

```csharp
using System.Diagnostics.Metrics;
using BetterRulesEngine;

public sealed class RuleMetricsObserver : IRuleObserver
{
    private readonly Histogram<double> _ruleDuration;
    private readonly Histogram<double> _actionDuration;

    public RuleMetricsObserver(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create("BetterRulesEngine");
        _ruleDuration = meter.CreateHistogram<double>("rules.evaluation.duration", "ms");
        _actionDuration = meter.CreateHistogram<double>("rules.action.duration", "ms");
    }

    public void OnRuleEvaluated(RuleEvent e)
    {
        _ruleDuration.Record(e.Duration.TotalMilliseconds,
            new("workflow", e.WorkflowName),
            new("rule", e.Result.RuleName),
            new("status", e.Result.Status.ToString()));
    }

    public void OnActionExecuted(RuleEvent e)
    {
        _actionDuration.Record(e.Duration.TotalMilliseconds,
            new("workflow", e.WorkflowName),
            new("rule", e.Result.RuleName),
            new("error", e.Exception != null));
    }
}

var options = new RuleEngineOptions()
    .AddObserver(new RuleMetricsObserver(meterFactory));
```

`IRuleObserver` 关键行为：
- `OnRuleEvaluated` 会在每条**顶层规则**评估完成后触发（子规则结果位于 `e.Result.Children`）。若启用了 `ThrowOnError = true` 且规则抛异常中止，则不会触发。
- `OnActionExecuted` 会在顶层规则与子规则的每一次动作执行结束后触发。
- 首次遇到新输入类型时，`e.Duration` 包含表达式编译耗时。
- 观察者在规则评估线程上同步调用，因此实现必须轻量、线程安全且避免抛出异常。
- 在 `.NET Framework`（`netstandard2.0`）上，`OnRuleEvaluated` 和 `OnActionExecuted` 均需显式实现（不需要的留空即可）。

## 取消支持（`CancellationToken`）

`Evaluate`、`EvaluateTable`、`ExecuteAsync` 与 `ExecuteRuleAsync` 均支持传入 `CancellationToken`：

```csharp
var result = await engine.ExecuteAsync(
    "Discount",
    new RuleInput[] { ("order", order), ("customer", customer) },
    cancellationToken);
```

- 引擎会在每条规则（或决策表每一行）以及每个动作执行前检查取消状态，并将令牌传入 `ActionContext.CancellationToken`。
- 已经在 CPU 上运行中的单个表达式无法在其执行中途被打断。

## 错误处理模式

BetterRulesEngine 提供两种错误处理方式：

1. **结果收集模式 *（默认，`ThrowOnError = false`）*：**
   - 编译或运行时出错的规则会返回 `RuleStatus.Faulted`，异常保存在 `RuleResult.Exception`。
   - 工作流中的其余规则会继续评估。
   - 可检查 `result.Errors` 或调用 `result.ThrowIfErrors()`，在任意层级（含消息模板、输出表达式和动作）出错时统一抛出 `AggregateException`。

2. **快速失败模式（`ThrowOnError = true`）：**
   - 当某条规则无法编译或评估异常时立即抛出 `RuleException`。
   - 注意：动作执行中的异常始终记录在 `RuleResult.OutputException`（以及 `result.Errors`）中。

## 加载可能无效的规则

默认情况下，只要有一条规则的定义无效（缺少表达式、名称重复，或使用了未知的操作符、动作或表达式语言），与它一起添加的所有内容都不会被加载。如果规则来自由用户编辑的数据库，您可能更希望加载其余规则：

```csharp
var options = new RuleEngineOptions { InvalidRules = InvalidRuleMode.Fault };
var rules = new RuleSet(rows.Select(ToRule), options);

foreach (RuleLoadError error in rules.LoadErrors) // 工作流请使用 engine.GetLoadErrors("Discount")
{
    logger.LogWarning("{Error}", error); // error.Rule 是传入的 Rule 对象，error.Errors 是问题列表
}
```

- 无效规则不会被丢弃。与表达式无法编译的规则一样，它每次评估时都返回 `Faulted`。因此 `result.Passed` 只包含有效规则，[`HitPolicy.First`](workflows-and-rules.md#命中首条即停止hitpolicy) 也不会悄悄选中它下方的规则。
- 因此，当评估到该规则时，`result.ThrowIfErrors()` 和 `ThrowOnError = true` 会抛出异常。
- 名称相同的规则只保留第一条，后面的均视为无效，即使第一条本身存在其他问题。因注入工作流而重复的名称也是如此。
- 无效的子规则只会使自身出错，不影响整个规则组。
- `LoadErrors` 不包含表达式错误，因为检查表达式需要输入类型。`Validate` 会同时报告两者。
- 工作流自身的问题、格式错误的 JSON，以及 `DecisionTable` 的所有问题仍会抛出异常。

## 定位表达式的失败原因

当一个很长的条件中某处为 `null` 时，错误信息会指出具体是哪一部分为 null；如果发生在 Lambda 内部，还会指出是列表中的哪一项：

```text
Error while executing rule : Region - `order.Customer.Address` is null, so `.Country` cannot be read.
Error while executing rule : Gifts - `l.Sku` is null for l = order.Lines[3], so `.StartsWith("G")` cannot be called.
Error in global params for rule `Rate` - param `share`: `100 / order.Quantity` failed: Attempted to divide by zero.
Row 2 `Bulky`, input `order.Number`, cell `_.StartsWith("X")`: `order.Number` is null, so `.StartsWith("X")` cannot be called.
```

同样的信息也可以通过属性读取：

```csharp
var error = (RuleException)result["Gifts"].Exception!; // 消息、输出或动作出错时请使用 OutputException

string? expression = error.Expression;      // 出错的表达式：条件、守卫、参数、输出或消息中的某一段
string? reason = error.Failure?.Message;    // `l.Sku` is null for l = order.Lines[3], so `.StartsWith("G")` cannot be called.
string? part = error.Failure?.Part;         // l.Sku.StartsWith("G")
var values = error.Failure?.Values;         // l.Sku: null，l: 对应的订单行
Exception? original = error.InnerException; // NullReferenceException
```

`EvaluateExpression`、`Compile` 返回的委托、`Format`（包括 `RuleEngine`、`RuleResult` 与 `ActionContext` 上的方法）以及 `RuleResult.Evaluate<T>` 抛出的 `RuleException` 同样包含 `Failure`。

- **不出错就没有开销。** 只有在表达式失败后，引擎才会逐步重新评估一次该表达式，因此**其中调用的方法会再次执行**。与不提供解释相比，一次失败的耗时大约翻倍。
- **不做猜测。** 如果第二次评估没有以同样的方式失败，`Failure` 为 `null`，错误信息沿用原始异常的内容。含有赋值或循环的自定义语言，以及因超时或取消而失败的表达式也是如此。
- **解释中不含数据。** 它只说明读取了什么，不会附带具体的值。`Failure.Values` 保存的是数据本身，写入日志前请谨慎处理。
- 将 `RuleEngineOptions.ExplainErrors` 设为 `false` 可关闭此功能。此后无论表达式是否失败，每个方法都只会按表达式本身的写法被调用。如果方法有副作用或开销很大，请选择关闭。
- **只重新执行失败的部分。** 被跳过或未执行到的规则、守卫与参数，绝不会为了生成解释而执行。

即使没有失败，也不能保证表达式中的方法只被调用一次：决策表中的区间单元格（如 `[1..10)`）会读取两次输入列。规则中使用的方法最好没有副作用。

## 启动预热与缓存最佳实践

- **复用 `RuleEngine` / `RuleSet`：** 将其注册为单例或长期缓存实例，避免按请求反复创建。
- **应用启动时预热：** 在启动阶段调用 `engine.Validate(workflow, RuleInput.OfType(...))`。编译生成的委托会直接留在缓存中，且大型工作流会自动多线程并行编译（除非替换了自定义 `ExpressionCompiler`）。
- **避免输入类型引起的缓存抖动：**
  - 当输入可能为 `null` 或具体集合类型不固定（`List<T>`、`T[]`、LINQ 迭代器）时，使用 `RuleInput.Of<T>` 固定静态类型。
  - 对于含可空列的 `DataRow` 和字典，优先使用 `RowSchema` 替代 `ExpandoObject`。如果无法预先得知 `DataRow` 有哪些列，`AddDataRowAdapter()` 也会在列相同的表之间共享编译计划。
- **有界缓存：** `RuleEngineOptions.MaxCachedExpressions`（默认 `4096`）用于限制单个引擎中临时表达式和不同输入形状的缓存上限，防止动态生成表达式无限消耗内存。

## 在规则运行期间更改工作流

`AddWorkflow`、`AddOrUpdateWorkflow`、`RemoveWorkflow` 与 `ClearWorkflows` 可以随时安全调用，并且每次调用都整体生效。一次执行始终使用它开始时的定义，包括被注入的工作流以及通过 `EvaluateRule` 链式调用的规则；下一次执行才会使用新的定义。

有两种情况不在此保证范围内：自定义动作通过 `context.Engine` 发起的调用，以及您自己发起的、彼此相关的多次调用。如果它们需要同一份定义，或者您希望在新定义投入使用前先进行校验，请构建一个新引擎再整体替换：

```csharp
var next = RuleEngine.FromJson(json, options);
var errors = next.Validate("Discount", RuleInput.OfType("order", typeof(Order))); // 同时完成预热
if (errors.Count == 0) _engine = next; // volatile 字段；调用方每次请求只读取一次
```

## 已知限制与设计取舍

**请避免在表达式中使用无类型的值**（`object`、`Dictionary<string, object>`、`ExpandoObject`）。与 `microsoft/RulesEngine` 一样，某些误用不会报错，而是得到错误的结果：

| 表达式 | 结果 |
|---|---|
| `row["Name"] == "abc"`（`row` 为 `Dictionary<string, object>`） | 即使文本相同也可能为 `false`：静态类型为 `object` 的值按引用比较。`string(row["Name"]) == "abc"` 才会比较文本。 |
| `order.Totl == null`（`ExpandoObject` 中实际的成员是 `Total`） | `true`：拼写错误的成员为 `null`。 |

这是有意的设计取舍。表达式在编译时就绑定到已知的类型，因此运行速度快，`Validate` 也能在没有数据的情况下发现错误；无类型的值则两者都无法提供。请使用类，或用 [`RowSchema`](getting-started.md#处理-datatabledatarow字典与-expandoobject)（对 `DataRow` 也可用 `AddDataRowAdapter()`）描述数据：前一种错误不会发生，后一种会被报告。

**规则运行期间请勿修改输入**，无论是在其他线程中，还是在表达式调用的方法或属性中。如果 `Any`、`All`、`Count` 或 `Sum`（直接调用或接在 `Where` 之后）正在遍历的 `List<T>` 被修改，.NET Framework 通常会报告 `InvalidOperationException`，而 .NET 5 及更高版本不会察觉（LINQ 自身从 .NET 9 起也大致如此）：新增的元素会被跳过，已移除的元素可能为 `null`，也可能仍是原来的值。对于缓存等共享对象，请整体替换而不是就地修改，或传入副本。

## 安全与信任模型

**规则编写者必须是受信任的。**

BetterRulesEngine 会将表达式直接编译为 CLR 委托并执行：
- 表达式可以调用输入对象、`AddTypes` 注册的类型、标注了 `[DynamicLinqType]` 的类型以及 `Math` 等基础类型上的公开方法（包括可能产生副作用的方法）。
- 引擎不对表达式的 CPU 执行时间或内存占用进行沙箱隔离。
- **切勿直接运行不可信终端用户编写的规则。**

内置防护与加固建议：
- **收敛可调用类型：** 将 `AutoRegisterInputTypes` 设为 `false`，这样表达式只能调用通过 `AddTypes(...)` 显式注册类型的静态方法/构造函数（注意：输入对象自身的实例方法仍可被调用）。
- **传入精简的只读 DTO：** 向规则传入专门的只读 DTO / `record`，不要直接传入挂载了服务、`DbContext` 或修改方法的领域实体。
- **禁止反射：** 对于 `order.GetType()` 这样的类型对象，表达式只能读取 `Name`、`FullName` 与 `Namespace`、进行相等比较以及调用 `ToString()`。其他用法都会被拒绝，否则表达式可以由此访问所有已加载的类型及其方法。对于无类型的值，该检查在规则运行时进行，`Validate` 不会报告。如需放开，请设置 `AllowReflection = true`。您自己的方法始终可以使用反射，因此请勿注册按名称加载类型或调用方法的方法。
- **字典只读保护：** 表达式中对字典的修改调用（如 `Remove`、`TryAdd`）会被自动拒绝。
- **嵌套深度限制：** 超过 128 层嵌套的表达式会被拒绝，避免引发进程级 `StackOverflowException`。
- **动作递归限制：** `EvaluateRule` 链式调用深度限制为 64 层。
