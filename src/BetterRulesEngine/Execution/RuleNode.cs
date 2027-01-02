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
            var hasChildActions = false;
            for (var i = 0; i < children.Length; i++)
            {
                if (children[i].HasActions)
                {
                    hasChildActions = true;
                    break;
                }
            }

            HasChildActions = hasChildActions;
            HasActions = onSuccess != null || onFailure != null || hasChildActions;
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
        public static RuleNode[] CreateAll(IEnumerable<Rule>? rules, RuleEngineOptions options, List<string> errors, InvalidRuleMode mode) =>
            CreateAll(rules, options, errors, mode, out _);

        public static RuleNode[] CreateAll(IEnumerable<Rule>? rules, RuleEngineOptions options, List<string> errors, InvalidRuleMode mode,
            out bool hadAny)
        {
            hadAny = false;
            if (rules == null) return Array.Empty<RuleNode>();

            List<Rule>? enabled = null;
            if (rules is IList<Rule> list)
            {
                var total = list.Count;
                if (total == 0) return Array.Empty<RuleNode>();
                hadAny = true;
                for (var i = 0; i < total; i++)
                {
                    var r = list[i];
                    if (r.Enabled)
                    {
                        enabled ??= new List<Rule>(total);
                        enabled.Add(r);
                    }
                }
            }
            else if (rules is IReadOnlyList<Rule> roList)
            {
                var total = roList.Count;
                if (total == 0) return Array.Empty<RuleNode>();
                hadAny = true;
                for (var i = 0; i < total; i++)
                {
                    var r = roList[i];
                    if (r.Enabled)
                    {
                        enabled ??= new List<Rule>(total);
                        enabled.Add(r);
                    }
                }
            }
            else
            {
                foreach (var r in rules)
                {
                    hadAny = true;
                    if (r.Enabled)
                    {
                        enabled ??= new List<Rule>();
                        enabled.Add(r);
                    }
                }
            }

            if (enabled == null) return Array.Empty<RuleNode>();
            var count = enabled.Count;
            if (mode == InvalidRuleMode.Throw && count > 1)
            {
                ReportDuplicateNames(enabled, errors);
            }

            var nodes = new RuleNode[count];
            for (var i = 0; i < count; i++) nodes[i] = Create(enabled[i], options, errors, mode);
            return mode == InvalidRuleMode.Throw ? nodes : MarkRepeated(nodes, RepeatedName);
        }

        private static void ReportDuplicateNames(List<Rule> enabled, List<string> errors)
        {
            var count = enabled.Count;
            if (count <= 4)
            {
                for (var i = 0; i < count; i++)
                {
                    var name = enabled[i].RuleName;
                    var duplicate = false;
                    for (var j = i + 1; j < count; j++)
                    {
                        if (string.Equals(enabled[j].RuleName, name, StringComparison.Ordinal))
                        {
                            duplicate = true;
                            break;
                        }
                    }

                    if (!duplicate) continue;
                    var alreadyReported = false;
                    for (var k = 0; k < i; k++)
                    {
                        if (string.Equals(enabled[k].RuleName, name, StringComparison.Ordinal))
                        {
                            alreadyReported = true;
                            break;
                        }
                    }

                    if (!alreadyReported) errors.Add(RepeatedName(name));
                }

                return;
            }

            var seen = new HashSet<string>();
            HashSet<string>? duplicates = null;
            for (var i = 0; i < count; i++)
            {
                var name = enabled[i].RuleName;
                if (!seen.Add(name))
                {
                    duplicates ??= new HashSet<string>();
                    duplicates.Add(name);
                }
            }

            if (duplicates == null) return;
            for (var i = 0; i < count; i++)
            {
                var name = enabled[i].RuleName;
                if (duplicates.Remove(name))
                {
                    errors.Add(RepeatedName(name));
                    if (duplicates.Count == 0) break;
                }
            }
        }

        public static string RepeatedName(string name) => $"Rule name `{name}` is used more than once.";

        /// <summary>Makes every rule invalid that has the name of an earlier one, unless it already is for that reason.</summary>
        public static RuleNode[] MarkRepeated(IReadOnlyList<RuleNode> nodes, Func<string, string> describe)
        {
            var count = nodes.Count;
            if (count == 0) return Array.Empty<RuleNode>();
            if (count == 1) return nodes is RuleNode[] singleArr ? singleArr : new[] { nodes[0] };

            var names = new HashSet<string>();
            RuleNode[]? result = nodes as RuleNode[];
            var copied = false;
            for (var i = 0; i < count; i++)
            {
                var n = nodes[i];
                var name = n.Rule.RuleName;
                if (string.IsNullOrWhiteSpace(name) || names.Add(name) || HasProblem(n.Problems, RepeatedName(name))) continue;
                if (!copied)
                {
                    var next = new RuleNode[count];
                    for (var j = 0; j < count; j++) next[j] = nodes[j];
                    result = next;
                    copied = true;
                }

                result![i] = n.WithProblem(describe(name));
            }

            if (result != null) return result;
            var arr = new RuleNode[count];
            for (var i = 0; i < count; i++) arr[i] = nodes[i];
            return arr;
        }

        private static bool HasProblem(IReadOnlyList<string>? problems, string target)
        {
            if (problems == null) return false;
            for (var i = 0; i < problems.Count; i++)
            {
                if (string.Equals(problems[i], target, StringComparison.Ordinal)) return true;
            }

            return false;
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
        private RuleNode WithProblem(string problem)
        {
            var prev = Problems;
            var prevCount = prev?.Count ?? 0;
            var next = new string[prevCount + 1];
            for (var i = 0; i < prevCount; i++) next[i] = prev![i];
            next[prevCount] = problem;
            return new RuleNode(Rule, Operator, Children, LocalParams, Language, OnSuccess, OnFailure) { Problems = next };
        }

        private static string DisplayName(Rule rule) => string.IsNullOrWhiteSpace(rule.RuleName) ? "<unnamed>" : rule.RuleName;

        private static bool HasAnyRule(IEnumerable<Rule>? rules)
        {
            if (rules == null) return false;
            if (rules is ICollection<Rule> col) return col.Count > 0;
            if (rules is IReadOnlyCollection<Rule> roCol) return roCol.Count > 0;
            using var enumerator = rules.GetEnumerator();
            return enumerator.MoveNext();
        }

        private static RuleNode Create(Rule rule, RuleEngineOptions options, List<string> errors, InvalidRuleMode mode)
        {
            List<string>? problems = null;
            void Error(string message)
            {
                if (mode == InvalidRuleMode.Throw) errors.Add($"Rule `{DisplayName(rule)}`: {message}");
                else (problems ??= new List<string>()).Add(message);
            }

            if (string.IsNullOrWhiteSpace(rule.RuleName)) Error("RuleName is required.");

            var children = Array.Empty<RuleNode>();
            var op = RuleOperator.None;
            if (rule.Operator == null)
            {
                if (string.IsNullOrWhiteSpace(rule.Expression)) Error("Expression is required when Operator is not set.");
                if (HasAnyRule(rule.Rules)) Error("Operator is required to combine Rules.");
            }
            else
            {
                if (string.Equals(rule.Operator, "And", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(rule.Operator, "AndAlso", StringComparison.OrdinalIgnoreCase))
                {
                    op = RuleOperator.And;
                }
                else if (string.Equals(rule.Operator, "Or", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(rule.Operator, "OrElse", StringComparison.OrdinalIgnoreCase))
                {
                    op = RuleOperator.Or;
                }
                else
                {
                    Error($"Operator `{rule.Operator}` is not supported; use And, AndAlso, Or or OrElse.");
                }

                children = CreateAll(rule.Rules, options, errors, mode, out var hasRules);
                if (!hasRules) Error("Operator needs Rules to combine.");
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
                Problems = problems,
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

        public static ScopedParam[] SnapshotParams(IEnumerable<ScopedParam>? source)
        {
            if (source == null) return Array.Empty<ScopedParam>();
            if (source is IList<ScopedParam> list)
            {
                var count = list.Count;
                if (count == 0) return Array.Empty<ScopedParam>();
                var result = new ScopedParam[count];
                for (var i = 0; i < count; i++)
                {
                    var p = list[i];
                    result[i] = new ScopedParam { Name = p.Name, Expression = p.Expression };
                }

                return result;
            }

            if (source is IReadOnlyList<ScopedParam> roList)
            {
                var count = roList.Count;
                if (count == 0) return Array.Empty<ScopedParam>();
                var result = new ScopedParam[count];
                for (var i = 0; i < count; i++)
                {
                    var p = roList[i];
                    result[i] = new ScopedParam { Name = p.Name, Expression = p.Expression };
                }

                return result;
            }

            List<ScopedParam>? items = null;
            foreach (var p in source)
            {
                items ??= new List<ScopedParam>();
                items.Add(new ScopedParam { Name = p.Name, Expression = p.Expression });
            }

            return items == null ? Array.Empty<ScopedParam>() : items.ToArray();
        }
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
