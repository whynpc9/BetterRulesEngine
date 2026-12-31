# BetterRulesEngine

English | [简体中文](https://github.com/whynpc9/BetterRulesEngine/blob/main/README.zh-CN.md)

[![NuGet Version](https://img.shields.io/nuget/v/BetterRulesEngine.svg)](https://www.nuget.org/packages/BetterRulesEngine)
[![NuGet Downloads](https://img.shields.io/nuget/dt/BetterRulesEngine.svg)](https://www.nuget.org/packages/BetterRulesEngine)
[![CI](https://github.com/whynpc9/BetterRulesEngine/actions/workflows/ci.yml/badge.svg)](https://github.com/whynpc9/BetterRulesEngine/actions/workflows/ci.yml)
[![Target Frameworks](https://img.shields.io/badge/targets-netstandard2.0%20%7C%20netstandard2.1-512BD4)](https://www.nuget.org/packages/BetterRulesEngine)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/whynpc9/BetterRulesEngine/blob/main/LICENSE)

A fast, lightweight .NET rules engine that runs existing [microsoft/RulesEngine](https://github.com/microsoft/RulesEngine) workflow configurations — with **10× faster evaluation**, **up to 15× fewer allocations**, built-in **decision tables**, **hit policies**, **guards**, **message templates**, **static validation**, **runtime error diagnostics**, and full **.NET Framework** support (`netstandard2.0` & `netstandard2.1`).

## Why BetterRulesEngine?

- **Drop-in JSON compatibility** — Runs existing `microsoft/RulesEngine` workflow JSON, Dynamic LINQ expressions, `GlobalParams`/`LocalParams`, workflow injection, `OutputExpression`, and `EvaluateRule` out of the box.
- **Built-in decision tables** — Express tabular business logic with ranges (`[100..1000)`), lists (`"DE", "FR"`), comparisons (`>= 1000`), and predicates (`_.StartsWith("N")`), with `First`, `Collect` and `Unique` hit policies. Find gaps, overlaps and unreachable rows before they reach production (`AnalyzeTable`), and see which cell decided (`ExplainTable`).
- **Simpler rule authoring** — First-class `Guard` (which also protects `LocalParams`), `Message` (`{order.Total:F2}`), and `Output` properties directly on `Rule`, plus `RuleSet` and workflow `HitPolicy` (`Collect`, `First`, `FirstPassed`) for prioritized rule lists.
- **Editor-friendly tooling & clear diagnostics** — Validate rules without runtime data, get typo suggestions (`Did you mean Total?`) and actionable hints (`Hint`) with character positions, pinpoint the exact null member or list item when an expression fails at runtime (`ExplainErrors`), analyze referenced inputs/members, and use the bundled [JSON Schema](https://github.com/whynpc9/BetterRulesEngine/blob/main/schema/workflow.schema.json).
- **Production-ready** — Thread-safe compiled caching, `RowSchema` and `AddDataRowAdapter()` for typed `DataRow`/dictionary inputs, lenient loading of invalid rules (`InvalidRuleMode.Fault`), startup warm-up, `CancellationToken` support, and zero-overhead `IRuleObserver` hooks.
- **Runs everywhere** — Targets `netstandard2.0` and `netstandard2.1` (.NET 8/9/10, .NET Core 2.0+, and .NET Framework 4.6.1+).

## Installation

```bash
dotnet add package BetterRulesEngine
```

Or add directly to your `.csproj`:

```xml
<PackageReference Include="BetterRulesEngine" Version="0.4.0" />
```

## Quick Start

### 1. Inline rules with `RuleSet`

Ideal when rules come from a database table or admin editor:

```csharp
using BetterRulesEngine;

var rules = new RuleSet(rows.Select(r => new Rule(r.Name, r.Condition)
{
    Guard = r.Guard,      // e.g. "order.Lines != null && order.Lines.Any()" — skips rule if false
    Message = r.Message,  // e.g. "Order {order.Number}: {order.Total:F2} is over {limit}"
    Output = r.Output,    // e.g. "order.Total * 0.9m"
}));

var result = rules.Evaluate(("order", order), ("limit", 1000m)).ThrowIfErrors();

foreach (var hit in result.Passed)
{
    Console.WriteLine($"{hit.RuleName}: {hit.Message} (Output: {hit.Output})");
}

// Or pick the first matching rule's computed value:
var discounted = result.FirstPassed?.Output;
```

### 2. Decision tables

Model multi-column business rules cleanly in JSON or C#:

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

var hit = engine.EvaluateTable("Shipping", ("order", order)).FirstHit; // null if no row matches
var carrier = hit?.Get<string>("Carrier"); // "Bulky"
var cost = hit?.Get<decimal>("Cost");      // 25.00m
```

### 3. Existing `microsoft/RulesEngine` workflows

```csharp
var options = new RuleEngineOptions()
    .AddTypes(typeof(Regex), typeof(MyHelpers))
    .AddAction("Notify", ctx => notifier.Send(ctx.Format(ctx.Arguments.Get<string>("template"))));

var engine = RuleEngine.FromJson(json, options);

var result = await engine.ExecuteAsync("Discount", ("customer", customer), ("order", order));

bool applied = result["GiveDiscount10"].IsSuccess;
object? discount = result.FirstPassed?.Output;
```

> **Tip:** `RuleEngine` and `RuleSet` are thread-safe and cache compiled delegates. **Create them once (e.g., as a singleton) and reuse them.**

## API at a Glance

| Need | Call |
|---|---|
| Evaluate rules and run actions | `await engine.ExecuteAsync(workflow, inputs)` |
| Evaluate a single rule and its action | `await engine.ExecuteRuleAsync(workflow, ruleName, inputs)` |
| Evaluate rules synchronously (no actions) | `engine.Evaluate(workflow, inputs)` |
| Evaluate a decision table | `engine.EvaluateTable(workflow, inputs)` |
| Find gaps, overlaps & unreachable rows of a table | `engine.AnalyzeTable(workflow, RuleInput.OfType("order", typeof(Order)))` |
| See which cells of a table match, and which do not | `engine.ExplainTable(workflow, inputs)` |
| Evaluate one expression | `engine.EvaluateExpression<bool>("order.Quantity > 18", ("order", order))` |
| Compile an expression to a reusable delegate | `Func<Order, bool> f = engine.Compile<Order, bool>("order.Quantity > 18", "order")` |
| Format a message template | `engine.Format("Shipped {order.ShippedAt:yyyy-MM-dd}", ("order", order))` |
| Validate & warm up without runtime data | `engine.Validate(workflow, RuleInput.OfType("order", typeof(Order)))` |
| Check a single expression (with suggestions) | `engine.CheckExpression<bool>(text, RuleInput.OfType("order", typeof(Order)))` |
| Find inputs & members read by rules | `engine.GetRuleReferences(workflow, RuleInput.OfType("order", typeof(Order)))` |

## Documentation

| Guide | English | 简体中文 |
|---|---|---|
| **Getting Started** — installation, inputs, `RowSchema`, results, DI & lifecycle | [getting-started.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/getting-started.md) | [快速入门](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/getting-started.md) |
| **Workflows, Rules & Expressions** — JSON/C#, `HitPolicy`, `Guard`, `Message`, `Output`, params, nesting, injection | [workflows-and-rules.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/workflows-and-rules.md) | [工作流、规则与表达式](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/workflows-and-rules.md) |
| **Decision Tables** — cell syntax, `First`/`Collect`/`Unique`, validation, gaps & overlaps, standalone & workflow tables | [decision-tables.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/decision-tables.md) | [决策表](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/decision-tables.md) |
| **Actions & Extensibility** — built-in/custom actions, languages, input adapters, compilers | [actions-and-extensibility.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/actions-and-extensibility.md) | [动作与扩展机制](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/actions-and-extensibility.md) |
| **Validation, Rule Editors & Production** — static checks, hints, error diagnostics, lenient loading, references, JSON Schema, observers, security | [validation-and-tooling.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/validation-and-tooling.md) | [校验、规则编辑器与生产实践](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/validation-and-tooling.md) |
| **Migrating from microsoft/RulesEngine** — API mapping table & behavioral differences | [migrating-from-rulesengine.md](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/migrating-from-rulesengine.md) | [从 RulesEngine 迁移](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/zh-CN/migrating-from-rulesengine.md) |

## Performance

20 rules, each with a guard and a condition. Reproduce with:

```bash
dotnet run -c Release --project benchmark/BetterRulesEngine.Benchmarks -- --filter '*'
```

**.NET 8** (a 20-row decision table with 3 conditions per row, matching on row 14, takes **0.6 µs**):

| Scenario | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| Comparisons | 13.6 µs, 42 KB | **1.3 µs, 6 KB** |
| Nested lambdas, `Any(i => ...)` | 51 µs, 69 KB | **4.8 µs, 6 KB** |
| Rules with an output expression | 45 µs, 108 KB | **3.0 µs, 7 KB** |
| New engine and first run | 23 ms | **15 ms** |

**.NET Framework 4.8** (the same 20-row decision table takes **1.0 µs**):

| Scenario | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| Comparisons | 16.6 µs, 49 KB | **1.6 µs, 6 KB** |
| Nested lambdas, `Any(i => ...)` | 71 µs, 76 KB | **11.9 µs, 6 KB** |
| Rules with an output expression | 42 µs, 118 KB | **7.0 µs, 7 KB** |
| New engine and first run | 23 ms | **13 ms** |

The first run is dominated by parsing and compiling expressions; call `Validate` at startup to warm up rules in parallel (2,000 distinct rules warm up in ~0.35 s vs 1.5 s single-threaded).

## Known Limitations

**Avoid untyped values in expressions** (`object`, `Dictionary<string, object>`, `ExpandoObject`): comparing one with text, or misspelling an `ExpandoObject` member, can give a wrong result instead of an error, as in `microsoft/RulesEngine`. Use classes, `RowSchema`, or `AddDataRowAdapter()` for `DataRow`. See [Known Limitations & Design Choices](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/validation-and-tooling.md#known-limitations--design-choices).

## Security Notice

**Rule authors must be trusted.** Expressions can invoke methods on input objects, registered types (or `[DynamicLinqType]` types), and built-in primitives such as `Math`, including methods with side effects, and execution time/memory is not sandboxed. Do not execute untrusted rules submitted by end users. See the [Production & Security Guide](https://github.com/whynpc9/BetterRulesEngine/blob/main/docs/validation-and-tooling.md#security-and-trust-model) for hardening options.

## License

MIT — see [LICENSE](https://github.com/whynpc9/BetterRulesEngine/blob/main/LICENSE).
