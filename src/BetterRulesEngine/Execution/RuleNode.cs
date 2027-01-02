using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    internal enum RuleOperator
    {
        None,
        And,
        Or,
    }

    /// <summary>
    /// A validated, immutable snapshot of a rule's structure. Taking it once also means lazily evaluated
    /// sequences (<c>Rules = rows.Select(...)</c>) are enumerated only here.
    /// </summary>
    internal sealed class RuleNode
    {
        private RuleNode(Rule rule, RuleOperator op, RuleNode[] children, ScopedParam[] localParams,
            string language, ActionNode? onSuccess, ActionNode? onFailure)
        {
            Rule = rule;
            Operator = op;
            Children = children;
            LocalParams = localParams;
            Language = language;
            OnSuccess = onSuccess;
            OnFailure = onFailure;
            HasChildActions = children.Any(c => c.HasActions);
            HasActions = onSuccess != null || onFailure != null || HasChildActions;
        }

        public Rule Rule { get; }
        public RuleOperator Operator { get; }
        public RuleNode[] Children { get; }
        public ScopedParam[] LocalParams { get; }
        public string Language { get; }
        public ActionNode? OnSuccess { get; }
        public ActionNode? OnFailure { get; }
        public bool HasActions { get; }
        public bool HasChildActions { get; }

        /// <summary>What is wrong with the definition, if it was loaded nevertheless. Such a rule is never evaluated.</summary>
        public IReadOnlyList<string>? Problems { get; private set; }

        /// <summary>The decision table row the rule was made from, if any.</summary>
        public RowNode? Row { get; private set; }

        /// <summary>Snapshots the rows of a decision table as rules.</summary>
        public static RuleNode[] CreateRows(List<Rule> rules, List<RowNode> rows, RuleEngineOptions options, List<string> errors)
        {
            var nodes = CreateAll(rules, options, errors, InvalidRuleMode.Throw);
            for (var i = 0; i < nodes.Length; i++) nodes[i].Row = rows[i];
            return nodes;
        }

        /// <summary>
        /// Snapshots the enabled rules. Any problem is added to <paramref name="errors"/>, or to the rule's
        /// <see cref="Problems"/> if invalid rules are to be kept.
        /// </summary>
        public static RuleNode[] CreateAll(IEnumerable<Rule>? rules, RuleEngineOptions options, List<string> errors, InvalidRuleMode mode)
        {
            var enabled = (rules ?? Enumerable.Empty<Rule>()).Where(r => r.Enabled).ToList();
            if (mode == InvalidRuleMode.Throw)
            {
                foreach (var name in enabled.GroupBy(r => r.RuleName).Where(g => g.Count() > 1).Select(g => g.Key)) errors.Add(RepeatedName(name));
            }

            var nodes = enabled.Select(r => Create(r, options, errors, mode)).ToArray();
            return mode == InvalidRuleMode.Throw ? nodes : MarkRepeated(nodes, RepeatedName);
        }

        public static string RepeatedName(string name) => $"Rule name `{name}` is used more than once.";

        /// <summary>Makes every rule invalid that has the name of an earlier one, unless it already is for that reason.</summary>
        public static RuleNode[] MarkRepeated(IEnumerable<RuleNode> nodes, Func<string, string> describe)
        {
            var names = new HashSet<string>();
            return nodes.Select(n =>
            {
                var name = n.Rule.RuleName;
                if (string.IsNullOrWhiteSpace(name) || names.Add(name) || n.Problems?.Contains(RepeatedName(name)) == true) return n;
                return n.WithProblem(describe(name));
            }).ToArray();
        }

        public static string DescribeProblems(Rule rule, IReadOnlyList<string> problems) =>
            $"Rule `{DisplayName(rule)}` is invalid: {string.Join(" ", problems)}";

        /// <summary>The problems of these rules and all below them.</summary>
        public static IEnumerable<RuleLoadError> GetLoadErrors(IEnumerable<RuleNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Problems != null) yield return new RuleLoadError(node.Rule, node.Problems);
                foreach (var error in GetLoadErrors(node.Children)) yield return error;
            }
        }

        // A copy, as a rule may only be invalid in one of the workflows it is injected into.
        private RuleNode WithProblem(string problem) => new RuleNode(Rule, Operator, Children, LocalParams, Language, OnSuccess, OnFailure)
        {
            Problems = (Problems ?? Array.Empty<string>()).Append(problem).ToArray(),
        };

        private static string DisplayName(Rule rule) => string.IsNullOrWhiteSpace(rule.RuleName) ? "<unnamed>" : rule.RuleName;

        private static RuleNode Create(Rule rule, RuleEngineOptions options, List<string> errors, InvalidRuleMode mode)
        {
            var problems = new List<string>();
            void Error(string message)
            {
                if (mode == InvalidRuleMode.Throw) errors.Add($"Rule `{DisplayName(rule)}`: {message}");
                else problems.Add(message);
            }

            if (string.IsNullOrWhiteSpace(rule.RuleName)) Error("RuleName is required.");

            var children = Array.Empty<RuleNode>();
            var op = RuleOperator.None;
            var hasRules = rule.Rules?.Any() == true;
            if (rule.Operator == null)
            {
                if (string.IsNullOrWhiteSpace(rule.Expression)) Error("Expression is required when Operator is not set.");
                if (hasRules) Error("Operator is required to combine Rules.");
            }
            else
            {
                switch (rule.Operator.ToUpperInvariant())
                {
                    case "AND":
                    case "ANDALSO":
                        op = RuleOperator.And;
                        break;
                    case "OR":
                    case "ORELSE":
                        op = RuleOperator.Or;
                        break;
                    default:
                        Error($"Operator `{rule.Operator}` is not supported; use And, AndAlso, Or or OrElse.");
                        break;
                }

                if (!hasRules) Error("Operator needs Rules to combine.");
                children = CreateAll(rule.Rules, options, errors, mode);
            }

            if (!string.IsNullOrWhiteSpace(rule.Output) && rule.Actions?.OnSuccess != null)
            {
                Error("Output and Actions.OnSuccess both set the output; use one of them.");
            }

            var language = RuleExpressionType.Normalize(rule.RuleExpressionType);
            var onSuccess = CreateAction(rule.Actions?.OnSuccess);
            var onFailure = CreateAction(rule.Actions?.OnFailure);
            var localParams = SnapshotParams(rule.LocalParams);
            if (!options.Languages.ContainsKey(language))
            {
                Error($"RuleExpressionType `{language}` is not registered.");
                // If the rule is kept, nothing of it can be read, and its texts must not be taken for another language.
                language = RuleExpressionType.LambdaExpression;
                localParams = Array.Empty<ScopedParam>();
                onSuccess = onFailure = null;
            }

            return new RuleNode(rule, op, children, localParams, language, onSuccess, onFailure)
            {
                Problems = problems.Count == 0 ? null : problems,
            };

            ActionNode? CreateAction(ActionInfo? info)
            {
                if (info == null) return null;
                if (options.Actions.TryGetValue(info.Name ?? "", out var action))
                {
                    return new ActionNode(action, new ActionArguments(info.Name!, info.Context));
                }

                Error($"Action `{info.Name}` is not registered.");
                return null;
            }
        }

        public static ScopedParam[] SnapshotParams(IEnumerable<ScopedParam>? source) =>
            source?.Select(p => new ScopedParam { Name = p.Name, Expression = p.Expression }).ToArray() ?? Array.Empty<ScopedParam>();
    }

    internal sealed class ActionNode
    {
        public ActionNode(IRuleAction action, ActionArguments arguments)
        {
            Action = action;
            Arguments = arguments;
            if (action is OutputExpressionAction)
            {
                try
                {
                    if (arguments.TryGet<string>("expression", out var expression)) OutputExpression = expression;
                }
                catch (ArgumentException)
                {
                    // Reported when the action actually runs.
                }
            }
            else if (action is EvaluateRuleAction)
            {
                EvaluateRule = EvaluateRuleConfig.TryCreate(arguments);
            }
        }

        public IRuleAction Action { get; }
        public ActionArguments Arguments { get; }

        /// <summary>Pre-extracted expression for the built-in <see cref="OutputExpressionAction"/>, or null.</summary>
        public string? OutputExpression { get; }

        /// <summary>Pre-extracted configuration for the built-in <see cref="EvaluateRuleAction"/>, or null.</summary>
        public EvaluateRuleConfig? EvaluateRule { get; }
    }

    internal sealed class EvaluateRuleConfig
    {
        private EvaluateRuleConfig(string workflowName, string ruleName, HashSet<string>? inputFilter, ScopedParam[]? additionalInputs)
        {
            WorkflowName = workflowName;
            RuleName = ruleName;
            InputFilter = inputFilter;
            AdditionalInputs = additionalInputs;
        }

        public string WorkflowName { get; }
        public string RuleName { get; }
        public HashSet<string>? InputFilter { get; }
        public ScopedParam[]? AdditionalInputs { get; }

        public static EvaluateRuleConfig? TryCreate(ActionArguments arguments)
        {
            try
            {
                if (!arguments.TryGet<string>("workflowName", out var workflowName) ||
                    !arguments.TryGet<string>("ruleName", out var ruleName))
                {
                    return null;
                }

                HashSet<string>? inputFilter = null;
                if (arguments.TryGet<List<string>>("inputFilter", out var filter))
                {
                    inputFilter = new HashSet<string>(filter, StringComparer.Ordinal);
                }

                ScopedParam[]? additionalInputs = null;
                if (arguments.TryGet<List<ScopedParam>>("additionalInputs", out var additional))
                {
                    additionalInputs = new ScopedParam[additional.Count];
                    for (var i = 0; i < additional.Count; i++)
                    {
                        var p = additional[i];
                        if (p == null) return null; // Reported when the action actually runs.
                        additionalInputs[i] = new ScopedParam(p.Name, p.Expression);
                    }
                }

                return new EvaluateRuleConfig(workflowName, ruleName, inputFilter, additionalInputs);
            }
            catch (ArgumentException)
            {
                // Reported when the action actually runs.
                return null;
            }
        }
    }
}
