# Decision Tables

English | [简体中文](zh-CN/decision-tables.md)

Decision tables let you express multi-condition, multi-output business logic as rows and columns — ideal for pricing tiers, shipping calculators, routing tables, eligibility matrices, and logic maintained by business analysts.

Under the hood, each row compiles into an ordinary rule, so you get the same compiled performance, caching, `GlobalParams`, and validation as regular workflows.

## Defining a Decision Table

### In a Workflow JSON

Embed a `DecisionTable` inside a `Workflow` (in place of `Rules`):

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

Evaluate it with `RuleEngine.EvaluateTable`:

```csharp
var engine = RuleEngine.FromJson(json);

DecisionResult result = engine.EvaluateTable("Shipping", ("order", order));
DecisionHit? hit = result.FirstHit; // null if no row matched

if (hit != null)
{
    string rowName = hit.Row;                  // e.g. "Bulky"
    int rowNumber = hit.RowNumber;             // 1-based position in table, e.g. 2
    string carrier = hit.Get<string>("Carrier");
    decimal cost = hit.Get<decimal>("Cost");
}
```

### Standalone in C# or JSON

For a single table without a full `RuleEngine`, build a `DecisionTable` directly or load it with `DecisionTable.FromJson`:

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

Or load standalone table JSON (with `HitPolicy`, `Inputs`, `Outputs`, `Rows` at root):

```csharp
var table = DecisionTable.FromJson(tableJson);
var result = table.Evaluate(("order", order));
```

> **Important:** A standalone `DecisionTable` compiles itself on first call to `Evaluate` or `Validate`, and later mutations to its properties are ignored. If you need custom `RuleEngineOptions`, `GlobalParams`, or runtime updates (`AddOrUpdateWorkflow`), put the table inside a `Workflow.DecisionTable` on a `RuleEngine`.

## Condition Cell Syntax (`When`)

Each `When` cell is matched against the corresponding expression in `Inputs`:

| Cell syntax | Meaning | Example |
|---|---|---|
| Empty `""` or `"-"` | Wildcard — matches anything | `""`, `"-"` |
| Comparison (`>`, `>=`, `<`, `<=`, `==`, `!=`, `<>`, `=`) | Compares column value against expression | `>= 1000`, `!= "US"` |
| Range `[a..b]`, `(a..b)`, `[a..b)`, `(a..b]` | Interval test; `[` / `]` inclusive, `(` / `)` exclusive | `[100..1000)`, `(0..10]` |
| Comma-separated list | Matches if **any** item matches (each item can be a value, comparison, or range) | `"DE", "FR"`, `1, 2, > 20`, `[1..5], >= 100` |
| Placeholder `_` | Arbitrary boolean expression where `_` represents the column's value | `_.StartsWith("N")`, `_ % 2 == 0` |
| Any other expression | Equality check (`column == (cell)`) | `"DE"`, `42`, `true`, `OrderStatus.Paid` |

### Tips for Writing Cells

- **Keep quotes around strings.** Cells are real expressions, so string literals must be quoted (e.g. `"DE"`, or `"\"DE\""` inside JSON). This guarantees a misspelled identifier like `order.Totl` is caught as an error instead of silently treated as text.
- **Free-form condition columns.** Add `"true"` as an input column to write arbitrary boolean expressions in that column's cells, such as `order.Lines.Any(l => l.IsGift)` (which becomes `true == (order.Lines.Any(...))`).
- **Expensive input expressions.** A column's input expression is substituted wherever a cell tests it (and twice for a range like `[100..1000)`). If an input expression is expensive (such as `order.Lines.Sum(...)`), compute it once in `GlobalParams` and reference the param name in `Inputs`.
- **Output cells (`Then`).** Each `Then` cell is an ordinary expression (strings keep quotes). An empty cell `""` or `"-"` produces `null` for that output. Output names must be valid identifiers (`[A-Za-z_][A-Za-z0-9_]*`) and unique ignoring case.
- **Row names.** `Name` is optional; unnamed rows default to `"Row 1"`, `"Row 2"`, etc.

## Hit Policies (`HitPolicy`)

| Policy | Behavior |
|---|---|
| `HitPolicy.First` *(default)* | Evaluates rows top-to-bottom and stops at the **first matching row**. Rows below the match are never evaluated. |
| `HitPolicy.Collect` | Evaluates **every row** and returns all matching rows in table order. |
| `HitPolicy.Unique` | Evaluates **every row** and returns the only matching row. If several match, `EvaluateTable` throws a `DecisionConflictException` whose `Hits` lists them. Use it for tables whose rows must not overlap, whatever their order. |

> Note: `HitPolicy.FirstPassed` applies only to regular `Workflow`s and `RuleSet`s; using it on a `DecisionTable` throws `WorkflowValidationException`. For a workflow with a `DecisionTable`, set `HitPolicy` on `DecisionTable`, not on `Workflow.HitPolicy`.

```csharp
// With HitPolicy.Collect, iterate all matching rows:
DecisionResult result = engine.EvaluateTable("Promotions", ("order", order));

foreach (DecisionHit hit in result)
{
    Console.WriteLine($"Row {hit.RowNumber} ({hit.Row}): {hit.Get<string>("Code")} -> {hit.Get<decimal>("Discount")}");
}
```

### Error Behavior

- `EvaluateTable` calls `ThrowIfErrors()` internally, so if any evaluated row fails to compile, throws during evaluation, or fails while computing its outputs, `EvaluateTable` throws an `AggregateException` (or `RuleException` when `ThrowOnError = true`).
- With `HitPolicy.First`, if a row **above** a matching row errors, `EvaluateTable` **throws** rather than silently skipping that row and matching a lower row.
- A cell that fails during evaluation is reported as a `DecisionCellException`, like the cells [`Validate`](#validating-decision-tables) finds, with `Failure` populated for [runtime error details](validation-and-tooling.md#finding-out-why-an-expression-failed). If the failing cell cannot be determined, or with `ExplainErrors = false`, it is a `RuleException` for the row.

## Reading Outputs from `DecisionHit`

```csharp
DecisionHit hit = result.FirstHit!;

// Strongly typed access (case-insensitive output name)
// Performs invariant-culture conversions when compatible (e.g. decimal -> double)
decimal cost = hit.Get<decimal>("Cost");
string? note = hit.Get<string?>("Note"); // null allowed for reference / Nullable<T> types

// Raw boxed access
object? raw = hit["Cost"];

// Full dictionary of outputs (case-insensitive)
IReadOnlyDictionary<string, object?> allValues = hit.Values;

// Underlying RuleResult and WorkflowResult
RuleResult ruleResult = hit.Result;
WorkflowResult allEvaluatedRows = result.Results;
```

## Validating Decision Tables

`Validate` checks every input column, condition cell, and output cell without needing runtime data, reporting problems as `DecisionCellException` with exact row and column metadata:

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
            Console.WriteLine($"  Did you mean: {cell.Suggestion}?");
        }

        if (cell.Hint != null)
        {
            Console.WriteLine($"  Hint: {cell.Hint}");
        }
    }
}
```

Example formatted message:

```text
Row 2 `Bulky`, output `Cost`, cell `order.Totl`: No property or field 'Totl' exists in type 'Order'. Did you mean `Total`?
```

If an input column expression itself is invalid (e.g., `order.Totl` in `Inputs`), `DecisionCellException.RowNumber` is `null` and `Column` is the broken input expression.

## Showing Why a Row Matches or Not

`ExplainTable` says for every cell whether it matches, for example to highlight the cells in a rule editor or to answer why an order got a certain carrier:

```csharp
TableExplanation rows = engine.ExplainTable("Shipping", ("order", order)); // or table.Explain(...)

foreach (RowExplanation row in rows)
{
    Console.WriteLine($"{row.RowNumber} {row.Row}: {row.Status}");
    foreach (CellExplanation cell in row.Cells)
    {
        Console.WriteLine($"  {cell.Column} {cell.Cell}: {cell.Status} {cell.Error?.Message}");
    }
}
```

- `Status` is `Matched`, `NotMatched`, `Faulted`, or `NotEvaluated`. The last means that something before it had already decided, not that it does not match: the cells after the first one in a row that does not match, and with `HitPolicy.First` the rows below the hit.
- Each cell is evaluated at most once, in the same order as by `EvaluateTable`, so a method that a cell calls does not run again even if it fails. It is a separate evaluation, however, and a slower one: use it for editors and support, not for every order.
- A cell that is invalid or fails is reported in `cell.Error` instead of being thrown. Only a failed `GlobalParams` expression throws.
- Outputs are not evaluated. Call `EvaluateTable` for those.

## Interoperating with Other Engine APIs

Because a decision table workflow compiles to standard rules:
- `engine.Evaluate("Shipping", ...)` returns the underlying `WorkflowResult` (useful if you want to inspect non-matching rows or handle errors without throwing).
- `engine.GetRuleReferences("Shipping", ...)` lists all inputs and members read by each row.
- `engine.EvaluateTable("Shipping", new[] { ("order", order) }, cancellationToken)` supports cancellation between rows.
