# 决策表（Decision Tables）

[English](../decision-tables.md) | 简体中文

决策表以行和列的形式表达多条件、多输出的业务逻辑，非常适合阶梯定价、运费计算、路由分发、准入矩阵以及由业务人员维护的规则表。

在底层，决策表的每一行都会编译为一条普通规则，因此能够享有与常规工作流完全一致的编译性能、缓存、`GlobalParams` 和静态校验能力。

## 定义决策表

### 在工作流 JSON 中定义

在 `Workflow` 中使用 `DecisionTable`（替代 `Rules`）：

```json
{
  "WorkflowName": "Shipping",
  "GlobalParams": [
    { "Name": "itemCount", "Expression": "order.Lines.Count()" }
  ],
  "DecisionTable": {
    "HitPolicy": "First",
    "Inputs":  ["order.Total", "order.Country", "itemCount"],
    "Outputs": ["Carrier", "Cost"],
    "Rows": [
      { "Name": "Large", "When": [">= 1000", "\"DE\", \"FR\"", ""],         "Then": ["\"Express\"", "0m"] },
      { "Name": "Bulky", "When": ["[100..1000)", "", "> 10"],               "Then": ["\"Freight\"", "order.Total * 0.05m"] },
      { "Name": "North", "When": ["", "_.StartsWith(\"N\")", "1, 2, > 20"], "Then": ["\"Post\"", "9.9m"] },
      { "Name": "Other", "When": ["", "", ""],                              "Then": ["\"Standard\"", "4.9m"] }
    ]
  }
}
```

使用 `RuleEngine.EvaluateTable` 进行评估：

```csharp
var engine = RuleEngine.FromJson(json);

DecisionResult result = engine.EvaluateTable("Shipping", ("order", order));
DecisionHit? hit = result.FirstHit; // 无匹配行时为 null

if (hit != null)
{
    string rowName = hit.Row;                  // 例如 "Bulky"
    int rowNumber = hit.RowNumber;             // 从 1 开始的行号，例如 2
    string carrier = hit.Get<string>("Carrier");
    decimal cost = hit.Get<decimal>("Cost");
}
```

### 在 C# 或独立 JSON 中直接使用

如果只需要一张独立决策表而无需完整的 `RuleEngine`，可以直接构造 `DecisionTable` 或通过 `DecisionTable.FromJson` 加载：

```csharp
var table = new DecisionTable
{
    HitPolicy = HitPolicy.First,
    Inputs = { "order.Total", "order.Country" },
    Outputs = { "Carrier", "Cost" },
    Rows =
    {
        new DecisionRow("FreeEU", new[] { ">= 500m", "\"DE\", \"FR\"" }, new[] { "\"Express\"", "0m" }),
        new DecisionRow("Default", new[] { "-", "-" }, new[] { "\"Standard\"", "9.9m" }),
    },
};

var hit = table.Evaluate(("order", order)).FirstHit;
```

或加载独立的决策表 JSON（根节点直接包含 `HitPolicy`、`Inputs`、`Outputs`、`Rows`）：

```csharp
var table = DecisionTable.FromJson(tableJson);
var result = table.Evaluate(("order", order));
```

> **注意：** 独立 `DecisionTable` 会在首次调用 `Evaluate` 或 `Validate` 时完成编译，之后再修改该对象的属性不会生效。如果需要自定义 `RuleEngineOptions`、`GlobalParams` 或运行时热更新（`AddOrUpdateWorkflow`），请将决策表放入 `RuleEngine` 的 `Workflow.DecisionTable` 中。

## 条件单元格语法（`When`）

每个 `When` 单元格都会与对应位置的 `Inputs` 列表达式进行匹配：

| 单元格写法 | 含义 | 示例 |
|---|---|---|
| 空字符串 `""` 或 `"-"` | 通配 —— 匹配任意值 | `""`、`"-"` |
| 比较运算符（`>`、`>=`、`<`、`<=`、`==`、`!=`、`<>`、`=`） | 将列值与表达式进行比较 | `>= 1000`、`!= "US"` |
| 区间 `[a..b]`、`(a..b)`、`[a..b)`、`(a..b]` | 区间判断；`[`/`]` 为闭区间（含端点），`(`/`)` 为开区间（不含端点） | `[100..1000)`、`(0..10]` |
| 逗号分隔列表 | 命中列表中的**任意一项**即匹配（每项可以是值、比较或区间） | `"DE", "FR"`、`1, 2, > 20`、`[1..5], >= 100` |
| 占位符 `_` | 自定义布尔表达式，`_` 代表当前列的值 | `_.StartsWith("N")`、`_ % 2 == 0` |
| 其他任意表达式 | 相等匹配（`column == (cell)`） | `"DE"`、`42`、`true`、`OrderStatus.Paid` |

### 编写技巧

- **字符串请保留引号。** 单元格本质上是表达式，因此字符串字面量必须带引号（例如 `"DE"`，在 JSON 中写作 `"\"DE\""`）。这样做可以确保拼写错误的标识符（如 `order.Totl`）会被报错，而不会被默默当成字符串处理。
- **自由条件列。** 将某个输入列写成 `"true"`，即可在该列的单元格中编写任意布尔条件，例如 `order.Lines.Any(l => l.IsGift)`（会展开为 `true == (order.Lines.Any(...))`）。
- **避免重复计算高开销输入列。** 输入列表达式会展开到每个使用它的单元格中（区间如 `[100..1000)` 会计算两次）。如果表达式开销较高（如 `order.Lines.Sum(...)`），建议先在 `GlobalParams` 中计算一次，再在 `Inputs` 中引用该参数名。
- **输出单元格（`Then`）。** 每个 `Then` 单元格都是普通表达式（字符串保留引号）。空单元格 `""` 或 `"-"` 表示该输出为 `null`。输出列名必须是合法标识符（`[A-Za-z_][A-Za-z0-9_]*`）且不区分大小写唯一。
- **行名称。** `Name` 可选，未设置时默认为 `"Row 1"`、`"Row 2"` 等。

## 命中策略（`HitPolicy`）

| 策略 | 行为 |
|---|---|
| `HitPolicy.First` *（默认）* | 从上到下逐行评估，命中**第一行**即停止，后面的行不会被执行。 |
| `HitPolicy.Collect` | 评估**所有行**，并按表格顺序返回全部命中的行。 |
| `HitPolicy.Unique` | 评估**所有行**，并返回唯一命中的行。如果命中多行，`EvaluateTable` 会抛出 `DecisionConflictException`，其 `Hits` 列出这些行。适用于无论顺序如何、各行都不应重叠的表。 |

> 注意：`HitPolicy.FirstPassed` 仅适用于普通 `Workflow` 和 `RuleSet`，在 `DecisionTable` 上使用会抛出 `WorkflowValidationException`。对于包含 `DecisionTable` 的工作流，请在 `DecisionTable` 上设置 `HitPolicy`，而不是 `Workflow.HitPolicy`。

```csharp
// 使用 HitPolicy.Collect 时，遍历全部命中行：
DecisionResult result = engine.EvaluateTable("Promotions", ("order", order));

foreach (DecisionHit hit in result)
{
    Console.WriteLine($"Row {hit.RowNumber} ({hit.Row}): {hit.Get<string>("Code")} -> {hit.Get<decimal>("Discount")}");
}
```

### 错误处理行为

- `EvaluateTable` 内部会调用 `ThrowIfErrors()`。如果任意被评估的行编译失败、求值异常或计算输出失败，都会抛出 `AggregateException`（启用 `ThrowOnError = true` 时则抛出 `RuleException`）。
- 在 `HitPolicy.First` 模式下，如果某条命中行**上方**的行发生错误，`EvaluateTable` 会**直接抛出异常**，而不会静默跳过错误行去匹配下面的行。
- 评估时失败的单元格会以 `DecisionCellException` 报告，与 [`Validate`](#校验决策表) 发现的单元格错误一致，并会填充 `Failure` 以提供[运行时失败定位信息](validation-and-tooling.md#定位表达式的失败原因)。若无法确定是哪个单元格，或设置了 `ExplainErrors = false`，则报告为该行的 `RuleException`。

## 从 `DecisionHit` 读取输出值

```csharp
DecisionHit hit = result.FirstHit!;

// 强类型读取（输出名不区分大小写）
// 兼容类型会自动使用 InvariantCulture 转换（例如 decimal -> double）
decimal cost = hit.Get<decimal>("Cost");
string? note = hit.Get<string?>("Note"); // 引用类型或 Nullable<T> 允许 null

// 原始 object 读取
object? raw = hit["Cost"];

// 全部输出值的字典（键不区分大小写）
IReadOnlyDictionary<string, object?> allValues = hit.Values;

// 访问底层 RuleResult 和 WorkflowResult
RuleResult ruleResult = hit.Result;
WorkflowResult allEvaluatedRows = result.Results;
```

## 校验决策表

`Validate` 无需运行时数据即可逐列、逐单元格检查输入表达式、条件单元格与输出单元格，并以 `DecisionCellException` 精确报告行号、列名与纠错建议：

```csharp
var errors = engine.Validate("Shipping", RuleInput.OfType("order", typeof(Order)));

foreach (var error in errors)
{
    if (error is DecisionCellException cell)
    {
        Console.WriteLine(
            $"Row {cell.RowNumber} ({cell.RuleName}), " +
            $"{(cell.IsOutput ? "output" : "input")} '{cell.Column}', " +
            $"cell '{cell.Expression}': {cell.Message}");

        if (cell.Suggestion != null)
        {
            Console.WriteLine($"  你是不是想写: {cell.Suggestion}?");
        }

        if (cell.Hint != null)
        {
            Console.WriteLine($"  提示: {cell.Hint}");
        }
    }
}
```

示例错误输出：

```text
Row 2 `Bulky`, output `Cost`, cell `order.Totl`: No property or field 'Totl' exists in type 'Order'. Did you mean `Total`?
```

若 `Inputs` 中的输入列表达式本身有误（例如把 `order.Total` 写成 `order.Totl`），`DecisionCellException.RowNumber` 为 `null`，`Column` 为出错的输入列表达式。

## 查找空缺、重叠与无法到达的行

`Validate` 检查单个单元格，`AnalyzeTable` 则检查各行之间是否协调，同样无需运行时数据：

```csharp
var domains = new Dictionary<string, string> // 可选：输入可能取的值，写法与单元格相同
{
    ["order.Total"] = ">= 0",
    ["order.Country"] = "\"DE\", \"FR\", \"NL\"",
};

TableAnalysis analysis = engine.AnalyzeTable("Shipping", domains, RuleInput.OfType("order", typeof(Order))); // 或 table.Analyze(...)

foreach (TableFinding finding in analysis.Findings)
{
    Console.WriteLine(finding); // 还可读取 finding.Kind、RowNumbers、Example（各输入的示例值）、Column
}
```

```text
Unreachable: Row 4 `Late` is never reached, as Row 2 `Bulky` already matches everything it does.
Overlap: Row 1 `Small` and Row 2 `Bulky` both match when `order.Total` is 100.
Gap: No row matches when `order.Total` is 200 and `order.Country` is "NL".
Inconclusive: Input `order.Number`: cell `_.StartsWith("N")` of Row 3 `North` is not a valid comparison with fixed values, so not everything about it can be found.
```

| `Kind` | 含义 |
|---|---|
| `Unreachable` | 该行永远不会生效。在 `First` 下，它能匹配的值都已被上方的行匹配；在任何策略下，也可能是它自身的条件互相矛盾，例如 `[9..1]`。 |
| `Overlap` | 两行匹配相同的值。在 `Unique` 下，`EvaluateTable` 遇到这些值会抛出异常。在 `First` 下由上方的行生效；如果只是把特例写在更通用的行之上，则不会报告。`Collect` 本就允许重叠，因此从不报告。 |
| `Gap` | 没有任何行匹配这些值。这不一定是错误：此时 `FirstHit` 为 `null`。 |
| `Inconclusive` | 有内容无法分析。其他发现仍然正确，但可能还有遗漏。此时 `analysis.IsConclusive` 为 `false`。 |

- **可分析的单元格：** 使用固定值的比较、区间、列表与通配，以及由此类比较组成的 `_` 条件，例如 `_ > 5 && _ < 10`。不包括对该列调用方法（`_.StartsWith("N")`），也不包括引用其他输入或参数（`> limit`）。
- **可分析的输入：** 数值、`bool`、枚举、文本（使用 `==` 或 `!=` 比较）、`DateTime`、`DateTimeOffset` 与 `TimeSpan`，以及它们的可空形式。不考虑 `NaN`。没有名称的枚举值（如 `(OrderStatus)99`）不会被报告为空缺，但用于兜底这类值的行也不会被视为无法到达。
- **由单元格自身判定。** 单元格照常编译，并在它们提到的值以及每两个相邻值之间的一个值上试算，因此分析对类型、`null` 与精度的处理和 `EvaluateTable` 完全一致。例如对于 `decimal`，`[0..99.99]` 与 `[100..200]` 之间存在空缺；而对于 `int`，`[0..99]` 与 `[100..200]` 之间没有空缺。
- **各输入被视为相互独立。** 如果实际并非如此（例如 `order.Total` 与 `order.Total * 2`），某些发现涉及的值可能永远不会同时出现。
- 每种发现最多列出 100 条；对于非常大的表，查找会提前停止。这两种情况都会报告为 `Inconclusive`。

可以用一个测试确保表中没有此类错误：

```csharp
Assert.Empty(engine.AnalyzeTable("Shipping", domains, RuleInput.OfType("order", typeof(Order))).Findings);
```

## 查看某一行为何命中或未命中

`ExplainTable` 会逐个单元格说明是否匹配，例如用于在规则编辑器中高亮单元格，或解释某个订单为何选中了某个承运商：

```csharp
TableExplanation rows = engine.ExplainTable("Shipping", ("order", order)); // 或 table.Explain(...)

foreach (RowExplanation row in rows)
{
    Console.WriteLine($"{row.RowNumber} {row.Row}: {row.Status}");
    foreach (CellExplanation cell in row.Cells)
    {
        Console.WriteLine($"  {cell.Column} {cell.Cell}: {cell.Status} {cell.Error?.Message}");
    }
}
```

- `Status` 为 `Matched`、`NotMatched`、`Faulted` 或 `NotEvaluated`。`NotEvaluated` 表示前面的内容已经决定了结果，并不表示不匹配：包括一行中首个不匹配单元格之后的单元格，以及 `HitPolicy.First` 下命中行下方的各行。
- 每个单元格最多评估一次，顺序与 `EvaluateTable` 相同，因此即使失败，单元格调用的方法也不会再次执行。但它是一次独立且较慢的评估：请用于编辑器和问题排查，而不是每个订单都调用。
- 无效或评估失败的单元格会记录在 `cell.Error` 中，而不会抛出异常。只有 `GlobalParams` 表达式失败时才会抛出。
- 不会评估输出。如需输出，请调用 `EvaluateTable`。

## 与其他引擎 API 互操作

由于决策表工作流会被编译为标准规则：
- 调用 `engine.Evaluate("Shipping", ...)` 可获取底层 `WorkflowResult`（便于查看未命中的行或不抛异常地处理错误）。
- 调用 `engine.GetRuleReferences("Shipping", ...)` 可列出每一行读取的输入与属性。
- `engine.EvaluateTable("Shipping", new[] { ("order", order) }, cancellationToken)` 支持在行与行之间响应取消令牌。
