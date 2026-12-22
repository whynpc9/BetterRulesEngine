using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRulesEngine
{
    /// <summary>A named set of rules. Property names match the RulesEngine JSON schema.</summary>
    public class Workflow
    {
        public string WorkflowName { get; set; } = "";

        /// <summary>Names of other workflows whose rules are appended to this one.</summary>
        public IEnumerable<string>? WorkflowsToInject { get; set; }

        /// <summary>Pre-3.4 name of <see cref="WorkflowsToInject"/>, still found in old configurations.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public IEnumerable<string>? WorkflowRulesToInject { set => WorkflowsToInject = value ?? WorkflowsToInject; }

        /// <summary>Language of the <see cref="GlobalParams"/> expressions.</summary>
        [JsonConverter(typeof(ExpressionTypeConverter))]
        public string RuleExpressionType { get; set; } = BetterRulesEngine.RuleExpressionType.LambdaExpression;

        /// <summary>Values computed once per execution and visible to every rule.</summary>
        public IEnumerable<ScopedParam>? GlobalParams { get; set; }

        public IEnumerable<Rule>? Rules { get; set; }

        /// <summary>
        /// Whether to stop at the first rule that passes. Null means <see cref="BetterRulesEngine.HitPolicy.Collect"/>:
        /// evaluate all. Rules of injected workflows come after this workflow's own, and follow this policy, not their
        /// own. A <see cref="DecisionTable"/> has its own policy.
        /// </summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public HitPolicy? HitPolicy { get; set; }

        /// <summary>
        /// Rows that become this workflow's rules, in place of <see cref="Rules"/>. Evaluate it with
        /// <see cref="RuleEngine.EvaluateTable(string, RuleInput[])"/>. GlobalParams are visible to its cells.
        /// </summary>
        public DecisionTable? DecisionTable { get; set; }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        /// <summary>Reads RulesEngine JSON holding either one workflow or an array of workflows.</summary>
        public static Workflow[] ParseJson(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            json = json.TrimStart('\uFEFF');
            if (json.AsSpan().TrimStart().StartsWith("[".AsSpan()))
            {
                return JsonSerializer.Deserialize<Workflow[]>(json, JsonOptions)!;
            }

            return new[] { JsonSerializer.Deserialize<Workflow>(json, JsonOptions)! };
        }
    }

    public class Rule
    {
        public Rule() { }

        public Rule(string name, string expression)
        {
            RuleName = name;
            Expression = expression;
        }

        public string RuleName { get; set; } = "";

        /// <summary>Free-form metadata; not interpreted by the engine.</summary>
        public Dictionary<string, object>? Properties { get; set; }

        /// <summary>
        /// Whether the rule applies at all, e.g. <c>order.Lines != null</c>. If false, the result is
        /// <see cref="RuleStatus.Skipped"/>, and neither the expression nor the <see cref="LocalParams"/> need repeat the
        /// check: the only params computed before the guard are those it uses, directly or through other params.
        /// </summary>
        public string? Guard { get; set; }

        /// <summary>
        /// Text for <see cref="RuleResult.Message"/> when the rule passes. Supports {expression} and
        /// {expression:format}: <c>Total {order.Total:F2} exceeds {limit}</c>.
        /// </summary>
        public string? Message { get; set; }

        /// <summary>Expression whose value becomes <see cref="RuleResult.Output"/> when the rule passes.</summary>
        public string? Output { get; set; }

        /// <summary>And / AndAlso / Or / OrElse, for a rule that combines <see cref="Rules"/>.</summary>
        public string? Operator { get; set; }

        /// <summary>Message for a failed rule. Supports $(input) and $(input.Property) placeholders.</summary>
        public string? ErrorMessage { get; set; }

        public bool Enabled { get; set; } = true;

        /// <summary>Name of the language the expressions are written in; see <see cref="RuleEngineOptions.AddLanguage"/>.</summary>
        [JsonConverter(typeof(ExpressionTypeConverter))]
        public string RuleExpressionType { get; set; } = BetterRulesEngine.RuleExpressionType.LambdaExpression;

        /// <summary>Accepted for schema compatibility only: RulesEngine never honoured it on a rule, and neither do we.</summary>
        public IEnumerable<string>? WorkflowsToInject { get; set; }

        public IEnumerable<Rule>? Rules { get; set; }

        /// <summary>
        /// Values computed before the rule's expression and visible to it, to the guard, children and actions. Those the
        /// <see cref="Guard"/> does not use are only computed once it has passed.
        /// </summary>
        public IEnumerable<ScopedParam>? LocalParams { get; set; }

        public string? Expression { get; set; }

        public RuleActions? Actions { get; set; }

        public string? SuccessEvent { get; set; }
    }

    public class ScopedParam
    {
        public ScopedParam() { }

        public ScopedParam(string name, string? expression)
        {
            Name = name;
            Expression = expression;
        }

        public string Name { get; set; } = "";
        public string? Expression { get; set; }
    }

    public class RuleActions
    {
        public ActionInfo? OnSuccess { get; set; }
        public ActionInfo? OnFailure { get; set; }
    }

    public class ActionInfo
    {
        public string Name { get; set; } = "";
        public Dictionary<string, object>? Context { get; set; }
    }

    /// <summary>Well-known expression languages.</summary>
    public static class RuleExpressionType
    {
        /// <summary>The Dynamic LINQ dialect used by RulesEngine.</summary>
        public const string LambdaExpression = "LambdaExpression";

        internal static string Normalize(string? value) =>
            string.IsNullOrWhiteSpace(value) || value == "0" ? LambdaExpression : value!;
    }

    /// <summary>RulesEngine configurations contain both "LambdaExpression" and its enum value 0.</summary>
    internal sealed class ExpressionTypeConverter : JsonConverter<string>
    {
        public override bool HandleNull => true;

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            RuleExpressionType.Normalize(reader.TokenType switch
            {
                JsonTokenType.Number => reader.GetInt32().ToString(),
                JsonTokenType.Null => null,
                _ => reader.GetString(),
            });

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
