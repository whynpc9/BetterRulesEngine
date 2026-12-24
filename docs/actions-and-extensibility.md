# Actions & Extensibility

English | [简体中文](zh-CN/actions-and-extensibility.md)

BetterRulesEngine lets you attach actions to rules when they pass or fail, and provides clean extension points for custom actions, expression languages, input adapters, and expression compilers.

## Running Rules With Actions

| Method | Behavior |
|---|---|
| `engine.Evaluate(workflow, inputs)` | Synchronous. Evaluates rules, `Message`, and `Output`, **without** running `Actions`. |
| `await engine.ExecuteAsync(workflow, inputs)` | Evaluates rules, then runs `Actions.OnSuccess` / `Actions.OnFailure` for each rule (**children first**, then parent). |
| `await engine.ExecuteRuleAsync(workflow, ruleName, inputs)` | Evaluates a single enabled top-level rule and runs **only its own** action (not its children's actions). |

An action's return value is stored in `RuleResult.Output`. If an action throws (other than cancellation via `CancellationToken`), the exception is wrapped in a `RuleException` and stored in `RuleResult.OutputException` (also visible via `WorkflowResult.Errors`).

> **Note:** `Rule.Output` and `Rule.Actions.OnSuccess` both produce `RuleResult.Output`, so you cannot set both on the same rule.

## Built-In Actions

BetterRulesEngine includes two built-in actions matching `microsoft/RulesEngine`:

### 1. `OutputExpression`

Evaluates `Context.Expression` and sets `RuleResult.Output` to its value:

```json
{
  "RuleName": "ApplyDiscount",
  "Expression": "order.Total >= 100m",
  "Actions": {
    "OnSuccess": {
      "Name": "OutputExpression",
      "Context": {
        "Expression": "order.Total * 0.9m"
      }
    }
  }
}
```

> Tip: For new rules, you can write `"Output": "order.Total * 0.9m"` directly on the rule, which also works in synchronous `Evaluate(...)`.

### 2. `EvaluateRule`

Chains execution to another top-level rule in the same or another workflow and returns its action output:

```json
{
  "RuleName": "TriggerBonus",
  "Expression": "customer.Tier == \"Gold\"",
  "Actions": {
    "OnSuccess": {
      "Name": "EvaluateRule",
      "Context": {
        "WorkflowName": "Bonuses",
        "RuleName": "GoldBonus",
        "InputFilter": ["order", "customer"],
        "AdditionalInputs": [
          { "Name": "bonusRate", "Expression": "0.15m" }
        ]
      }
    }
  }
}
```

- `WorkflowName` *(required)* and `RuleName` *(required)*: target workflow and top-level rule.
- `InputFilter` *(optional)*: list of input/param names to forward. If omitted, all inputs and params in scope are forwarded.
- `AdditionalInputs` *(optional)*: list of `{ "Name", "Expression" }` evaluated in the current rule's scope and added to the chained call.
- **Safety & errors:** Chaining depth is capped at **64** to prevent infinite recursion / stack overflow, and any error in the chained rule is propagated as an action error instead of silently swallowed.
- **Updates while rules run:** a chained rule comes from the same definitions as the rule that triggered it, even if `AddOrUpdateWorkflow` or `RemoveWorkflow` is called in between. See [Changing Workflows While Rules Run](validation-and-tooling.md#changing-workflows-while-rules-run).

## Writing Custom Actions

### Inline Actions (Quickest)

Register synchronous or asynchronous delegates directly on `RuleEngineOptions`:

```csharp
var options = new RuleEngineOptions()
    .AddAction("FormatNote", ctx =>
    {
        var template = ctx.Arguments.Get<string>("template");
        return ctx.Format(template);
    })
    .AddAsyncAction("Notify", async ctx =>
    {
        var recipient = ctx.Evaluate<string>(ctx.Arguments.Get<string>("toExpression"));
        var body = ctx.Format(ctx.Arguments.Get<string>("body"));
        await notifier.SendAsync(recipient, body, ctx.CancellationToken);
        return recipient;
    });
```

### Full `IRuleAction` (With Static Validation & Reference Tracking)

Implement `IRuleAction` when you want `engine.Validate(...)` to check your action's configured expressions ahead of time and `engine.GetRuleReferences(...)` to include the fields your action reads:

```csharp
using System.Threading.Tasks;
using BetterRulesEngine;

public sealed class WebhookAction : IRuleAction
{
    private readonly IWebhookClient _client;

    public WebhookAction(IWebhookClient client) => _client = client;

    public async ValueTask<object?> ExecuteAsync(ActionContext context)
    {
        var url = context.Arguments.Get<string>("url");
        var payload = context.Arguments.TryGet<string>("payloadExpression", out var expr)
            ? context.Evaluate<object?>(expr)
            : context.Format(context.Arguments.Get<string>("messageTemplate"));

        await _client.PostAsync(url, payload, context.CancellationToken);
        return payload;
    }

    public void Validate(ActionValidationContext context)
    {
        // Ensures required arguments exist and expressions/templates are valid at Validate() time
        _ = context.Arguments.Get<string>("url");

        if (context.Arguments.TryGet<string>("payloadExpression", out var expr))
            context.CheckExpression<object?>(expr);
        else
            context.CheckTemplate(context.Arguments.Get<string>("messageTemplate"));
    }
}
```

Register it once on `RuleEngineOptions`:

```csharp
var options = new RuleEngineOptions()
    .AddAction("Webhook", new WebhookAction(webhookClient));
```

### `ActionContext` Capabilities

- `context.Arguments.Get<T>(name)` / `TryGet<T>(name, out var value)`: Case-insensitive lookup with automatic JSON deserialization to `T`.
- `context.Evaluate<T>(expression)`: Evaluates an expression over the rule's inputs, `GlobalParams`, and `LocalParams`. **Compiled once and cached automatically.** Throws `RuleExpressionException` if invalid, or `RuleException` (with `Failure` and `InnerException`) if evaluation fails; if unhandled, those details are preserved on `RuleResult.OutputException`.
- `context.Format(template)`: Formats a `{expr}` / `{expr:format}` template in the rule's scope (with the same exception behavior as `Evaluate<T>`).
- `context.Result`: The `RuleResult` that triggered this action.
- `context.Engine`: The owning `RuleEngine`. What you call on it uses its current workflows, which may have been updated since the execution started.
- `context.CancellationToken`: Cancellation token passed to `ExecuteAsync`.

> **Thread safety:** A single `IRuleAction` instance serves all concurrent executions — keep it stateless or thread-safe.
>
> **.NET Framework (`netstandard2.0`) note:** Default interface methods do not exist on `netstandard2.0`, so `IRuleAction.Validate` must be explicitly implemented (it can have an empty body if unused).

## Custom Expression Languages (`IExpressionLanguage`)

You can plug in additional expression syntaxes (such as JSON Logic, CEL, or a domain-specific DSL) by implementing `IExpressionLanguage`. You only parse text into a `System.Linq.Expressions.Expression` — BetterRulesEngine handles compilation, caching, parameters, guards, and validation:

```csharp
using System.Linq.Expressions;
using BetterRulesEngine;

public sealed class SimpleKeyEqualsLanguage : IExpressionLanguage
{
    public Expression Parse(ExpressionSource source)
    {
        // Reference the ParameterExpression instances from source.Parameters
        // Throw ExpressionParseException(message, position, suggestion) { Hint = ... } on syntax errors
        ...
    }
}
```

Register the language and select it via `RuleExpressionType` on a workflow or individual rule:

```csharp
var options = new RuleEngineOptions()
    .AddLanguage("SimpleEquals", new SimpleKeyEqualsLanguage());
```

```json
{
  "RuleName": "CheckRegion",
  "RuleExpressionType": "SimpleEquals",
  "Expression": "region=EU"
}
```

`ExpressionSource` provides:
- `Text`: the raw expression string
- `Parameters`: the `ParameterExpression`s for all visible inputs and params
- `ResultType`: expected result type (e.g., `typeof(bool)` for conditions, or `null` for untyped expressions)
- `Types`: a shared `TypeSet` (`Types`, `CaseSensitive`) that you can also use as a cache key

> Note: Expression trees that assign variables or loop work normally, but [runtime error explanation](validation-and-tooling.md#finding-out-why-an-expression-failed) skips tracing them and keeps the original exception message.

## Custom Input Adapters (`IInputAdapter`)

If you pass untyped objects such as `JsonElement`, `JsonNode`, `JObject`, or custom dynamic records, implement `IInputAdapter` to adapt them into objects with strongly typed properties before rule evaluation:

```csharp
public sealed class MyRecordAdapter : IInputAdapter
{
    public bool TryAdapt(object value, out object? adapted)
    {
        if (value is MyDynamicRecord record)
        {
            adapted = ConvertToTypedDto(record);
            return true;
        }

        adapted = null;
        return false;
    }
}

var options = new RuleEngineOptions()
    .AddInputAdapter(new MyRecordAdapter());
```

Notes:
- Custom adapters run **before** the built-in `ExpandoObject` adapter.
- Adapters must be thread-safe.
- For `DataRow` and `IDictionary<string, object?>`, prefer the built-in [`RowSchema`](getting-started.md#working-with-datatable-datarow-dictionaries-and-expandoobject) instead of writing an adapter. For a `DataRow` whose columns are not known in advance, call `options.AddDataRowAdapter()`.

## Custom Expression Compiler (`ExpressionCompiler`)

By default, BetterRulesEngine compiles expression trees with `lambda => lambda.Compile()`. You can swap in a faster compiler such as [FastExpressionCompiler](https://www.nuget.org/packages/FastExpressionCompiler) to speed up cold-start compilation:

```csharp
using FastExpressionCompiler;

var options = new RuleEngineOptions
{
    ExpressionCompiler = lambda => lambda.CompileFast(),
};
```

> **Note:** When you replace `ExpressionCompiler`, `Validate` runs single-threaded instead of using parallel threads (to stay safe with custom compilers that may not expect concurrent compilation).
