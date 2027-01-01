# Workflows, Rules & Expressions

English | [简体中文](zh-CN/workflows-and-rules.md)

This guide covers defining workflows and rules in JSON or C#, writing Dynamic LINQ expressions, using `GlobalParams` and `LocalParams`, nesting and injecting workflows, and formatting templates.

## Workflow Structure

A `Workflow` groups related rules under a unique `WorkflowName`. A workflow must have at least one of:
- `Rules` (one or more `Rule` definitions),
- `WorkflowsToInject` (names of other workflows to compose), or
- `DecisionTable` (cannot be combined with `Rules` or `WorkflowsToInject`).

### Loading from JSON

`Workflow.ParseJson` and `RuleEngine.FromJson` accept either a **single workflow object** or a **JSON array of workflows**. JSON parsing is lenient by design:
- Property names are **case-insensitive**
- Comments (`//` and `/* */`) and trailing commas are allowed
- UTF-8 BOM is stripped automatically

```csharp
// Single workflow or array of workflows
Workflow[] workflows = Workflow.ParseJson(json);
var engine = new RuleEngine(workflows, options);

// Shorthand
var engine2 = RuleEngine.FromJson(json, options);
```

Structural issues (missing `WorkflowName`, duplicate rule names, invalid operators, unregistered actions or languages, etc.) are checked up front when workflows are added, throwing `WorkflowValidationException` with all detected problems in `ex.Errors`. Disabled rules are not checked. To load the valid rules even if others are not, see [Loading Rules That May Be Invalid](validation-and-tooling.md#loading-rules-that-may-be-invalid).

### Stopping at the First Match (`HitPolicy`)

By default every rule is evaluated. If only the first match counts, put the rules in order of priority and set a `HitPolicy`:

```csharp
var router = new RuleSet(new[]
{
    new Rule("Hazmat", "order.Lines.Any(l => l.IsHazardous)") { Output = "\"HazmatHub\"" },
    new Rule("ColdChain", "order.Lines.Any(l => l.RequiresCooling)") { Output = "\"ColdHub\"" },
    new Rule("Standard", "true") { Output = "\"DefaultHub\"" },
}, options, HitPolicy.First);

var hub = router.Evaluate(("order", order)).ThrowIfErrors().FirstPassed?.Output;
```

For a workflow, set `Workflow.HitPolicy`, in JSON `"HitPolicy": "First"`.

| Policy | A rule passes | A rule faults | Use it when |
|---|---|---|---|
| `Collect` *(default)* | goes on | goes on | You want every result. |
| `First` | stops | **stops** | A wrong match is worse than none. If `Hazmat` cannot be evaluated, the order does not go to `DefaultHub`. |
| `FirstPassed` | stops | goes on | Any match will do. `result.FirstPassed` is the rule that `Collect` would give. |

- With `First`, `FirstPassed` is `null` both if nothing matched and if a rule faulted. `ThrowIfErrors()` tells them apart.
- `First` also stops at an `And` / `Or` group that did not pass if a faulted child might have made the difference. With `NestedRuleExecutionMode.Performance`, an `And` group ends at the faulted child, so `First` stops there even if a later child would have failed.
- With `FirstPassed`, the faults above the match are in `result.Errors`. `ThrowIfErrors()` throws for them even though a rule passed.
- Rules that were not reached have no result, so `result["Standard"]` throws `KeyNotFoundException` if an earlier rule stopped the evaluation. Their actions do not run.
- Injected rules come after the workflow's own. The policy of the workflow that is run applies to all of them.
- A `DecisionTable` has [its own `HitPolicy`](decision-tables.md#hit-policies-hitpolicy), which is `First` by default and cannot be `FirstPassed`. Setting `Workflow.HitPolicy` on a workflow with a `DecisionTable` throws `WorkflowValidationException`.

## Rule Anatomy

Every `Rule` supports the following properties:

| Property | Type | Description |
|---|---|---|
| `RuleName` | `string` | Required. Must be unique among enabled siblings. |
| `Enabled` | `bool` | Default `true`. Disabled rules are ignored completely. |
| `Guard` | `string?` | Optional boolean expression checked before `Expression`, child rules, and any `LocalParams` it does not use. If `false`, the rule is `Skipped`. |
| `Expression` | `string?` | Boolean condition for leaf rules (required when `Operator` is not set). |
| `Operator` | `string?` | `"And"`, `"AndAlso"`, `"Or"`, or `"OrElse"` (case-insensitive) to combine child `Rules`. |
| `Rules` | `IEnumerable<Rule>?` | Child rules combined by `Operator`. |
| `Message` | `string?` | Template evaluated when the rule **passes** (`{expr}` and `{expr:format}`), stored in `RuleResult.Message`. |
| `Output` | `string?` | Expression evaluated when the rule **passes**, stored in `RuleResult.Output`. Cannot be combined with `Actions.OnSuccess`. |
| `ErrorMessage` | `string?` | Text populated in `RuleResult.ErrorMessage` when the rule **fails** (`$(input)` and `$(input.Property)` placeholders). |
| `LocalParams` | `IEnumerable<ScopedParam>?` | Named expressions visible to this rule's `Guard`, `Expression`, child rules, `Message`, `Output`, and actions. |
| `Actions` | `RuleActions?` | `OnSuccess` and `OnFailure` actions executed by `ExecuteAsync` / `ExecuteRuleAsync`. |
| `RuleExpressionType` | `string` | Expression language name (default `"LambdaExpression"`; numeric `0` is also accepted in JSON). |
| `SuccessEvent` | `string?` | Optional string preserved on `RuleResult.Rule.SuccessEvent`. |
| `Properties` | `Dictionary<string, object>?` | Free-form metadata preserved on `RuleResult.Rule.Properties`; not interpreted by the engine. |

### Guards (`Guard`)

Use `Guard` to express preconditions without repeating null checks or cluttering nested rules:

```json
{
  "RuleName": "GiftOrderDiscount",
  "Guard": "order.Lines != null && order.Lines.Any()",
  "Expression": "order.Lines.Any(l => l.IsGift) && order.Total >= 100m",
  "Output": "15m",
  "Message": "Gift order {order.Number} received $15 off"
}
```

When `Guard` evaluates to `false`:
- The rule's `Status` is `RuleStatus.Skipped`.
- `Expression`, `Message`, and `Output` are not evaluated.
- Skipped rules are **not** included in `result.Failed`.

A guard also protects the rule's `LocalParams`, and can use them itself. Only the params the guard uses, directly or through other params, are computed before it; the rest are computed once it has passed. In this rule, `lineCount` is computed first, and `average` never divides by zero:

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

If the rule is skipped, the params that were not computed are `null` in `ruleResult.Inputs`. An `Actions.OnFailure` action, which `ExecuteAsync` also runs for skipped rules, sees them as `null` too.

### Computing Values (`Output`)

`Output` is a concise built-in alternative to `Actions.OnSuccess` with `OutputExpression`:

```csharp
var rule = new Rule("LoyaltyDiscount", "customer.Points >= 1000")
{
    Output = "Math.Min(order.Total * 0.2m, 50m)",
};
```

Because `Output` is evaluated directly as part of rule evaluation, it works in both synchronous `Evaluate(...)` and asynchronous `ExecuteAsync(...)`.

> Note: Setting both `Output` and `Actions.OnSuccess` on the same rule causes a `WorkflowValidationException`, because both write to `RuleResult.Output`.

## Nested Rules & Execution Modes

Rules can form trees using `Operator` (`And`, `AndAlso`, `Or`, `OrElse`) and `Rules`:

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

Inspect child results via `ruleResult.Children` (never null; empty for leaf rules).

Control short-circuiting with `RuleEngineOptions.NestedRuleExecutionMode`:

- `NestedRuleExecutionMode.All` *(default)* — Evaluates every child rule (matches `microsoft/RulesEngine` default), useful when you want full diagnostics on every failed child.
- `NestedRuleExecutionMode.Performance` — Stops evaluating remaining children as soon as the parent's boolean outcome is decided (e.g., first `false` under `And`, or first `true` under `Or`), allowing earlier children to act as guards for later ones.

## Parameters (`GlobalParams` & `LocalParams`)

Avoid repeating complex sub-expressions by defining named parameters:

- **`GlobalParams`** (on `Workflow`): Evaluated **once per workflow execution** (not once per rule) and visible to every rule, decision table cell, and action in the workflow. Later params can reference earlier ones.
- **`LocalParams`** (on `Rule`): Evaluated for that rule and visible to its `Guard`, `Expression`, child rules, `Message`, `Output`, and actions. Later params can reference earlier ones. Params that the [`Guard`](#guards-guard) does not use are evaluated only if it passes.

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

All inputs, global params, and local params visible to a rule are also accessible on `ruleResult.Inputs`.

## Workflow Injection (`WorkflowsToInject`)

Compose shared workflows into another workflow using `WorkflowsToInject` (the legacy name `WorkflowRulesToInject` is also accepted in JSON):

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

Notes on injection:
- Injected workflows' rules are appended to the parent workflow and follow the outer workflow's `HitPolicy` (not their own).
- Rule names across the combined workflow must be unique (with `InvalidRuleMode.Fault`, later duplicates become `Faulted` and appear in `GetLoadErrors`).
- Circular injection and injecting a `DecisionTable` workflow are rejected with `WorkflowValidationException`.
- Updating an injected workflow via `AddOrUpdateWorkflow` automatically invalidates cached plans of workflows that inject it.

## Expressions & Dynamic LINQ

By default, expressions use the `LambdaExpression` language powered by `System.Linq.Dynamic.Core` (the same parser used by `microsoft/RulesEngine`).

### Common Expression Patterns

```csharp
// Comparisons & logical operators
"order.Total >= 100m && (customer.Tier == \"Gold\" || customer.Tier == \"Platinum\")"

// LINQ over collections
"order.Lines.Any(l => l.Category == \"Electronics\" && l.Price > 500m)"
"order.Lines.Sum(l => l.Quantity) > 5"

// Built-in helper (same as microsoft/RulesEngine)
"ExpressionUtils.CheckContains(order.Country, \"US,CA,GB\")"

// Dictionary lookups (read-only; mutating methods like Remove/TryAdd are blocked)
"metadata[\"region\"] == \"EU\""

// Null-conditional & null-coalescing
"customer.Address?.Country == \"DE\" && (customer.Nickname ?? \"\") != \"\""
```

### Registering Custom Types

Expressions can automatically use types of inputs (and their generic arguments) when `AutoRegisterInputTypes` is `true` (default), plus built-in types like `Math`, `DateTime`, `Enumerable`, and `ExpressionUtils`.

To call static helpers, enums, or constructors on additional types, register them with `AddTypes`:

```csharp
var options = new RuleEngineOptions()
    .AddTypes(typeof(Regex), typeof(OrderStatus), typeof(PricingHelpers));

var engine = RuleEngine.FromJson(json, options);
```

You can also mark a type with `[DynamicLinqType]` from `System.Linq.Dynamic.Core.CustomTypeProviders`.

### Case Sensitivity

Member and parameter names in expressions are **case-insensitive** by default (`CaseSensitive = false`). Set `CaseSensitive = true` on `RuleEngineOptions` if you want exact C# casing.

## Templates (`Message`, `Format`, and `ErrorMessage`)

BetterRulesEngine supports two template syntaxes:

### 1. `{expression}` and `{expression:format}` — `Rule.Message`, `ruleResult.Format` & `engine.Format`

Supports any valid expression inside `{...}`, with optional .NET format specifiers after `:` (colons inside strings, calls, and ternary `?:` expressions are handled properly):

```csharp
// On a Rule
var rule = new Rule("OverLimit", "order.Total > limit")
{
    Message = "Order {order.Number} ({order.Total:F2}) exceeded {limit:F2} on {order.CreatedAt:yyyy-MM-dd}",
};

// Directly on RuleEngine
string text = engine.Format(
    "Shipped {order.Number} on {order.ShippedAt:yyyy-MM-dd} ({order.Total > 100m ? \"Free\" : \"Paid\"})",
    ("order", order));
```

To fill in further templates for a rule that was evaluated, such as an internal note next to a customer-facing `Message`, use its result. `Format` and `Evaluate<T>` see the same inputs, `GlobalParams`, and `LocalParams` as the rule, and compile each expression only once:

```csharp
foreach (var hit in result.Passed)
{
    string note = hit.Format("{order.Number} is over by {order.Total - limit:F2}");
    decimal excess = hit.Evaluate<decimal>("order.Total - limit");
}
```

Both work on `Passed` and `Failed` results. On a `Skipped` or `Faulted` result they throw `InvalidOperationException`, because the rule's params may not have been computed. For `engine.Format`, `ruleResult.Format`, and `ruleResult.Evaluate<T>`, an invalid expression throws `RuleExpressionException`, and a runtime failure throws `RuleException` with the original exception as `InnerException` and [`Failure`](validation-and-tooling.md#finding-out-why-an-expression-failed) populated.

### 2. `$(input)` and `$(input.Property)` — `Rule.ErrorMessage`

Preserved for `microsoft/RulesEngine` compatibility on failed rules:

```json
{
  "RuleName": "MinTotal",
  "Expression": "order.Total >= 50m",
  "ErrorMessage": "Order $(order.Number) total $(order.Total) is below minimum."
}
```

If a placeholder references a null or missing member, it is left unchanged in the output string.

## Evaluating Single Ad-Hoc Expressions

You can evaluate standalone expressions without defining a workflow. Expressions are cached per input type signature (bounded by `RuleEngineOptions.MaxCachedExpressions`, default `4096`):

```csharp
bool isEligible = engine.EvaluateExpression<bool>(
    "order.Quantity > 18 && customer.IsActive",
    ("order", order), ("customer", customer));

decimal fee = engine.EvaluateExpression<decimal>(
    "order.Total * 0.025m",
    ("order", order));
```

An invalid expression throws `RuleExpressionException`. One that fails while it is evaluated throws `RuleException`, with the original exception as `InnerException`.

### Compiling an Expression to a Delegate

To run one expression over many values, compile it once and keep the delegate. It skips the lookup that `EvaluateExpression` makes on every call, and an invalid expression throws right away instead of at the first value:

```csharp
Func<Order, bool> isLarge = engine.Compile<Order, bool>("order.Quantity > 18", "order");
var large = orders.Where(isLarge).ToList();

Func<Order, Customer, bool> isEligible = engine.Compile<Order, Customer, bool>(
    "order.Quantity > 18 && customer.IsActive", "order", "customer");
```

Both overloads pass inputs directly to the compiled expression. For ordinary property reads, comparisons and arithmetic, passing arguments requires no array allocation or boxing. Error diagnostics and some LINQ fallbacks can still allocate an input array.

The delegate is thread-safe, and throws the same `RuleException` as `EvaluateExpression` if the expression fails. Two things differ, because the types are fixed when compiling:

- The expression sees the declared type (`Order`), not the runtime type of each value. Members that only a derived class has are not available.
- [Input adapters](actions-and-extensibility.md#custom-input-adapters-iinputadapter) are not applied, and `object` and `ExpandoObject` are rejected with an `ArgumentException`. Use `EvaluateExpression` for such inputs.
