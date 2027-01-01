# 工作流、规则与表达式

[English](../workflows-and-rules.md) | 简体中文

本指南介绍如何通过 JSON 或 C# 定义工作流与规则、编写 Dynamic LINQ 表达式、使用 `GlobalParams` 和 `LocalParams`、嵌套与注入工作流，以及使用消息模板。

## 工作流结构

每个 `Workflow` 以唯一的 `WorkflowName` 组织一组相关规则，并且至少需要包含以下之一：
- `Rules`（一条或多条 `Rule` 定义）；
- `WorkflowsToInject`（要组合注入的其他工作流名称）；
- `DecisionTable`（不可与 `Rules` 或 `WorkflowsToInject` 同时配置）。

### 从 JSON 加载

`Workflow.ParseJson` 与 `RuleEngine.FromJson` 既支持**单个工作流对象**，也支持**工作流数组**。JSON 解析具备良好的容错性：
- 属性名**不区分大小写**
- 支持注释（`//` 和 `/* */`）以及尾随逗号
- 自动去除 UTF-8 BOM

```csharp
// 单个工作流或工作流数组均可
Workflow[] workflows = Workflow.ParseJson(json);
var engine = new RuleEngine(workflows, options);

// 简写形式
var engine2 = RuleEngine.FromJson(json, options);
```

添加工作流时会立即检查结构错误（例如缺少 `WorkflowName`、重复的规则名、非法操作符、未注册的动作或表达式语言等），并一次性抛出包含全部问题列表（`ex.Errors`）的 `WorkflowValidationException`。已禁用的规则不参与检查。如果希望在部分规则无效时仍加载其余规则，请参阅[加载可能无效的规则](validation-and-tooling.md#加载可能无效的规则)。

### 命中首条即停止（`HitPolicy`）

默认会评估所有规则。如果只关心第一条命中的规则，请按优先级排列规则并设置 `HitPolicy`：

```csharp
var router = new RuleSet(new[]
{
    new Rule("Hazmat", "order.Lines.Any(l => l.IsHazardous)") { Output = "\"HazmatHub\"" },
    new Rule("ColdChain", "order.Lines.Any(l => l.RequiresCooling)") { Output = "\"ColdHub\"" },
    new Rule("Standard", "true") { Output = "\"DefaultHub\"" },
}, options, HitPolicy.First);

var hub = router.Evaluate(("order", order)).ThrowIfErrors().FirstPassed?.Output;
```

工作流则设置 `Workflow.HitPolicy`，在 JSON 中写作 `"HitPolicy": "First"`。

| 策略 | 规则通过时 | 规则出错时 | 适用场景 |
|---|---|---|---|
| `Collect` *（默认）* | 继续 | 继续 | 需要全部结果。 |
| `First` | 停止 | **停止** | 错误命中比没有命中更糟。如果 `Hazmat` 无法评估，订单不会被分到 `DefaultHub`。 |
| `FirstPassed` | 停止 | 继续 | 命中任意一条即可。`result.FirstPassed` 与使用 `Collect` 时得到的规则相同。 |

- 使用 `First` 时，没有规则命中和有规则出错都会使 `FirstPassed` 为 `null`，可用 `ThrowIfErrors()` 区分。
- 如果 `And` / `Or` 规则组未通过，而某条出错的子规则可能改变其结果，`First` 也会在此停止。使用 `NestedRuleExecutionMode.Performance` 时，`And` 规则组在出错的子规则处即结束，因此即使后面的子规则不会通过，`First` 也会停止。
- 使用 `FirstPassed` 时，命中规则之前的错误保留在 `result.Errors` 中。即使有规则通过，`ThrowIfErrors()` 也会因此抛出异常。
- 未评估到的规则没有结果：如果前面的规则已使评估停止，`result["Standard"]` 会抛出 `KeyNotFoundException`。这些规则的动作也不会执行。
- 被注入的规则排在工作流自身的规则之后，并统一采用当前运行的工作流的策略。
- `DecisionTable` 使用[自己的 `HitPolicy`](decision-tables.md#命中策略hitpolicy)，默认为 `First`，且不支持 `FirstPassed`。若在包含 `DecisionTable` 的工作流上设置 `Workflow.HitPolicy`，会抛出 `WorkflowValidationException`。

## 规则属性详解

每条 `Rule` 支持以下属性：

| 属性 | 类型 | 说明 |
|---|---|---|
| `RuleName` | `string` | 必填。在同一层级的启用规则中必须唯一。 |
| `Enabled` | `bool` | 默认 `true`。设为 `false` 的规则会被完全忽略。 |
| `Guard` | `string?` | 可选的前置布尔表达式，在 `Expression`、子规则以及它未用到的 `LocalParams` 之前求值；若为 `false` 则规则状态为 `Skipped`。 |
| `Expression` | `string?` | 叶子规则的布尔条件（未设置 `Operator` 时必填）。 |
| `Operator` | `string?` | `"And"`、`"AndAlso"`、`"Or"` 或 `"OrElse"`（不区分大小写），用于组合子规则 `Rules`。 |
| `Rules` | `IEnumerable<Rule>?` | 由 `Operator` 组合的子规则列表。 |
| `Message` | `string?` | 规则**通过**时计算的模板文本（支持 `{expr}` 与 `{expr:format}`），写入 `RuleResult.Message`。 |
| `Output` | `string?` | 规则**通过**时计算的表达式，结果写入 `RuleResult.Output`。不可与 `Actions.OnSuccess` 同时设置。 |
| `ErrorMessage` | `string?` | 规则**未通过**时填充的文本，写入 `RuleResult.ErrorMessage`（支持 `$(input)` 与 `$(input.Property)` 占位符）。 |
| `LocalParams` | `IEnumerable<ScopedParam>?` | 局部命名参数，对当前规则的 `Guard`、`Expression`、子规则、`Message`、`Output` 与动作均可见。 |
| `Actions` | `RuleActions?` | `OnSuccess` 与 `OnFailure` 动作，在 `ExecuteAsync` / `ExecuteRuleAsync` 时触发。 |
| `RuleExpressionType` | `string` | 表达式语言名称（默认 `"LambdaExpression"`；JSON 中也兼容旧版数字 `0`）。 |
| `SuccessEvent` | `string?` | 可选标识字符串，保留在 `RuleResult.Rule.SuccessEvent` 上。 |
| `Properties` | `Dictionary<string, object>?` | 自由扩展元数据，保留在 `RuleResult.Rule.Properties` 上，引擎不会解释它。 |

### 前置守卫（`Guard`）

使用 `Guard` 表达前置条件，避免在表达式中反复判空或拆分多余的嵌套规则：

```json
{
  "RuleName": "GiftOrderDiscount",
  "Guard": "order.Lines != null && order.Lines.Any()",
  "Expression": "order.Lines.Any(l => l.IsGift) && order.Total >= 100m",
  "Output": "15m",
  "Message": "Gift order {order.Number} received $15 off"
}
```

当 `Guard` 求值为 `false` 时：
- 规则状态为 `RuleStatus.Skipped`。
- `Expression`、`Message` 和 `Output` 都不会被执行。
- 被跳过的规则**不会**出现在 `result.Failed` 中。

守卫同样会保护规则的 `LocalParams`，并且自身也可以引用它们。只有守卫直接或间接用到的参数会在守卫之前计算，其余参数在守卫通过后才计算。下面的规则会先计算 `lineCount`，而 `average` 永远不会除以零：

```json
{
  "RuleName": "HighAverageLine",
  "LocalParams": [
    { "Name": "lineCount", "Expression": "order.Lines.Count" },
    { "Name": "average", "Expression": "order.Total / lineCount" }
  ],
  "Guard": "lineCount > 0",
  "Expression": "average > 100m",
  "Message": "Average line price {average:F2} exceeds the limit"
}
```

规则被跳过时，未计算的参数在 `ruleResult.Inputs` 中为 `null`。`ExecuteAsync` 对被跳过的规则也会执行 `Actions.OnFailure` 动作，该动作看到的这些参数同样为 `null`。

### 输出表达式（`Output`）

`Output` 是 `Actions.OnSuccess` + `OutputExpression` 的更简洁替代写法：

```csharp
var rule = new Rule("LoyaltyDiscount", "customer.Points >= 1000")
{
    Output = "Math.Min(order.Total * 0.2m, 50m)",
};
```

由于 `Output` 直接在规则评估阶段计算，因此在同步的 `Evaluate(...)` 与异步的 `ExecuteAsync(...)` 中都有效。

> 注意：同一条规则不能同时设置 `Output` 和 `Actions.OnSuccess`，否则会抛出 `WorkflowValidationException`（因为两者都会写入 `RuleResult.Output`）。

## 嵌套规则与执行模式

规则可以通过 `Operator`（`And`、`AndAlso`、`Or`、`OrElse`）和 `Rules` 组成树状结构：

```json
{
  "WorkflowName": "LoanEligibility",
  "Rules": [
    {
      "RuleName": "EligibleApplicant",
      "Operator": "And",
      "Rules": [
        { "RuleName": "Adult", "Expression": "applicant.Age >= 18" },
        { "RuleName": "CreditScore", "Expression": "applicant.CreditScore >= 680" }
      ],
      "Message": "Applicant {applicant.Name} is eligible"
    }
  ]
}
```

可通过 `ruleResult.Children` 读取子规则结果（永不为 `null`；叶子规则为空集合）。

通过 `RuleEngineOptions.NestedRuleExecutionMode` 控制短路行为：

- `NestedRuleExecutionMode.All` *（默认）* —— 评估所有子规则（与 `microsoft/RulesEngine` 默认行为一致），适合需要查看全部失败子条件的诊断场景。
- `NestedRuleExecutionMode.Performance` —— 一旦父规则的布尔结果已确定即停止评估后续子规则（如 `And` 下遇到第一个 `false`，或 `Or` 下遇到第一个 `true`），允许前面的子规则充当后面子规则的前置保护。

## 参数（`GlobalParams` 与 `LocalParams`）

使用命名参数避免重复计算复杂子表达式：

- **`GlobalParams`**（配置在 `Workflow` 上）：每次工作流执行**仅计算一次**（而非每条规则重复计算），对工作流中的所有规则、决策表单元格和动作可见。后面的参数可以引用前面定义的参数。
- **`LocalParams`**（配置在 `Rule` 上）：针对该规则计算，对其 `Guard`、`Expression`、子规则、`Message`、`Output` 与动作可见。后面的参数可以引用前面定义的参数。[`Guard`](#前置守卫guard) 未用到的参数仅在守卫通过后才计算。

```json
{
  "WorkflowName": "Pricing",
  "GlobalParams": [
    { "Name": "subtotal", "Expression": "order.Lines.Sum(l => l.Price * l.Quantity)" },
    { "Name": "hasBulkItem", "Expression": "order.Lines.Any(l => l.Quantity >= 10)" }
  ],
  "Rules": [
    {
      "RuleName": "BulkSavings",
      "LocalParams": [
        { "Name": "rate", "Expression": "subtotal >= 1000m ? 0.15m : 0.05m" }
      ],
      "Expression": "hasBulkItem && subtotal >= 200m",
      "Output": "subtotal * rate",
      "Message": "Bulk savings ({rate:P0}): {subtotal * rate:F2}"
    }
  ]
}
```

规则可见的所有输入参数、全局参数和局部参数，也可以在结果上通过 `ruleResult.Inputs` 读取。

## 工作流注入（`WorkflowsToInject`）

使用 `WorkflowsToInject` 将公共工作流的规则组合到另一个工作流中（JSON 中也兼容旧字段名 `WorkflowRulesToInject`）：

```json
[
  {
    "WorkflowName": "BaseChecks",
    "Rules": [
      { "RuleName": "NotCancelled", "Expression": "!order.IsCancelled" }
    ]
  },
  {
    "WorkflowName": "Checkout",
    "WorkflowsToInject": ["BaseChecks"],
    "Rules": [
      { "RuleName": "HasItems", "Expression": "order.Lines.Count > 0" }
    ]
  }
]
```

注入规则说明：
- 被注入工作流的规则会追加到当前工作流之后，并统一遵循当前运行工作流的 `HitPolicy`（而非被注入工作流自身的策略）。
- 合并后的顶层规则名称必须唯一（启用 `InvalidRuleMode.Fault` 时，后出现的重名规则会被标记为 `Faulted` 并记录在 `GetLoadErrors` 中）。
- 循环注入以及注入 `DecisionTable` 工作流都会抛出 `WorkflowValidationException`。
- 通过 `AddOrUpdateWorkflow` 更新被注入的工作流时，引用它的工作流缓存会自动失效并重建。

## 表达式与 Dynamic LINQ

默认表达式语言为 `LambdaExpression`，底层使用与 `microsoft/RulesEngine` 相同的 `System.Linq.Dynamic.Core` 解析器。

### 常见表达式写法

```csharp
// 比较与逻辑运算
"order.Total >= 100m && (customer.Tier == \"Gold\" || customer.Tier == \"Platinum\")"

// 集合 LINQ 查询
"order.Lines.Any(l => l.Category == \"Electronics\" && l.Price > 500m)"
"order.Lines.Sum(l => l.Quantity) > 5"

// 内置工具方法（与 microsoft/RulesEngine 一致）
"ExpressionUtils.CheckContains(order.Country, \"US,CA,GB\")"

// 字典读取（只读；Remove、TryAdd 等修改方法会被拒绝）
"metadata[\"region\"] == \"EU\""

// 空条件与空合并运算
"customer.Address?.Country == \"DE\" && (customer.Nickname ?? \"\") != \"\""
```

### 注册自定义类型

当 `AutoRegisterInputTypes` 为 `true`（默认）时，表达式可自动使用输入对象类型（及其泛型参数类型），以及 `Math`、`DateTime`、`Enumerable`、`ExpressionUtils` 等内置类型。

如需在表达式中调用其他类型的静态方法、枚举或构造函数，请通过 `AddTypes` 注册：

```csharp
var options = new RuleEngineOptions()
    .AddTypes(typeof(Regex), typeof(OrderStatus), typeof(PricingHelpers));

var engine = RuleEngine.FromJson(json, options);
```

也可以在目标类型上标注 `System.Linq.Dynamic.Core.CustomTypeProviders` 命名空间下的 `[DynamicLinqType]` 特性。

### 大小写敏感设置

表达式中的成员名与参数名默认**不区分大小写**（`CaseSensitive = false`）。如需严格区分大小写，请在 `RuleEngineOptions` 中设置 `CaseSensitive = true`。

## 模板格式化（`Message`、`Format` 与 `ErrorMessage`）

BetterRulesEngine 支持两种模板语法：

### 1. `{expression}` 与 `{expression:format}` —— `Rule.Message`、`ruleResult.Format` 与 `engine.Format`

花括号内支持任意合法表达式，冒号后可接标准 .NET 格式说明符（字符串字面量、方法调用和三元运算符 `?:` 内部的冒号会被正确识别）：

```csharp
// 配置在规则上
var rule = new Rule("OverLimit", "order.Total > limit")
{
    Message = "Order {order.Number} ({order.Total:F2}) exceeded {limit:F2} on {order.CreatedAt:yyyy-MM-dd}",
};

// 直接通过 RuleEngine 格式化
string text = engine.Format(
    "Shipped {order.Number} on {order.ShippedAt:yyyy-MM-dd} ({order.Total > 100m ? \"Free\" : \"Paid\"})",
    ("order", order));
```

如果需要为已评估的规则再格式化其他模板（例如在面向客户的 `Message` 之外生成内部备注），可直接使用规则结果。`Format` 与 `Evaluate<T>` 能访问该规则可见的全部输入、`GlobalParams` 和 `LocalParams`，且每个表达式只编译一次：

```csharp
foreach (var hit in result.Passed)
{
    string note = hit.Format("{order.Number} is over by {order.Total - limit:F2}");
    decimal excess = hit.Evaluate<decimal>("order.Total - limit");
}
```

两者适用于 `Passed` 和 `Failed` 结果。对 `Skipped` 或 `Faulted` 结果调用时会抛出 `InvalidOperationException`，因为该规则的参数可能尚未计算。对于 `engine.Format`、`ruleResult.Format` 和 `ruleResult.Evaluate<T>`，表达式无效时抛出 `RuleExpressionException`；运行时失败则抛出 `RuleException`，其中 `InnerException` 为原始异常，并附带[`Failure`](validation-and-tooling.md#定位表达式的失败原因) 定位信息。

### 2. `$(input)` 与 `$(input.Property)` —— `Rule.ErrorMessage`

用于兼容 `microsoft/RulesEngine` 在规则未通过时的错误消息占位符：

```json
{
  "RuleName": "MinTotal",
  "Expression": "order.Total >= 50m",
  "ErrorMessage": "Order $(order.Number) total $(order.Total) is below minimum."
}
```

若占位符引用的属性为 `null` 或不存在，该占位符会保持原样输出。

## 评估单个临时表达式

无需定义工作流，即可直接评估单个表达式。引擎会按输入类型签名缓存编译结果（受 `RuleEngineOptions.MaxCachedExpressions` 限制，默认 `4096`）：

```csharp
bool isEligible = engine.EvaluateExpression<bool>(
    "order.Quantity > 18 && customer.IsActive",
    ("order", order), ("customer", customer));

decimal fee = engine.EvaluateExpression<decimal>(
    "order.Total * 0.025m",
    ("order", order));
```

表达式无效时抛出 `RuleExpressionException`；评估过程中失败则抛出 `RuleException`，原始异常位于 `InnerException`。

### 将表达式编译为委托

如需对大量数据执行同一个表达式，可以只编译一次并保留委托。委托省去了 `EvaluateExpression` 每次调用时的缓存查找；表达式无效时，编译时就会立即抛出异常，而不是等到处理第一个值时：

```csharp
Func<Order, bool> isLarge = engine.Compile<Order, bool>("order.Quantity > 18", "order");
var large = orders.Where(isLarge).ToList();

Func<Order, Customer, bool> isEligible = engine.Compile<Order, Customer, bool>(
    "order.Quantity > 18 && customer.IsActive", "order", "customer");
```

两个重载都将参数直接传给编译后的表达式。读取属性、比较和算术运算等常见场景中，传参无需创建数组或装箱。异常诊断和部分 LINQ 回退路径仍可能创建参数数组。

委托是线程安全的；表达式执行失败时，抛出的 `RuleException` 与 `EvaluateExpression` 相同。由于类型在编译时就已确定，有两点不同：

- 表达式看到的是声明的类型（`Order`），而不是每个值的运行时类型，因此无法访问仅派生类才有的成员。
- 不会应用[输入适配器](actions-and-extensibility.md#自定义输入适配器iinputadapter)；`object` 与 `ExpandoObject` 会被拒绝，并抛出 `ArgumentException`。此类输入请使用 `EvaluateExpression`。
