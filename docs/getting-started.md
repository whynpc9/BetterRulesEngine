# Getting Started

English | [简体中文](zh-CN/getting-started.md)

This guide walks through installing the `BetterRulesEngine` NuGet package, passing inputs, reading results, and registering the engine properly in your application.

## Installation & Supported Frameworks

Install via the .NET CLI:

```bash
dotnet add package BetterRulesEngine
```

Or via PackageReference in your `.csproj`:

```xml
<PackageReference Include="BetterRulesEngine" Version="0.2.1" />
```

`BetterRulesEngine` multi-targets **`netstandard2.0`** and **`netstandard2.1`**, so it works across:

- .NET 8, .NET 9, .NET 10+
- .NET Core 2.0+
- .NET Framework 4.6.1+ (including 4.8)

Dependencies are minimal: `System.Linq.Dynamic.Core` and `System.Text.Json`.

## Choosing the Right Entry Point

BetterRulesEngine gives you three entry points depending on how your rules are structured:

| Type | Best for |
|---|---|
| `RuleSet` | A flat list of rules (e.g. loaded from a database table or rule editor) without workflow names or injection. |
| `RuleEngine` | One or more named `Workflow`s (from JSON or C#), workflow injection, actions, single expressions, and templates. |
| `DecisionTable` | Tabular conditions & outputs — either standalone (`table.Evaluate(...)`) or inside `Workflow.DecisionTable` (`engine.EvaluateTable(...)`). |

## Your First Rules

### Using `RuleSet`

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

### Using `RuleEngine`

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

// Synchronous evaluation (rules + Message + Output, no actions):
var evalResult = engine.Evaluate("Discount", ("order", order));

// Asynchronous evaluation (rules + OnSuccess / OnFailure actions):
var execResult = await engine.ExecuteAsync("Discount", ("order", order));
```

## Passing Inputs (`RuleInput`)

Rules reference inputs by name. `RuleInput` supports several convenient ways to supply them:

```csharp
// 1. Named tuples (implicit conversion to RuleInput)
engine.Evaluate("Discount", ("order", order), ("limit", 1000m));

// 2. Explicit RuleInput constructor
engine.Evaluate("Discount", new RuleInput("order", order));

// 3. Fixed static type — IMPORTANT for nullable values or varying concrete types
engine.Evaluate("Discount",
    RuleInput.Of<Customer?>("customer", maybeNullCustomer),
    RuleInput.Of<IReadOnlyList<OrderLine>>("lines", lines));

// 4. Runtime type, or the static type when the value is null (like RuleParameter.Create)
engine.Evaluate("Discount", RuleInput.Create("customer", maybeNullCustomer));

// 5. Positional inputs (named input1, input2, ... like microsoft/RulesEngine)
engine.Evaluate("LegacyWorkflow", RuleInput.Positional(customer, order));

// 6. Dictionary / key-value pairs
var map = new Dictionary<string, object?> { ["order"] = order, ["limit"] = 1000m };
engine.Evaluate("Discount", RuleInput.From(map));
```

### Why `RuleInput.Of<T>` Matters

Compiled expression plans are cached per set of input names and types. By default, `("order", order)` uses the runtime type of `order`.

Use `RuleInput.Of<T>(name, value)` whenever:

1. **The value can be `null`** — otherwise a `null` value is typed as `object`, and member access like `customer.Tier` will fail to compile.
2. **The runtime concrete type varies** — for example, sometimes you pass a `List<Line>`, sometimes a `Line[]`, sometimes a LINQ iterator. Fixing the type to `IEnumerable<Line>` or `IReadOnlyList<Line>` avoids recompiling the workflow for every concrete type.

> Note: `RuleInput.Of<T>` always exposes the static type `T` to expressions (even when the runtime object is a derived type).

Use `RuleInput.Create(name, value)` instead when the value can be `null` *and* expressions need members of its derived runtime type. It exposes the runtime type of a non-null value, and `T` only for `null`. Two things to keep in mind:

- The workflow is compiled again for each concrete type, so prefer `RuleInput.Of<T>` for collections and other values whose type varies.
- When the value is `null`, only `T` is known. An expression that uses a member only the derived type has then fails to compile, even behind a null check.

### Working with `DataTable`, `DataRow`, Dictionaries, and `ExpandoObject`

> Prefer typed inputs. Untyped values can give wrong results without an error; see [Known Limitations](validation-and-tooling.md#known-limitations--design-choices).

- **`ExpandoObject`** works out of the box — properties are adapted to typed members automatically. However, if different rows have `null` in different columns, each null pattern produces a different dynamic shape and triggers recompilation.
- **`RowSchema`** solves this for `DataRow` and `IDictionary<string, object?>` rows by defining column names and types once:

```csharp
// Define once and reuse (thread-safe)
var schema = new RowSchema(
    ("Number", typeof(string)),
    ("Total", typeof(decimal?)), // nullable type for optional columns
    ("Country", typeof(string)));

// Or infer directly from a DataTable (columns with AllowDBNull become Nullable<T>)
var tableSchema = RowSchema.FromTable(dataTable);

// Or treat every column as optional, if AllowDBNull cannot be trusted (ad-hoc SQL, CSV imports, pivoted tables)
var lenientSchema = RowSchema.FromTable(dataTable, allColumnsNullable: true);

// Validate without runtime data
var errors = rules.Validate(schema.InputType("order"));

// Evaluate a DataRow or Dictionary<string, object?>
var dict = new Dictionary<string, object?> { ["Number"] = "ORD-1", ["Total"] = 250m, ["Country"] = "DE" };
var result = rules.Evaluate(schema.Input("order", dict));
var rowResult = rules.Evaluate(tableSchema.Input("order", dataRow));
```

`RowSchema` also converts compatible column values (such as string-to-enum or numeric conversions using `CultureInfo.InvariantCulture`), ignores extra columns not in the schema, and throws `ArgumentException` if a non-nullable column is missing or `DBNull`.

If the columns are not known in advance (ad-hoc SQL, imports, pivoted tables), let the engine take them from each row's table instead:

```csharp
var options = new RuleEngineOptions().AddDataRowAdapter();
var rules = new RuleSet(new[] { new Rule("Large", "order.Total > 100") }, options);

var result = rules.Evaluate(("order", dataRow));
var errors = rules.Validate(RowSchema.FromTable(dataTable, allColumnsNullable: true).InputType("order"));
```

- Tables with the same columns share the compiled rules. Different columns, or a different order, compile them again.
- Every column can be `null`, whatever its `AllowDBNull` says. Write `order.OnHold == true` for a `bool` column.
- `order["Total"]` no longer works for these rows; write `order.Total`.
- Only a `DataRow` that is itself an input is converted, not a `DataTable` or a list of rows.

## Reading Results

`Evaluate` and `ExecuteAsync` return a `WorkflowResult` (which implements `IReadOnlyList<RuleResult>` in rule definition order):

```csharp
var result = engine.Evaluate("Discount", ("order", order));

// Throw AggregateException if any rule, message, output, or action faulted at any depth
result.ThrowIfErrors();

// Quick checks
bool any = result.AnyPassed;
bool all = result.AllPassed;
RuleResult? first = result.FirstPassed;

// Look up a specific top-level rule by name
RuleResult vip = result["VipFreeShipping"];

// Filter by outcome
foreach (var r in result.Passed) { /* Status == RuleStatus.Passed */ }
foreach (var r in result.Failed) { /* Status == RuleStatus.Failed (excludes Skipped and Faulted) */ }
foreach (var err in result.Errors) { /* Every error across rules, children, messages, outputs, and actions */ }
```

### `RuleStatus` Values

| Status | Meaning |
|---|---|
| `RuleStatus.Passed` | Condition evaluated to `true`. `IsSuccess` is `true`. `Message` and `Output` are populated (if configured). |
| `RuleStatus.Failed` | Condition evaluated normally to `false`. `ErrorMessage` is populated (if configured). |
| `RuleStatus.Skipped` | The rule's `Guard` evaluated to `false`; the main expression was not evaluated. Not included in `result.Failed`. |
| `RuleStatus.Faulted` | The rule definition is invalid (with `InvalidRuleMode.Fault`), or compilation/runtime evaluation failed. See `result.Exception`. |

Note that if evaluating a rule's `Message`, `Output`, or action (`OnSuccess` or `OnFailure`) fails, the error is captured in `result.OutputException` (and surfaced in `result.Errors` with `RuleError.IsOutputError == true`).

## Lifecycle, Thread Safety & Dependency Injection

`RuleEngine` and `RuleSet` are **thread-safe** and cache compiled expressions internally. Creating a new `RuleEngine` on every HTTP request forces expressions to be parsed and compiled repeatedly.

The inputs are yours: [do not change them while rules run](validation-and-tooling.md#known-limitations--design-choices).

**Always create the engine once and reuse it.**

### ASP.NET Core / `Microsoft.Extensions.DependencyInjection`

```csharp
builder.Services.AddSingleton(sp =>
{
    var json = File.ReadAllText("rules/discounts.json");
    var options = new RuleEngineOptions()
        .AddTypes(typeof(Regex));

    var engine = RuleEngine.FromJson(json, options);

    // Optional: validate and warm up compiled delegates at startup
    var errors = engine.Validate("Discount", RuleInput.OfType("order", typeof(Order)));
    if (errors.Count > 0)
    {
        throw new InvalidOperationException(
            "Invalid discount rules:\n" + string.Join("\n", errors.Select(e => e.Message)));
    }

    return engine;
});
```

### Updating Workflows at Runtime (Hot Reload)

You can safely add, replace, or remove workflows on a live `RuleEngine` without stopping traffic — the workflow registry is swapped atomically so in-flight evaluations finish with a consistent snapshot:

```csharp
// Add new workflows (fails if a workflow with the same name already exists)
engine.AddWorkflow(Workflow.ParseJson(newWorkflowJson));

// Add or replace existing workflows atomically
engine.AddOrUpdateWorkflow(Workflow.ParseJson(updatedWorkflowJson));

// Inspect or remove
bool exists = engine.ContainsWorkflow("Discount");
IReadOnlyCollection<string> names = engine.WorkflowNames;
engine.RemoveWorkflow("Discount");
engine.ClearWorkflows();
```

## Next Steps

- [Workflows, Rules & Expressions](workflows-and-rules.md) — learn about `HitPolicy`, `Guard`, `Message`, `Output`, nested rules, params, and workflow injection.
- [Decision Tables](decision-tables.md) — model tabular rules cleanly.
- [Actions & Extensibility](actions-and-extensibility.md) — build custom actions, expression languages, and input adapters.
- [Validation, Rule Editors & Production](validation-and-tooling.md) — validate rules without data, diagnose expression failures, load invalid rules leniently, wire up JSON Schema, and add metrics/logging.
