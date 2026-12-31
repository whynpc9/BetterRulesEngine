# BetterRulesEngine

[English](README.md) | 简体中文

[![NuGet Version](https://img.shields.io/nuget/v/BetterRulesEngine.svg)](https://www.nuget.org/packages/BetterRulesEngine)
[![NuGet Downloads](https://img.shields.io/nuget/dt/BetterRulesEngine.svg)](https://www.nuget.org/packages/BetterRulesEngine)
[![CI](https://github.com/whynpc9/BetterRulesEngine/actions/workflows/ci.yml/badge.svg)](https://github.com/whynpc9/BetterRulesEngine/actions/workflows/ci.yml)
[![Target Frameworks](https://img.shields.io/badge/targets-netstandard2.0%20%7C%20netstandard2.1-512BD4)](https://www.nuget.org/packages/BetterRulesEngine)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

一个高性能、轻量级的 .NET 规则引擎，直接兼容现有的 [microsoft/RulesEngine](https://github.com/microsoft/RulesEngine) 工作流配置 —— 评估速度**快约 10 倍**、内存分配**减少高达 15 倍**，并内置**决策表**、**命中策略**、**前置守卫（Guard）**、**消息模板**、**静态校验**、**运行时错误定位**以及完整的 **.NET Framework** 支持（`netstandard2.0` 与 `netstandard2.1`）。

## 为什么选择 BetterRulesEngine？

- **无缝兼容 JSON 配置** —— 开箱运行现有的 `microsoft/RulesEngine` 工作流 JSON、Dynamic LINQ 表达式、`GlobalParams`/`LocalParams`、工作流注入、`OutputExpression` 与 `EvaluateRule`。
- **内置决策表（Decision Tables）** —— 用表格清晰表达多条件业务逻辑，支持区间（`[100..1000)`）、列表（`"DE", "FR"`）、比较（`>= 1000`）与自定义谓词（`_.StartsWith("N")`），提供 `First`、`Collect` 和 `Unique` 三种命中策略。可在上线前找出空缺、重叠与无法到达的行（`AnalyzeTable`），并查看由哪个单元格决定了结果（`ExplainTable`）。
- **更简洁的规则编写体验** —— `Rule` 原生支持 `Guard`（前置守卫，同时保护 `LocalParams`）、`Message`（模板消息 `{order.Total:F2}`）和 `Output`（输出表达式）；支持 `RuleSet` 以及工作流/规则集级 `HitPolicy`（`Collect`、`First`、`FirstPassed`），轻松实现按优先级命中。
- **规则编辑器友好与清晰诊断** —— 无需运行时数据即可静态校验规则，拼写错误提示位置与建议（`Did you mean Total?`）以及写法提示（`Hint`）；运行时表达式失败可精准定位到空成员或集合元素（`ExplainErrors`）；支持依赖字段引用分析，并随包附带 [JSON Schema](schema/workflow.schema.json)。
- **生产级特性** —— 线程安全的编译缓存、针对 `DataRow`/字典的强类型 `RowSchema` 与 `AddDataRowAdapter()`、无效规则容错加载（`InvalidRuleMode.Fault`）、启动预热、`CancellationToken` 取消支持以及零开销的 `IRuleObserver` 可观测性钩子。
- **全平台 .NET 支持** —— 同时面向 `netstandard2.0` 与 `netstandard2.1`，支持 .NET 8/9/10、.NET Core 2.0+ 以及 .NET Framework 4.6.1+。

## 安装

```bash
dotnet add package BetterRulesEngine
```

或在 `.csproj` 中直接添加引用：

```xml
<PackageReference Include="BetterRulesEngine" Version="0.4.0" />
```

## 快速上手

### 1. 使用 `RuleSet` 运行平铺规则

适用于从数据库表或后台规则编辑器加载的规则列表：

```csharp
using BetterRulesEngine;

var rules = new RuleSet(rows.Select(r => new Rule(r.Name, r.Condition)
{
    Guard = r.Guard,      // 例如 "order.Lines != null && order.Lines.Any()" —— 为 false 时跳过规则
    Message = r.Message,  // 例如 "Order {order.Number}: {order.Total:F2} is over {limit}"
    Output = r.Output,    // 例如 "order.Total * 0.9m"
}));

var result = rules.Evaluate(("order", order), ("limit", 1000m)).ThrowIfErrors();

foreach (var hit in result.Passed)
{
    Console.WriteLine($"{hit.RuleName}: {hit.Message} (Output: {hit.Output})");
}

// 或直接获取第一条命中规则的计算输出：
var discounted = result.FirstPassed?.Output;
```

### 2. 决策表（Decision Tables）

使用 JSON 或 C# 表达多条件、多输出的表格型业务规则：

```json
{
  "WorkflowName": "Shipping",
  "DecisionTable": {
    "HitPolicy": "First",
    "Inputs":  ["order.Total", "order.Country", "order.Lines.Count()"],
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

```csharp
var engine = RuleEngine.FromJson(json);

var hit = engine.EvaluateTable("Shipping", ("order", order)).FirstHit; // 无匹配行时为 null
var carrier = hit?.Get<string>("Carrier"); // "Bulky"
var cost = hit?.Get<decimal>("Cost");      // 25.00m
```

### 3. 加载现有的 `microsoft/RulesEngine` 工作流

```csharp
var options = new RuleEngineOptions()
    .AddTypes(typeof(Regex), typeof(MyHelpers))
    .AddAction("Notify", ctx => notifier.Send(ctx.Format(ctx.Arguments.Get<string>("template"))));

var engine = RuleEngine.FromJson(json, options);

var result = await engine.ExecuteAsync("Discount", ("customer", customer), ("order", order));

bool applied = result["GiveDiscount10"].IsSuccess;
object? discount = result.FirstPassed?.Output;
```

> **提示：** `RuleEngine` 和 `RuleSet` 都是线程安全的，并会在内部缓存已编译的委托。**请创建一次（例如注册为单例）并复用。**

## 常用 API 一览

| 需求 | 调用方式 |
|---|---|
| 评估规则并执行动作（异步） | `await engine.ExecuteAsync(workflow, inputs)` |
| 评估单条顶层规则及其动作 | `await engine.ExecuteRuleAsync(workflow, ruleName, inputs)` |
| 仅评估规则（同步，不执行动作） | `engine.Evaluate(workflow, inputs)` |
| 评估决策表 | `engine.EvaluateTable(workflow, inputs)` |
| 查找决策表中的空缺、重叠与无法到达的行 | `engine.AnalyzeTable(workflow, RuleInput.OfType("order", typeof(Order)))` |
| 查看决策表中哪些单元格匹配、哪些不匹配 | `engine.ExplainTable(workflow, inputs)` |
| 评估单个表达式 | `engine.EvaluateExpression<bool>("order.Quantity > 18", ("order", order))` |
| 将表达式编译为可复用的委托 | `Func<Order, bool> f = engine.Compile<Order, bool>("order.Quantity > 18", "order")` |
| 格式化消息模板 | `engine.Format("Shipped {order.ShippedAt:yyyy-MM-dd}", ("order", order))` |
| 无数据静态校验并预热编译 | `engine.Validate(workflow, RuleInput.OfType("order", typeof(Order)))` |
| 检查用户输入的表达式（带纠错建议） | `engine.CheckExpression<bool>(text, RuleInput.OfType("order", typeof(Order)))` |
| 查找规则读取的输入与属性 | `engine.GetRuleReferences(workflow, RuleInput.OfType("order", typeof(Order)))` |

## 文档导航

| 文档 | 简体中文 | English |
|---|---|---|
| **快速入门** —— 安装、传参、`RowSchema`、结果处理、依赖注入与生命周期 | [getting-started.md](docs/zh-CN/getting-started.md) | [Getting Started](docs/getting-started.md) |
| **工作流、规则与表达式** —— JSON/C#、`HitPolicy`、`Guard`、`Message`、`Output`、参数、嵌套与注入 | [workflows-and-rules.md](docs/zh-CN/workflows-and-rules.md) | [Workflows, Rules & Expressions](docs/workflows-and-rules.md) |
| **决策表** —— 单元格语法、`First`/`Collect`/`Unique` 策略、单元格级校验、空缺与重叠分析、独立表与工作流表 | [decision-tables.md](docs/zh-CN/decision-tables.md) | [Decision Tables](docs/decision-tables.md) |
| **动作与扩展机制** —— 内置/自定义动作、自定义表达式语言、输入适配器与编译器 | [actions-and-extensibility.md](docs/zh-CN/actions-and-extensibility.md) | [Actions & Extensibility](docs/actions-and-extensibility.md) |
| **校验、规则编辑器与生产实践** —— 静态校验、写法提示、错误诊断、容错加载、引用分析、JSON Schema、可观测性与安全 | [validation-and-tooling.md](docs/zh-CN/validation-and-tooling.md) | [Validation, Rule Editors & Production](docs/validation-and-tooling.md) |
| **从 microsoft/RulesEngine 迁移** —— API 对照表与有意设计的行为差异 | [migrating-from-rulesengine.md](docs/zh-CN/migrating-from-rulesengine.md) | [Migrating from RulesEngine](docs/migrating-from-rulesengine.md) |

## 性能基准

测试场景为 20 条规则（每条包含 1 个前置守卫和 1 个条件）。复现命令：

```bash
dotnet run -c Release --project benchmark/BetterRulesEngine.Benchmarks -- --filter '*'
```

**.NET 8**（20 行 × 3 条件的决策表在第 14 行首次命中耗时 **0.6 µs**）：

| 场景 | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| 基础比较条件 | 13.6 µs, 42 KB | **1.3 µs, 6 KB** |
| 嵌套 Lambda，`Any(i => ...)` | 51 µs, 69 KB | **4.8 µs, 6 KB** |
| 带输出表达式的规则 | 45 µs, 108 KB | **3.0 µs, 7 KB** |
| 新建引擎与首次运行 | 23 ms | **15 ms** |

**.NET Framework 4.8**（同一 20 行决策表耗时 **1.0 µs**）：

| 场景 | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| 基础比较条件 | 16.6 µs, 49 KB | **1.6 µs, 6 KB** |
| 嵌套 Lambda，`Any(i => ...)` | 71 µs, 76 KB | **11.9 µs, 6 KB** |
| 带输出表达式的规则 | 42 µs, 118 KB | **7.0 µs, 7 KB** |
| 新建引擎与首次运行 | 23 ms | **13 ms** |

首次运行的耗时主要来自表达式解析与编译；在应用启动时调用 `Validate` 可自动并行预热规则（2,000 条不同规则预热约 0.35 秒，对比单线程约 1.5 秒）。

## 已知限制

**请避免在表达式中使用无类型的值**（`object`、`Dictionary<string, object>`、`ExpandoObject`）：与 `microsoft/RulesEngine` 一样，将其与文本比较，或拼错 `ExpandoObject` 的成员名，可能得到错误的结果而不会报错。请使用类、`RowSchema`，或对 `DataRow` 使用 `AddDataRowAdapter()`。详见[已知限制与设计取舍](docs/zh-CN/validation-and-tooling.md#已知限制与设计取舍)。

## 安全说明

**规则编写者必须是受信任的。** 表达式可以调用输入对象、已注册类型（或标记 `[DynamicLinqType]` 的类型）以及 `Math` 等基础类型上的方法（包括具有副作用的方法），且引擎不限制表达式的执行时间与内存占用。切勿直接执行不可信终端用户提交的规则。更多加固建议请参阅[校验、规则编辑器与生产实践](docs/zh-CN/validation-and-tooling.md#安全与信任模型)。

## 许可证

MIT —— 详见 [LICENSE](LICENSE)。
