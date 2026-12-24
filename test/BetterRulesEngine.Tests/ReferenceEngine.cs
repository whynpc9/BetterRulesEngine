using System.Text.Json;
using System.Text.RegularExpressions;
using RulesEngine.Actions;
using RulesEngine.ExpressionBuilders;
using RulesEngine.Models;
using ReWorkflow = RulesEngine.Models.Workflow;

namespace BetterRulesEngine.Tests;

/// <summary>Runs the same configuration through microsoft/RulesEngine and through ours, and compares.</summary>
internal static class ReferenceEngine
{
    public static ReSettings Settings(RulesEngine.Models.NestedRuleExecutionMode mode = RulesEngine.Models.NestedRuleExecutionMode.All)
    {
        var settings = new ReSettings { CustomTypes = Helpers.Types, NestedRuleExecutionMode = mode };
        settings.CustomActions = new() { ["Template"] = () => new TemplateAction(new RuleExpressionParser(settings)) };
        return settings;
    }

    public static RuleEngineOptions Options(NestedRuleExecutionMode mode = NestedRuleExecutionMode.All) =>
        new RuleEngineOptions { NestedRuleExecutionMode = mode }.AddTypes(Helpers.Types)
            .AddAction("Template", c => c.Format(c.Arguments.Get<string>("template")));

    public static async Task<WorkflowResult> AssertSame(string json, string workflow, params (string Name, object Value)[] inputs)
    {
        WorkflowResult last = null;
        foreach (var performance in new[] { false, true })
        {
            var re = new RulesEngine.RulesEngine(ParseReference(json),
                Settings(performance ? RulesEngine.Models.NestedRuleExecutionMode.Performance : RulesEngine.Models.NestedRuleExecutionMode.All));
            var expected = await re.ExecuteAllRulesAsync(workflow, inputs.Select(i => new RuleParameter(i.Name, i.Value)).ToArray());

            var engine = RuleEngine.FromJson(json, Options(performance ? NestedRuleExecutionMode.Performance : NestedRuleExecutionMode.All));
            var ours = inputs.Select(i => new RuleInput(i.Name, i.Value)).ToArray();
            for (var run = 0; run < 2; run++) // cold, then from cache
            {
                last = await engine.ExecuteAsync(workflow, ours);
                Compare(expected, last, true);
            }
        }

        return last;
    }

    private static ReWorkflow[] ParseReference(string json) => json.TrimStart().StartsWith("[")
        ? JsonSerializer.Deserialize<ReWorkflow[]>(json)
        : [JsonSerializer.Deserialize<ReWorkflow>(json)];

    private static void Compare(IEnumerable<RuleResultTree> expected, IReadOnlyList<RuleResult> actual, bool topLevel)
    {
        var list = expected?.ToList() ?? [];
        Assert.Equal(list.Select(e => e.Rule.RuleName), actual.Select(a => a.RuleName));
        foreach (var (e, a) in list.Zip(actual))
        {
            var context = $"{e.Rule.RuleName}: expected {e.ExceptionMessage}, got {a.Exception?.Message}";
            Assert.True(e.IsSuccess == a.IsSuccess, context);
            Assert.True(Equals(e.ActionResult.Output, a.Output), $"{e.Rule.RuleName}: {e.ActionResult.Output} / {a.Output} {a.OutputException}");
            Assert.True(e.ActionResult.Exception != null == (a.OutputException != null), $"{e.Rule.RuleName}: {e.ActionResult.Exception} / {a.OutputException}");
            // A faulted rule of ours lists the params that were computed; RulesEngine omits them.
            if (a.Status != RuleStatus.Faulted) Assert.Equal(e.Inputs.OrderBy(i => i.Key), a.Inputs.OrderBy(i => i.Key));

            // RulesEngine reports errors and business messages through the same property.
            if (a.Status == RuleStatus.Faulted) Assert.False(string.IsNullOrEmpty(e.ExceptionMessage), context);
            else if (topLevel && a.ErrorMessage != null) Assert.Equal(e.ExceptionMessage, AsReference(a.ErrorMessage));
            else Assert.True(string.IsNullOrEmpty(e.ExceptionMessage), context);
            Compare(e.ChildResults, a.Children, false);
        }
    }

    /// <summary>The only known difference between the versions: 6.0.0 drops the $ of a placeholder whose member it cannot find.</summary>
    private static string AsReference(string errorMessage) =>
#if REFERENCE_6_0_0
        Regex.Replace(errorMessage, @"\$(?=\(\w+\.)", "");
#else
        errorMessage;
#endif

    /// <summary>A typical custom action for messages: every {...} is an expression, split at ':'.</summary>
    private sealed class TemplateAction(RuleExpressionParser parser) : ActionBase
    {
        public override ValueTask<object> Run(RulesEngine.Actions.ActionContext context, RuleParameter[] parameters)
        {
            var result = context.GetContext<string>("template");
            if (string.IsNullOrWhiteSpace(result)) return new("");
            foreach (var match in Regex.Matches(result, "{.+?}").Cast<Match>().Select(m => m.Value).Distinct())
            {
                var parts = match.Replace("{", "").Replace("}", "").Split(':');
                var value = parser.Evaluate<object>(parts[0], parameters);
                result = result.Replace(match, parts.Length > 1 ? string.Format($"{{0:{parts[1]}}}", value) : value?.ToString());
            }

            return new(result);
        }
    }
}
