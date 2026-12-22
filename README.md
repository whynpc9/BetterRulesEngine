# BetterRulesEngine

Runs existing [microsoft/RulesEngine](https://github.com/microsoft/RulesEngine) workflow configurations, faster and
behind a simpler API. Targets `netstandard2.0` and `netstandard2.1`, so it also
runs on .NET Framework.

## Rules from a table or an editor

```csharp
var rules = new RuleSet(rows.Select(r => new Rule(r.Name, r.Condition)
{
    Guard = r.Guard,      // order.Lines != null && order.Lines.Any()        skips the rule if false
    Message = r.Message,  // Order {order.Number}: {order.Total:F2} is over {limit}
}));

foreach (var hit in rules.Evaluate(("order", order), ("limit", 1000m)).ThrowIfErrors().Passed)
{
    Console.WriteLine($"{hit.RuleName}: {hit.Message}");
}
```

A rule can also compute a value with `Output = "order.Total * 0.9m"`. To pick the first rule that applies, use
`rules.Evaluate(...).FirstPassed?.Output`.

These are ordinary rule properties, so they work in workflow JSON too. With RulesEngine the same takes a parent rule
with two child rules, plus a custom action configured through `Actions.OnSuccess.Context`.

## Decision tables

Rows of conditions and outputs, for logic that business users maintain as a table. Each row becomes an ordinary rule,
so cells are ordinary expressions.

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
var hit = engine.EvaluateTable("Shipping", ("order", order)).FirstHit;   // null if no row matches
hit.Row                     // "Bulky"
hit.Get<decimal>("Cost")     // 25.00
```

| Cell | Matches when the column's value |
|---|---|
| empty or `-` | is anything |
| `>= 1000`, `!= 0` | compares so |
| `[100..1000)` | is in the range; `[ ]` include the ends, `( )` exclude them |
| `"DE", "FR"`, `1, 2, > 20` | matches any item of the list |
| `_.StartsWith("N")` | makes the condition true, `_` standing for the value |
| anything else | equals it |

Text keeps its quotes, so a misspelled name is reported rather than taken as text. A column's expression is
evaluated wherever a cell uses it, twice for a range, so compute a costly one once in `GlobalParams`. An input column `true` takes
conditions on anything, such as `order.Lines.Any(l => l.IsGift)`.

`First` returns the first matching row and does not evaluate the rows below it. If a row above the match cannot be
evaluated, `EvaluateTable` throws rather than skip it. `Collect` returns every matching row.

`Validate` reports errors by cell, also as `DecisionCellException` with `RowNumber`, `Column` and `Suggestion`:

```text
Row 2 `Bulky`, output `Cost`, cell `order.Totl`: No property or field 'Totl' exists in type 'Order'. Did you mean `Total`?
```

A table workflow can have `GlobalParams`, and `Evaluate`, `ExecuteAsync` and `GetRuleReferences` treat its rows as
rules. In C#, build a `DecisionTable` with `DecisionRow`s, or read one with `DecisionTable.FromJson`, and call
`table.Evaluate(...)` directly. Such a table is compiled on first use; to change it, make a new one.

## Workflows from RulesEngine JSON

```csharp
var engine = RuleEngine.FromJson(json, new RuleEngineOptions().AddTypes(typeof(Regex), typeof(MyHelpers)));

var result = await engine.ExecuteAsync("Discount", ("customer", customer), ("order", order));

result["GiveDiscount10"].IsSuccess
result.FirstPassed?.Output        // the rule's Output, or what its action returned
result.Failed                     // condition not met; see ErrorMessage (skipped rules are not listed)
result.Errors                     // everything that broke, at any depth
result.ThrowIfErrors();
```

## At a glance

| Need | Call |
|---|---|
| Rules and their actions | `await engine.ExecuteAsync(workflow, inputs)` |
| Rules only, synchronously | `engine.Evaluate(workflow, inputs)` |
| The matching rows of a decision table | `engine.EvaluateTable(workflow, inputs)` |
| One expression | `engine.EvaluateExpression<bool>("order.Quantity > 18", ("order", order))` |
| A message | `engine.Format("Shipped {order.ShippedAt:yyyy-MM-dd}", ("order", order))` |
| Find broken rules before they run, without data | `engine.Validate(workflow, RuleInput.OfType("order", typeof(Order)))` |
| Check what a user typed | `engine.CheckExpression<bool>(text, RuleInput.OfType("order", typeof(Order)))` |
| Find the rules that read `order.Total` | `engine.GetRuleReferences(workflow, RuleInput.OfType("order", typeof(Order)))` |

`RuleEngine` and `RuleSet` are thread-safe and keep compiled code, so **create them once and reuse them**.

An input is typed by its value. If the value may be null, or its concrete type varies (list, array, LINQ query),
fix the type with `RuleInput.Of<Order>("order", order)`.

### Rows

Describe rows from a `DataTable` or a dictionary with a schema, once. Rules can then use the columns as typed members,
and are not compiled again when other columns are null, as they are for an `ExpandoObject`.

```csharp
var schema = new RowSchema(("Number", typeof(string)), ("Total", typeof(decimal?)));   // or RowSchema.FromTable(table)

rules.Validate(schema.InputType("order"));
rules.Evaluate(schema.Input("order", row));
```

### Warm-up

The first run for new input types compiles the rules. To do that at startup, call `Validate`: it reports broken rules
and uses several threads (one if you replace `ExpressionCompiler`). For 2,000 different rules it took about 0.35 s
instead of 1.5 s.

## Building a rule editor

An error says where it is and what was probably meant, both in its message and as properties:

```csharp
var error = engine.CheckExpression<bool>("order.Totl > 1", RuleInput.OfType("order", typeof(Order)));
// ... No property or field 'Totl' exists in type 'Order' (at position 6). Did you mean `Total`?
error.Position    // 6
error.Suggestion  // "Total"
```

`GetExpressionReferences` and `GetRuleReferences` list the inputs and members that are read, such as `order.Lines.Sku`,
also through lambdas and params.

[schema/workflow.schema.json](schema/workflow.schema.json) describes the JSON format, for completion and checks in
editors. In VS Code, map your rule files to it with the `json.schemas` setting. It expects property names in the casing
shown here, although the engine itself ignores case.

## Performance

20 rules, each a guard and a condition, on .NET 8. Reproduce with
`dotnet run -c Release --project benchmark/BetterRulesEngine.Benchmarks -- --filter '*'`.

| | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| Comparisons | 13.6 µs, 42 KB | 1.3 µs, 6 KB |
| Nested lambdas, `Any(i => ...)` | 51 µs, 69 KB | 4.8 µs, 6 KB |
| Rules with an output expression | 45 µs, 108 KB | 3.0 µs, 7 KB |
| New engine and first run | 23 ms | 15 ms |

A decision table of 20 rows with three conditions each, where the 14th row is the first match, takes 0.6 µs.

The same on .NET Framework 4.8, where the decision table takes 1.0 µs:

| | RulesEngine 6.0.1 | BetterRulesEngine |
|---|---:|---:|
| Comparisons | 16.6 µs, 49 KB | 1.6 µs, 6 KB |
| Nested lambdas, `Any(i => ...)` | 71 µs, 76 KB | 11.9 µs, 6 KB |
| Rules with an output expression | 42 µs, 118 KB | 7.0 µs, 7 KB |
| New engine and first run | 23 ms | 13 ms |

The first run is dominated by parsing and compiling expressions, which both engines have to do. RulesEngine
versions from 5.0.1 to 6.0.0 also recompile action expressions on every execution, which takes milliseconds per run.

## Migrating from RulesEngine

**Configurations** need no change: JSON, Dynamic LINQ literals, params, nesting, injection, and the `OutputExpression`
and `EvaluateRule` actions. The parser is the same library, and the tests run both engines side by side.
A custom action takes one line: `AddAction("MyTemplate", c => c.Format(c.Arguments.Get<string>("template")))`.

**Code** changes as follows. `Workflow`, `Rule`, `ScopedParam`, `RuleActions` and `ActionInfo` keep their shape, so
code that builds rules only needs a different `using`.

| RulesEngine | BetterRulesEngine |
|---|---|
| `using RulesEngine.Models;` | `using BetterRulesEngine;` |
| `new RulesEngine(workflows, reSettings)` | `new RuleEngine(workflows, options)` |
| `new RuleParameter("order", order)` | `("order", order)` or `new RuleInput("order", order)` |
| `RuleParameter.Create("order", order)` | `RuleInput.Of("order", order)` |
| unnamed inputs `input1`, `input2` | `RuleInput.Positional(a, b)` |
| `ExecuteAllRulesAsync` | `ExecuteAsync` |
| `ExecuteActionWorkflowAsync` | `ExecuteRuleAsync` |
| `new RuleExpressionParser(s).Evaluate<T>(...)` | `engine.EvaluateExpression<T>(...)` |
| `ChildResults` (may be null) | `Children` (never null) |
| `ActionResult.Output`, `ActionResult.Exception` | `Output`, `OutputException` |
| `ExceptionMessage` | `Exception` for errors, `ErrorMessage` for the configured message |
| guard and condition as two child rules under `And` | `Guard` and `Expression` on one rule |
| a custom action that builds a message | `Message` on the rule, `Message` on the result |
| `CustomTypes`, `CustomActions` | `AddTypes`, `AddAction` |
| `EnableExceptionAsErrorMessage = false` | `ThrowOnError = true` |
| `UseFastExpressionCompiler` | `ExpressionCompiler = e => e.CompileFast()` |

Deliberate differences:

- `RuleInput.Of<T>` always types the input as `T`. `RuleParameter.Create<T>` did so only for null values, so members of
  a derived type need `new RuleInput(...)` or a more specific `T`.
- Unknown actions, repeated rule names and similar mistakes are reported when a workflow is added, all at once.
- Global params are computed once per execution, not once per rule.
- `$(input.Property)` with a null or unknown member is left as is; RulesEngine before 6.0.1 dropped the `$`.
- Expressions can read a dictionary but not change it: calls such as `Remove` or `TryAdd` are rejected.
- Expressions nested more than 128 levels deep are rejected, as they could overflow the stack and end the process.
  Long flat conditions are not affected.
- `EvaluateRule` reports a failure of the chained rule instead of ignoring it, and stops rules that trigger each other.
- An invalid local param of a child rule faults that child, not the whole top-level rule.
- Lower-case operators (`and`, `or`) work.

## Extending

```csharp
var options = new RuleEngineOptions()
    .AddAction("Notify", context => bus.Send(context.Evaluate<string>(context.Arguments.Get<string>("to"))))
    .AddAsyncAction("Save", async context => await db.SaveAsync(context.Result, context.CancellationToken))
    .AddLanguage("JsonLogic", new JsonLogicLanguage())   // selected by a rule's RuleExpressionType
    .AddInputAdapter(new DataRowAdapter());              // gives untyped inputs typed members
```

- `IRuleAction`: what happens after a rule. Expressions evaluated through the context are compiled once. Implement
  `Validate` to have `engine.Validate` check the action's configuration. On .NET Framework, `Validate` and both methods
  of `IRuleObserver` are required, but may be empty.
- `IExpressionLanguage`: text to expression tree. Compilation, caching and params come from the engine.
- `IInputAdapter`: input conversion. `ExpandoObject` is supported out of the box.
- `ExpressionCompiler`: expression tree to delegate.

## In production

An observer is told about every evaluated top-level rule and executed action, with the time taken and any error. Without one, nothing is measured.

```csharp
class Metrics : IRuleObserver
{
    public void OnRuleEvaluated(RuleEvent e) => histogram.Record(e.Duration.TotalMilliseconds,
        new("workflow", e.WorkflowName), new("rule", e.Result.RuleName), new("status", e.Result.Status));
}

new RuleEngineOptions().AddObserver(new Metrics());
```

`Evaluate` and `ExecuteAsync` accept a `CancellationToken`, which is checked before every rule. A running expression
cannot be interrupted.

**Rule authors must be trusted.** Expressions can call methods of the inputs, of the types you register or mark
`[DynamicLinqType]`, and of a few basic ones such as `Math`, including methods with side effects. Nothing limits the
time or memory an expression takes. Do not run rules written by the public.

## License

MIT; see the LICENSE file.
