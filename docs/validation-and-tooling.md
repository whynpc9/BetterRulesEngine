# Validation, Rule Editors & Production Guide

English | [简体中文](zh-CN/validation-and-tooling.md)

This guide covers building rich rule-authoring experiences (static validation, inline error diagnostics, reference tracking, JSON Schema) and running BetterRulesEngine reliably in production (observability, cancellation, caching, warm-up, and security).

## Static Validation Without Runtime Data

Validate workflows at startup, in CI pipelines, or before saving edits from a UI — without needing real data objects:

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

What `Validate` checks:
- `GlobalParams` and `LocalParams`
- Every rule's `Guard`, `Expression`, `Message`, `Output`, and nested child rules
- Built-in actions and custom `IRuleAction` implementations that implement `Validate(ActionValidationContext)`
- Every input column, `When` condition cell, and `Then` output cell of a `DecisionTable` (returned as `DecisionCellException`). To find gaps, overlaps and unreachable rows, use [`AnalyzeTable`](decision-tables.md#finding-gaps-overlaps-and-unreachable-rows)

For `DataTable` / dictionary inputs, pass `schema.InputType("order")` from `RowSchema` (or `RowSchema.FromTable(dataTable, allColumnsNullable: true).InputType("order")` when using `AddDataRowAdapter()`).

## Building a Rule Editor

### Checking Single Expressions with Position & Suggestions

Use `CheckExpression<T>` to give users instant feedback as they type:

```csharp
RuleExpressionException? error = engine.CheckExpression<bool>(
    "order.Totl > 100",
    RuleInput.OfType("order", typeof(Order)));

if (error != null)
{
    Console.WriteLine(error.Message);
    // Exception while parsing expression `order.Totl > 100` - No property or field 'Totl' exists in type 'Order' (at position 6). Did you mean `Total`?

    int? pos = error.Position;          // 6 (0-based index into expression)
    string? suggestion = error.Suggestion; // "Total"
}
```

`CheckExpression<T>` returns `null` when the expression is valid.

Where another name is not enough, because `.` or `[ ]` does not fit the value, `error.Hint` says what to write instead. It is also part of the message, and `DecisionCellException` has it too:

| Expression | `Hint` |
|---|---|
| `order.Lines.Sku == "A"` | `order.Lines` is a list. Use `order.Lines[0].Sku` for its first item, or `order.Lines.Any(x => x.Sku == ...)` to look for one that matches. |
| `order["Total"] > 1` | Use `order.Total`. |
| `order.Tags[region] == "EU"` | A key that is text needs quotes: `order.Tags["region"]`. |
| `order.ShippedAt.Year > 2020` | `order.ShippedAt` may be null. Check `order.ShippedAt != null`, then use `order.ShippedAt.Value.Year`. |
| `row["Total"] > 1`, with a `Dictionary<string, object>` | The type of `row["Total"]` is not known in advance. Convert it first: `int(row["Total"])`. |

A custom language can set `Hint` on the `ExpressionParseException` it throws.

### Dependency & Impact Analysis (`GetRuleReferences` / `GetExpressionReferences`)

Find out which inputs and member paths a rule or expression actually reads — including paths traversed through lambdas (`order.Lines.Any(l => l.Sku == "A")`), `GlobalParams`, `LocalParams`, `Message`, `Output`, `ErrorMessage`, decision table cells, and validated actions:

```csharp
// For a single expression
ExpressionReferences exprRefs = engine.GetExpressionReferences(
    "order.Lines.Any(l => l.Sku == \"ABC\") && customer.Tier == \"Gold\"",
    RuleInput.OfType("order", typeof(Order)),
    RuleInput.OfType("customer", typeof(Customer)));

// exprRefs.Inputs  -> ["customer", "order"]
// exprRefs.Members -> ["customer.Tier", "order.Lines", "order.Lines.Sku"]

// For an entire workflow (or RuleSet)
IReadOnlyList<RuleReferences> workflowRefs = engine.GetRuleReferences(
    "Discount",
    RuleInput.OfType("order", typeof(Order)),
    RuleInput.OfType("customer", typeof(Customer)));

foreach (var ruleRef in workflowRefs)
{
    Console.WriteLine($"{ruleRef.RuleName}: reads {string.Join(", ", ruleRef.Members)}");
    // ruleRef.Errors lists any expressions in this rule that failed to parse
}
```

This is useful for:
- Finding which rules are impacted before renaming or deprecating a model property
- Loading only the database columns / projections that active rules actually reference
- Auditing which fields business rules depend on

### JSON Schema for Editors

The NuGet package includes `schema/workflow.schema.json` (also available in the repository at [`schema/workflow.schema.json`](../schema/workflow.schema.json)). It covers single workflows, workflow arrays, rules, guards, messages, actions, and decision tables.

In **VS Code**, map your rule files in `.vscode/settings.json`:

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

Or add `$schema` directly at the top of a single-workflow JSON file:

```json
{
  "$schema": "https://raw.githubusercontent.com/whynpc9/BetterRulesEngine/main/schema/workflow.schema.json",
  "WorkflowName": "Shipping",
  "Rules": []
}
```

> Note: The schema expects PascalCase property names as documented, although `RuleEngine` itself parses JSON case-insensitively.

## Observability (`IRuleObserver`)

Attach one or more `IRuleObserver` instances via `RuleEngineOptions.AddObserver` to emit metrics, structured logs, or traces for every top-level rule evaluation and every executed action. When no observer is registered, no timestamps are recorded (zero overhead).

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

Key behaviors of `IRuleObserver`:
- `OnRuleEvaluated` is called for every evaluated **top-level** rule (inspect child results via `e.Result.Children`). It is not called if `ThrowOnError = true` aborted the rule with an exception.
- `OnActionExecuted` is called for every executed action on both top-level and child rules.
- `e.Duration` includes expression compilation time on the first run for a new input shape.
- Observers run synchronously on the evaluation thread, so keep them fast, thread-safe, and non-throwing.
- On `.NET Framework` (`netstandard2.0`), both `OnRuleEvaluated` and `OnActionExecuted` must be implemented explicitly (leave empty if unused).

## Cancellation

`Evaluate`, `EvaluateTable`, `ExecuteAsync`, and `ExecuteRuleAsync` all accept a `CancellationToken`:

```csharp
var result = await engine.ExecuteAsync(
    "Discount",
    new RuleInput[] { ("order", order), ("customer", customer) },
    cancellationToken);
```

- The token is checked before every rule (or decision table row) and before every action, and is forwarded to `ActionContext.CancellationToken`.
- A single expression already executing on the CPU cannot be interrupted mid-expression.

## Error Handling Modes

BetterRulesEngine supports two error-handling styles:

1. **Result-based *(default, `ThrowOnError = false`)*:**
   - Rules that fail to compile or throw at runtime produce `RuleStatus.Faulted` with `RuleResult.Exception` set.
   - Other rules in the workflow continue evaluating.
   - Check `result.Errors` or call `result.ThrowIfErrors()` to throw an `AggregateException` if anything failed at any depth (including messages, outputs, and actions).

2. **Fail-fast (`ThrowOnError = true`):**
   - Throws `RuleException` immediately when a rule cannot be compiled or evaluated.
   - Note: Action errors are always captured in `RuleResult.OutputException` (and `result.Errors`).

## Loading Rules That May Be Invalid

By default, one rule with an invalid definition (no expression, a repeated name, an unknown operator, action or language) prevents everything that is added with it from being loaded. If rules come from a database that users edit, you may prefer to load the rest:

```csharp
var options = new RuleEngineOptions { InvalidRules = InvalidRuleMode.Fault };
var rules = new RuleSet(rows.Select(ToRule), options);

foreach (RuleLoadError error in rules.LoadErrors) // for a workflow: engine.GetLoadErrors("Discount")
{
    logger.LogWarning("{Error}", error); // error.Rule is the Rule you passed in, error.Errors the list of problems
}
```

- An invalid rule is not dropped. It is `Faulted` whenever it is evaluated, just like a rule whose expression does not compile, so `result.Passed` holds the valid rules, and [`HitPolicy.First`](workflows-and-rules.md#stopping-at-the-first-match-hitpolicy) does not silently pick a rule below it.
- `result.ThrowIfErrors()` and `ThrowOnError = true` therefore throw when they reach it.
- Of rules with the same name, the first is kept and the later ones are invalid, even if the first has another problem. This includes names repeated by an injected workflow.
- An invalid child rule faults only itself, not its group.
- `LoadErrors` does not cover expressions, which need the input types. `Validate` reports both.
- Problems of a workflow itself, malformed JSON, and all problems of a `DecisionTable` still throw.

## Finding Out Why an Expression Failed

A `null` somewhere in a long condition is reported with the part that is null and, inside a lambda, the list item it happened on:

```text
Error while executing rule : Region - `order.Customer.Address` is null, so `.Country` cannot be read.
Error while executing rule : Gifts - `l.Sku` is null for l = order.Lines[3], so `.StartsWith("G")` cannot be called.
Error in global params for rule `Rate` - param `share`: `100 / order.Quantity` failed: Attempted to divide by zero.
Row 2 `Bulky`, input `order.Number`, cell `_.StartsWith("X")`: `order.Number` is null, so `.StartsWith("X")` cannot be called.
```

The same details are available as properties:

```csharp
var error = (RuleException)result["Gifts"].Exception!; // or OutputException for a message, output, or action

string? expression = error.Expression;      // the expression at fault: condition, guard, param, output, or part of a message
string? reason = error.Failure?.Message;    // `l.Sku` is null for l = order.Lines[3], so `.StartsWith("G")` cannot be called.
string? part = error.Failure?.Part;         // l.Sku.StartsWith("G")
var values = error.Failure?.Values;         // l.Sku: null, l: the order line
Exception? original = error.InnerException; // NullReferenceException
```

`RuleException` thrown by `EvaluateExpression`, delegates from `Compile`, `Format` (on `RuleEngine`, `RuleResult`, and `ActionContext`), and `RuleResult.Evaluate<T>` carries `Failure` in the same way.

- **No cost until something fails.** The failed expression is then evaluated once more, step by step, so **methods it calls run again**. A failure takes about twice as long as without the explanation.
- **No guessing.** If the second run does not fail in the same way, `Failure` is `null` and the message is that of the original exception. The same goes for custom languages that assign variables or loop, and for expressions that timed out or were canceled.
- **Data stays out of the explanation.** It names what was read but adds no values. `Failure.Values` holds the data itself, so take care before you log it.
- Set `RuleEngineOptions.ExplainErrors = false` to turn this off. Every method is then called only as often as the expressions say, whether they fail or not. Choose this if a method has side effects or is expensive.
- **Only what failed runs again.** Rules, guards and params that were skipped or not reached are never run for the sake of an explanation.

Even without a failure, an expression is not a guarantee of a single call: a range cell such as `[1..10)` in a decision table reads its input column twice. Methods used in rules are best free of side effects.

## Warm-Up & Caching Best Practices

- **Reuse `RuleEngine` / `RuleSet`:** Keep them as singletons or long-lived cached instances.
- **Warm up at startup:** Call `engine.Validate(workflow, RuleInput.OfType(...))` during application startup. Compiled delegates are retained in the engine's cache, and large workflows compile in parallel across CPU cores (unless `ExpressionCompiler` was replaced).
- **Avoid input-type cache churn:**
  - Use `RuleInput.Of<T>` when an input may be `null` or have varying concrete collection types (`List<T>`, `T[]`, LINQ iterators).
  - Use `RowSchema` instead of `ExpandoObject` for `DataRow` and dictionaries with nullable columns. If `DataRow` columns are not known in advance, `AddDataRowAdapter()` shares compiled plans across tables with identical columns.
- **Bounded memory:** `RuleEngineOptions.MaxCachedExpressions` (default `4096`) bounds per-engine caches for ad-hoc expressions and distinct input shapes so dynamically generated expressions cannot leak unbounded memory.

## Changing Workflows While Rules Run

`AddWorkflow`, `AddOrUpdateWorkflow`, `RemoveWorkflow` and `ClearWorkflows` are safe to call at any time, and each takes effect as a whole. An execution keeps the definitions it started with, including those of injected workflows and of rules chained with `EvaluateRule`. The next execution sees the new ones.

Two things are outside of that guarantee: a custom action that calls `context.Engine`, and several calls of your own that belong together. If those need one consistent set of definitions, or if you want to check new definitions before anyone uses them, build a new engine and swap it:

```csharp
var next = RuleEngine.FromJson(json, options);
var errors = next.Validate("Discount", RuleInput.OfType("order", typeof(Order))); // also warms it up
if (errors.Count == 0) _engine = next; // a volatile field; callers read it once per request
```

## Known Limitations & Design Choices

**Avoid untyped values in expressions** (`object`, `Dictionary<string, object>`, `ExpandoObject`). Some mistakes with them give a wrong result rather than an error, as they do in `microsoft/RulesEngine`:

| Expression | Result |
|---|---|
| `row["Name"] == "abc"`, with a `Dictionary<string, object>` | Can be `false` although the text is equal: values typed as `object` are compared by reference. `string(row["Name"]) == "abc"` compares the text. |
| `order.Totl == null`, with an `ExpandoObject` that has `Total` | `true`: a misspelled member is `null`. |

This is by design. Expressions are bound to the types known when they are compiled, which is what makes them fast and lets `Validate` find mistakes without data; untyped values offer neither. Use classes, or describe the data with a [`RowSchema`](getting-started.md#working-with-datatable-datarow-dictionaries-and-expandoobject) (or `AddDataRowAdapter()` for `DataRow`), which avoids the first mistake and reports the second.

**Do not change inputs while rules run**, neither from another thread nor in a method or property that an expression calls. If a `List<T>` changes while `Any`, `All`, `Count` or `Sum` loops over it, directly or after a `Where`, .NET Framework usually reports an `InvalidOperationException`, but .NET 5 and later do not notice, much as with LINQ itself since .NET 9: added items are skipped, and removed ones may be seen as `null` or as they were. If an object is shared, such as one in a cache, replace it instead of changing it, or pass a copy.

## Security and Trust Model

**Rule authors must be trusted.**

BetterRulesEngine compiles and executes expressions directly on the CLR:
- Expressions can call public methods on input objects, registered types (`AddTypes`), types marked `[DynamicLinqType]`, and core primitives such as `Math` — including methods with side effects.
- Expression CPU time and memory allocation are not sandboxed.
- **Do not run rules written by untrusted end users.**

Built-in safeguards and hardening options:
- **Restrict callable types:** Set `AutoRegisterInputTypes = false` so expressions can only call static/constructor methods on types you explicitly pass to `AddTypes(...)` (note: instance methods on input objects themselves remain callable).
- **Pass minimal DTOs:** Pass dedicated read-only DTOs / records as rule inputs instead of domain entities with services, `DbContext`, or mutating methods attached.
- **No reflection:** Of a type, such as `order.GetType()`, expressions can only read `Name`, `FullName` and `Namespace`, compare it and call `ToString()`. Anything else is rejected, as it would lead to every loaded type and its methods. For untyped values this is checked when the rule runs, not by `Validate`. Set `AllowReflection = true` to permit it. Your own methods can use reflection either way, so do not register any that load types or call methods by name.
- **Read-only dictionaries:** Mutating calls on dictionaries (such as `Remove` or `TryAdd`) are rejected automatically.
- **Nesting depth limit:** Expressions nested more than 128 levels deep are rejected to prevent stack overflow crashes.
- **Action cycle limit:** `EvaluateRule` chaining is capped at 64 levels deep.
