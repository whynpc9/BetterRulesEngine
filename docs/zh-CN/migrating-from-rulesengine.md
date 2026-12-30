# 从 microsoft/RulesEngine 迁移

[English](../migrating-from-rulesengine.md) | 简体中文

BetterRulesEngine 旨在以极低成本运行现有的 `microsoft/RulesEngine` 工作流 JSON 配置，同时带来显著更高的评估性能、更低的内存分配以及更简洁的 API。

## JSON 配置兼容性

你现有的 `microsoft/RulesEngine` 工作流 JSON 文件**无需修改**即可直接运行：
- 单个工作流对象或工作流数组
- Dynamic LINQ 表达式（`LambdaExpression` 以及旧版数值 `RuleExpressionType: 0`）
- `GlobalParams` 与 `LocalParams`
- 带 `Operator`（`And`、`AndAlso`、`Or`、`OrElse`）的嵌套 `Rules`
- `WorkflowsToInject` 以及旧字段名 `WorkflowRulesToInject`
- 带 `$(input)` 与 `$(input.Property)` 占位符的 `ErrorMessage`
- `ExpressionUtils.CheckContains(...)`
- 内置动作 `OutputExpression` 与 `EvaluateRule`
- `ExpandoObject` 输入

## 代码与 API 对照表

`Workflow`、`Rule`、`ScopedParam`、`RuleActions` 和 `ActionInfo` 保持了与原库一致的结构，因此用 C# 构造规则的代码通常只需修改 `using` 命名空间。

| microsoft/RulesEngine | BetterRulesEngine |
|---|---|
| `using RulesEngine.Models;` | `using BetterRulesEngine;` |
| `new RulesEngine.RulesEngine(workflows, reSettings)` | `new RuleEngine(workflows, options)` |
| `new RulesEngine.RulesEngine(jsonStrings, reSettings)` | `RuleEngine.FromJson(json, options)` |
| `new RuleParameter("order", order)` | `("order", order)` 或 `new RuleInput("order", order)` |
| `RuleParameter.Create("order", order)` | `RuleInput.Create("order", order)`（若要始终使用静态类型，则用 `RuleInput.Of("order", order)`） |
| 匿名位置参数（`input1`、`input2`...） | `RuleInput.Positional(a, b)` |
| `ExecuteAllRulesAsync(workflow, inputs)` | `ExecuteAsync(workflow, inputs)`（若无动作可用同步 `Evaluate`） |
| `ExecuteActionWorkflowAsync(workflow, ruleName, inputs)` | `ExecuteRuleAsync(workflow, ruleName, inputs)` |
| `new RuleExpressionParser(settings).Evaluate<T>(...)` | `engine.EvaluateExpression<T>(...)` |
| `result.ChildResults`（可能为 `null`） | `result.Children`（永不为 `null`） |
| `result.ActionResult.Output` / `.Exception` | `result.Output` / `result.OutputException` |
| `result.ExceptionMessage` | 异常看 `result.Exception`；配置的失败提示看 `result.ErrorMessage` |
| `ReSettings.CustomTypes` | `options.AddTypes(...)` |
| `ReSettings.CustomActions` | `options.AddAction(...)` / `options.AddAsyncAction(...)` |
| `ReSettings.EnableExceptionAsErrorMessage = false` | `options.ThrowOnError = true` |
| `ReSettings.NestedRuleExecutionMode` | `options.NestedRuleExecutionMode`（`All` / `Performance`） |
| `ReSettings.IsExpressionCaseSensitive` | `options.CaseSensitive` |
| `ReSettings.AutoRegisterInputType` | `options.AutoRegisterInputTypes` |
| `ReSettings.UseFastExpressionCompiler = true` | `options.ExpressionCompiler = e => e.CompileFast()` |

## 迁移前后代码对比

### 迁移前（`microsoft/RulesEngine`）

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

### 迁移后（`BetterRulesEngine`）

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

## 迁移后的简化写法

完成迁移后，你可以按需用更简洁的 BetterRulesEngine 特性替换旧的繁琐写法：

| RulesEngine 中的旧写法 | BetterRulesEngine 中更简洁的写法 |
|---|---|
| 用一个 `And` 父规则 + 两条子规则实现前置判空 | 单条规则直接写 `Guard` 和 `Expression` |
| 配置 `Actions.OnSuccess` + `OutputExpression` | 直接在 `Rule` 上设置 `Output`（同步 `Evaluate` 也支持） |
| 专门写自定义动作来拼接提示消息 | 直接在 `Rule` 上设置 `Message`（`{order.Total:F2}`） |
| 基于规则的输入与参数再格式化文本或计算其他值 | 在其 `RuleResult` 上调用 `result.Format(template)` / `result.Evaluate<T>(expression)` |
| 为数据库里的一组平铺规则包一层空 `Workflow` | 直接使用 `new RuleSet(rules, options)` |
| 大量互斥的阶梯规则 | 使用 `HitPolicy.First` 的 `DecisionTable` |
| 按优先级排列、只取首条命中的规则 | 在 `RuleSet` 或 `Workflow` 上设置 `HitPolicy.First` 或 `HitPolicy.FirstPassed` |
| 加载前自行过滤数据库中格式错误的规则 | `RuleEngineOptions.InvalidRules = InvalidRuleMode.Fault` |

## 有意设计的行为差异

迁移时请注意以下有意做出的改进与差异：

1. **`RuleInput.Of<T>` 始终将类型固定为 `T`。**
   在 `RulesEngine` 中，`RuleParameter.Create<T>` 仅当值为 `null` 时才使用 `T`。在 BetterRulesEngine 中，`RuleInput.Of<T>` 始终以 `T` 暴露给表达式；如果表达式需要访问派生运行时类型的成员，请使用与 `RuleParameter.Create<T>` 行为一致的 `RuleInput.Create(name, value)`，或更具体的 `T`。
2. **添加工作流时即刻进行完整结构校验。**
   未注册的动作、未注册的表达式语言、重复的规则名以及非法操作符会在添加工作流时一次性通过 `WorkflowValidationException` 全部报出，而不是等到运行时才失败。设置 `InvalidRules = InvalidRuleMode.Fault` 后，[有效的规则仍会加载](validation-and-tooling.md#加载可能无效的规则)。
3. **`GlobalParams` 每次执行只计算一次。**
   BetterRulesEngine 在每次工作流执行中仅计算一次 `GlobalParams` 并供所有规则共享，而非每条规则重复计算。
4. **`ErrorMessage` 中无法解析的 `$(...)` 占位符保持原样。**
   当 `$(input.Property)` 对应属性为 `null` 或不存在时，会保留 `$(input.Property)` 原样输出（6.0.1 之前的 `RulesEngine` 会吞掉 `$`）。
5. **字典在表达式中是只读的。**
   表达式可以读取字典条目，但会拒绝 `Remove`、`TryAdd` 等修改字典的方法调用。
6. **表达式嵌套深度上限为 128 层。**
   嵌套超过 128 层的表达式会被拒绝，以防止触发进程崩溃的 `StackOverflowException`。较长的扁平条件（如 `a && b && c && ...`）不受影响。
7. **`EvaluateRule` 会传播失败并阻断循环调用。**
   被链式调用规则中的错误会作为动作错误上报而不是被忽略；互相触发的 `EvaluateRule` 链条在超过 64 层时会中止报错。
8. **子规则的 `LocalParams` 错误相互隔离。**
   子规则中无效的 `LocalParams` 只会让该子规则标记为失败/故障，而不会导致整个顶层规则直接崩溃。
9. **支持小写逻辑运算符。**
   除了 PascalCase 外，`"and"`、`"andalso"`、`"or"`、`"orelse"` 均可正常识别。
10. **表达式失败时会重新评估一次，以解释原因。**
    其中调用的方法会再次执行，详见[定位表达式的失败原因](validation-and-tooling.md#定位表达式的失败原因)。`EvaluateExpression` 与 `Format` 会抛出 `RuleException`，原始异常位于 `InnerException`。
11. **表达式不能使用反射。**
    `order.GetType().Name` 可以使用，但 `order.GetType().Assembly` 等会通向其他类型的成员会被拒绝，除非设置了 `AllowReflection`。详见[安全与信任模型](validation-and-tooling.md#安全与信任模型)。
