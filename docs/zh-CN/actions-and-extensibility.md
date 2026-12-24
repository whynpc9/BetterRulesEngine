# 动作与扩展机制

[English](../actions-and-extensibility.md) | 简体中文

BetterRulesEngine 支持在规则通过或未通过时触发动作（Action），并提供简洁的扩展接口用于定制自定义动作、表达式语言、输入适配器以及表达式编译器。

## 运行带动作的规则

| 方法 | 行为 |
|---|---|
| `engine.Evaluate(workflow, inputs)` | 同步执行。仅评估规则、`Message` 与 `Output`，**不运行** `Actions`。 |
| `await engine.ExecuteAsync(workflow, inputs)` | 评估规则，然后依次运行每条规则的 `Actions.OnSuccess` / `Actions.OnFailure`（**先子规则，后父规则**）。 |
| `await engine.ExecuteRuleAsync(workflow, ruleName, inputs)` | 评估单条启用的顶层规则，并**仅运行它自身的动作**（不运行子规则的动作）。 |

动作的返回值会写入 `RuleResult.Output`。若动作执行抛出异常（由 `CancellationToken` 触发的取消除外），异常会被包装为 `RuleException` 并保存在 `RuleResult.OutputException` 中（也会汇总到 `WorkflowResult.Errors`）。

> **注意：** `Rule.Output` 与 `Rule.Actions.OnSuccess` 都会设置 `RuleResult.Output`，同一条规则不能同时配置这两项。

## 内置动作

BetterRulesEngine 内置了与 `microsoft/RulesEngine` 兼容的两个动作：

### 1. `OutputExpression`

计算 `Context.Expression` 并将结果写入 `RuleResult.Output`：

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

> 提示：对于新编写的规则，直接在规则上配置 `"Output": "order.Total * 0.9m"` 更简洁，且在同步的 `Evaluate(...)` 中同样生效。

### 2. `EvaluateRule`

链式触发同一工作流或其他工作流中的某条顶层规则，并返回该规则的动作输出：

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

- `WorkflowName` *（必填）* 与 `RuleName` *（必填）*：目标工作流与顶层规则名。
- `InputFilter` *（可选）*：需要透传的输入/参数名称列表；省略时透传当前作用域内的全部输入与参数。
- `AdditionalInputs` *（可选）*：附加的 `{ "Name", "Expression" }` 列表，会在当前规则作用域内求值并传给目标规则。
- **安全与错误处理：** 链式调用深度上限为 **64 层**（防止互相触发造成栈溢出），且被链式调用规则中的任何错误都会作为动作错误向上传播，而不会被静默忽略。
- **运行期间的更新：** 即使中途调用了 `AddOrUpdateWorkflow` 或 `RemoveWorkflow`，被链式调用的规则也与触发它的规则来自同一份定义。参见[在规则运行期间更改工作流](validation-and-tooling.md#在规则运行期间更改工作流)。

## 编写自定义动作

### 内联动作（最快捷）

直接在 `RuleEngineOptions` 上注册同步或异步委托：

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

### 完整实现 `IRuleAction`（支持静态校验与引用分析）

当你希望 `engine.Validate(...)` 在运行前检查动作配置中的表达式，并让 `engine.GetRuleReferences(...)` 也能追踪动作读取的字段时，请实现 `IRuleAction`：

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
        // 在 Validate() 阶段检查必填参数以及表达式/模板是否合法
        _ = context.Arguments.Get<string>("url");

        if (context.Arguments.TryGet<string>("payloadExpression", out var expr))
            context.CheckExpression<object?>(expr);
        else
            context.CheckTemplate(context.Arguments.Get<string>("messageTemplate"));
    }
}
```

在 `RuleEngineOptions` 上注册一次即可：

```csharp
var options = new RuleEngineOptions()
    .AddAction("Webhook", new WebhookAction(webhookClient));
```

### `ActionContext` 提供的能力

- `context.Arguments.Get<T>(name)` / `TryGet<T>(name, out var value)`：不区分大小写地读取 `Context` 参数，并自动将 JSON 值反序列化为 `T`。
- `context.Evaluate<T>(expression)`：在规则的输入、`GlobalParams` 和 `LocalParams` 作用域内求值表达式。**自动只编译一次并缓存。** 表达式无效时抛出 `RuleExpressionException`，求值失败时抛出 `RuleException`（含 `Failure` 与 `InnerException`）；若动作未捕获该异常，这些定位信息会保留在 `RuleResult.OutputException` 上。
- `context.Format(template)`：在当前规则作用域内格式化 `{expr}` / `{expr:format}` 模板（异常行为与 `Evaluate<T>` 相同）。
- `context.Result`：触发该动作的 `RuleResult`。
- `context.Engine`：所属的 `RuleEngine` 实例。
- `context.CancellationToken`：传递给 `ExecuteAsync` 的取消令牌。

> **线程安全：** 同一个 `IRuleAction` 实例会服务于所有并发执行，请确保它是无状态或线程安全的。
>
> **.NET Framework（`netstandard2.0`）说明：** `netstandard2.0` 不支持接口默认实现，因此在 .NET Framework 项目中必须显式实现 `IRuleAction.Validate`（如果不需要校验，留空即可）。

## 自定义表达式语言（`IExpressionLanguage`）

通过实现 `IExpressionLanguage`，你可以接入额外的表达式语法（例如 JSON Logic、CEL 或领域专用 DSL）。你只需把文本解析为 `System.Linq.Expressions.Expression`，编译、缓存、参数、守卫和校验均由引擎负责：

```csharp
using System.Linq.Expressions;
using BetterRulesEngine;

public sealed class SimpleKeyEqualsLanguage : IExpressionLanguage
{
    public Expression Parse(ExpressionSource source)
    {
        // 在返回的表达式树中引用 source.Parameters 里的 ParameterExpression 实例
        // 遇到语法错误时建议抛出 ExpressionParseException(message, position, suggestion) { Hint = ... }
        ...
    }
}
```

注册语言，并在工作流或单条规则的 `RuleExpressionType` 中指定它：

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

`ExpressionSource` 包含：
- `Text`：原始表达式文本
- `Parameters`：当前可见的所有输入与参数对应的 `ParameterExpression`
- `ResultType`：期望的返回类型（例如条件表达式为 `typeof(bool)`，无类型约束时为 `null`）
- `Types`：共享的 `TypeSet`（`Types`、`CaseSensitive`），可直接用作解析缓存键

> 注意：包含变量赋值或循环的表达式树可以正常运行，但[运行时错误定位](validation-and-tooling.md#定位表达式的失败原因)不会对其进行逐步追踪，而是直接保留原始异常信息。

## 自定义输入适配器（`IInputAdapter`）

如果你需要把 `JsonElement`、`JsonNode`、`JObject` 或自定义动态记录传给规则，可实现 `IInputAdapter` 在规则评估前将其转换为具备强类型属性的对象：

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

说明：
- 自定义适配器会**优先于**内置的 `ExpandoObject` 适配器运行。
- 适配器实现必须是线程安全的。
- 对于 `DataRow` 和 `IDictionary<string, object?>`，建议直接使用内置的 [`RowSchema`](getting-started.md#处理-datatabledatarow字典与-expandoobject)，无需手写适配器。如果无法预先得知 `DataRow` 有哪些列，请调用 `options.AddDataRowAdapter()`。

## 自定义表达式编译器（`ExpressionCompiler`）

默认情况下，BetterRulesEngine 使用 `lambda => lambda.Compile()` 编译表达式树。你可以替换为更快的编译器（如 [FastExpressionCompiler](https://www.nuget.org/packages/FastExpressionCompiler)）以进一步缩短冷启动编译时间：

```csharp
using FastExpressionCompiler;

var options = new RuleEngineOptions
{
    ExpressionCompiler = lambda => lambda.CompileFast(),
};
```

> **注意：** 替换 `ExpressionCompiler` 后，`Validate` 会回退为单线程编译（以避免不兼容并发调用的自定义编译器出现线程问题）。
