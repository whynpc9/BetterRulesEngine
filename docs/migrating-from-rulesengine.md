# Migrating from microsoft/RulesEngine

English | [简体中文](zh-CN/migrating-from-rulesengine.md)

BetterRulesEngine is designed to run existing `microsoft/RulesEngine` workflow JSON configurations with minimal code changes — while giving you significantly faster evaluation, lower allocations, and cleaner APIs.

## JSON Configuration Compatibility

Your existing `microsoft/RulesEngine` workflow JSON files work **without modification**:
- Single workflow objects and arrays of workflows
- Dynamic LINQ expressions (`LambdaExpression` and legacy numeric `RuleExpressionType: 0`)
- `GlobalParams` and `LocalParams`
- Nested `Rules` with `Operator` (`And`, `AndAlso`, `Or`, `OrElse`)
- `WorkflowsToInject` and legacy `WorkflowRulesToInject`
- `ErrorMessage` with `$(input)` and `$(input.Property)` placeholders
- `ExpressionUtils.CheckContains(...)`
- Built-in `OutputExpression` and `EvaluateRule` actions
- `ExpandoObject` inputs

## Code & API Mapping

`Workflow`, `Rule`, `ScopedParam`, `RuleActions`, and `ActionInfo` keep their familiar shapes, so code that constructs workflows in C# usually only needs a `using` change.

| microsoft/RulesEngine | BetterRulesEngine |
|---|---|
| `using RulesEngine.Models;` | `using BetterRulesEngine;` |
| `new RulesEngine.RulesEngine(workflows, reSettings)` | `new RuleEngine(workflows, options)` |
| `new RulesEngine.RulesEngine(jsonStrings, reSettings)` | `RuleEngine.FromJson(json, options)` |
| `new RuleParameter("order", order)` | `("order", order)` or `new RuleInput("order", order)` |
| `RuleParameter.Create("order", order)` | `RuleInput.Create("order", order)` (or `RuleInput.Of("order", order)` to always use the static type) |
| Unnamed inputs (`input1`, `input2`, ...) | `RuleInput.Positional(a, b)` |
| `ExecuteAllRulesAsync(workflow, inputs)` | `ExecuteAsync(workflow, inputs)` (or sync `Evaluate(workflow, inputs)` if no actions) |
| `ExecuteActionWorkflowAsync(workflow, ruleName, inputs)` | `ExecuteRuleAsync(workflow, ruleName, inputs)` |
| `new RuleExpressionParser(settings).Evaluate<T>(...)` | `engine.EvaluateExpression<T>(...)` |
| `result.ChildResults` (may be `null`) | `result.Children` (never `null`) |
| `result.ActionResult.Output` / `.Exception` | `result.Output` / `result.OutputException` |
| `result.ExceptionMessage` | `result.Exception` for errors; `result.ErrorMessage` for the configured failure message |
| `ReSettings.CustomTypes` | `options.AddTypes(...)` |
| `ReSettings.CustomActions` | `options.AddAction(...)` / `options.AddAsyncAction(...)` |
| `ReSettings.EnableExceptionAsErrorMessage = false` | `options.ThrowOnError = true` |
| `ReSettings.NestedRuleExecutionMode` | `options.NestedRuleExecutionMode` (`All` / `Performance`) |
| `ReSettings.IsExpressionCaseSensitive` | `options.CaseSensitive` |
| `ReSettings.AutoRegisterInputType` | `options.AutoRegisterInputTypes` |
| `ReSettings.UseFastExpressionCompiler = true` | `options.ExpressionCompiler = e => e.CompileFast()` |

## Side-by-Side Migration Example

### Before (`microsoft/RulesEngine`)

```csharp
using RulesEngine.Models;
using RulesEngine.Actions;

var settings = new ReSettings
{
    CustomTypes = new[] { typeof(Regex), typeof(MyHelpers) },
    CustomActions = new Dictionary<string, Func<ActionBase>>
    {
        ["MyTemplate"] = () => new MyTemplateAction(),
    },
};

var engine = new RulesEngine.RulesEngine(new[] { workflowJson }, settings);

var results = await engine.ExecuteAllRulesAsync(
    "Discount",
    new RuleParameter("customer", customer),
    new RuleParameter("order", order));

foreach (var r in results.Where(x => x.IsSuccess))
{
    Console.WriteLine($"{r.Rule.RuleName}: {r.ActionResult.Output}");
}
```

### After (`BetterRulesEngine`)

```csharp
using BetterRulesEngine;

var options = new RuleEngineOptions()
    .AddTypes(typeof(Regex), typeof(MyHelpers))
    .AddAction("MyTemplate", ctx => ctx.Format(ctx.Arguments.Get<string>("template")));

var engine = RuleEngine.FromJson(workflowJson, options);

var result = await engine.ExecuteAsync("Discount", ("customer", customer), ("order", order));
result.ThrowIfErrors();

foreach (var r in result.Passed)
{
    Console.WriteLine($"{r.RuleName}: {r.Output}");
}
```

## Simplifying Old Patterns After Migration

Once migrated, you can optionally simplify verbose `RulesEngine` patterns:

| Old pattern in RulesEngine | Simpler BetterRulesEngine equivalent |
|---|---|
| Parent `And` rule with 2 child rules to guard a null check | Single rule with `Guard` and `Expression` |
| `Actions.OnSuccess` with `OutputExpression` | `Output` property directly on `Rule` (works in sync `Evaluate` too) |
| Custom action just to format a message string | `Message` property directly on `Rule` (`{order.Total:F2}`) |
| Formatting or evaluating more for a rule from its inputs and params | `result.Format(template)` / `result.Evaluate<T>(expression)` on its `RuleResult` |
| Wrapping a flat list of database rules in a dummy `Workflow` | `new RuleSet(rules, options)` |
| Long list of mutually exclusive tier rules | `DecisionTable` with `HitPolicy.First` |
| Prioritized rules of which only the first match is used | `HitPolicy.First` or `HitPolicy.FirstPassed` on the `RuleSet` or `Workflow` |
| Filtering out malformed database rules before loading | `RuleEngineOptions.InvalidRules = InvalidRuleMode.Fault` |

## Deliberate Behavioral Differences

Keep these intentional differences in mind when migrating:

1. **`RuleInput.Of<T>` always fixes the type to `T`.**
   In `RulesEngine`, `RuleParameter.Create<T>` only used `T` when the value was `null`. In BetterRulesEngine, `RuleInput.Of<T>` always exposes `T` to expressions; if expressions access members of a derived runtime type, use `RuleInput.Create(name, value)`, which works as `RuleParameter.Create<T>` did, or a more specific `T`.
2. **Eager structural validation.**
   Unknown actions, unregistered expression languages, duplicate rule names, and invalid operators are reported all at once when a workflow is added (`WorkflowValidationException`), rather than failing later at runtime. `InvalidRules = InvalidRuleMode.Fault` [loads the valid rules anyway](validation-and-tooling.md#loading-rules-that-may-be-invalid).
3. **`GlobalParams` are computed once per execution.**
   In BetterRulesEngine, `GlobalParams` are evaluated once per workflow run and shared across all rules (instead of recomputed per rule).
4. **Unresolved `$(...)` placeholders in `ErrorMessage` are preserved.**
   `$(input.Property)` with a null or unknown member is left intact as `$(input.Property)`. (`RulesEngine` prior to 6.0.1 dropped the `$`.)
5. **Dictionaries are read-only inside expressions.**
   Expressions can read dictionary entries, but mutating methods such as `Remove` or `TryAdd` are rejected.
6. **Expression nesting depth is capped at 128.**
   Expressions nested more than 128 levels deep are rejected to avoid crashing the process with a `StackOverflowException`. Long flat conditions (`a && b && c && ...`) are unaffected.
7. **`EvaluateRule` propagates failures and blocks cycles.**
   Failures in a chained rule are reported as action errors instead of ignored, and mutually recursive `EvaluateRule` chains stop after 64 levels.
8. **Child `LocalParams` errors are isolated.**
   An invalid `LocalParams` expression on a child rule faults that child rule instead of faulting the entire top-level rule.
9. **Lowercase logical operators are accepted.**
   `"and"`, `"andalso"`, `"or"`, and `"orelse"` work in addition to PascalCase.
10. **A failing expression is explained, by evaluating it once more.**
    Methods it calls run again; see [Finding Out Why an Expression Failed](validation-and-tooling.md#finding-out-why-an-expression-failed). `EvaluateExpression` and `Format` throw a `RuleException` with the original exception as `InnerException`.
11. **Expressions cannot use reflection.**
    `order.GetType().Name` works, but `order.GetType().Assembly` and other members that lead to more types are rejected, unless `AllowReflection` is set. See [Security and Trust Model](validation-and-tooling.md#security-and-trust-model).
