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
            HasActions = onSuccess != null || onFailure != null || children.Any(c => c.HasActions);
        }

        public Rule Rule { get; }
        public RuleOperator Operator { get; }
        public RuleNode[] Children { get; }
        public ScopedParam[] LocalParams { get; }
        public string Language { get; }
        public ActionNode? OnSuccess { get; }
        public ActionNode? OnFailure { get; }
        public bool HasActions { get; }

        /// <summary>The decision table row the rule was made from, if any.</summary>
        public RowNode? Row { get; private set; }

        /// <summary>Snapshots the rows of a decision table as rules.</summary>
        public static RuleNode[] CreateRows(List<Rule> rules, List<RowNode> rows, RuleEngineOptions options, List<string> errors)
        {
            var nodes = CreateAll(rules, options, errors);
            for (var i = 0; i < nodes.Length; i++) nodes[i].Row = rows[i];
            return nodes;
        }

        /// <summary>Snapshots the enabled rules, adding any problem to <paramref name="errors"/>.</summary>
        public static RuleNode[] CreateAll(IEnumerable<Rule>? rules, RuleEngineOptions options, List<string> errors)
        {
            var all = (rules ?? Enumerable.Empty<Rule>()).ToList();
            foreach (var name in all.Where(r => r.Enabled).GroupBy(r => r.RuleName).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                errors.Add($"Rule name `{name}` is used more than once.");
            }

            return all.Select(r => Create(r, options, errors)).Where(n => n.Rule.Enabled).ToArray();
        }

        private static RuleNode Create(Rule rule, RuleEngineOptions options, List<string> errors)
        {
            var name = string.IsNullOrWhiteSpace(rule.RuleName) ? "<unnamed>" : rule.RuleName;
            void Error(string message) => errors.Add($"Rule `{name}`: {message}");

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
                children = CreateAll(rule.Rules, options, errors);
            }

            if (!string.IsNullOrWhiteSpace(rule.Output) && rule.Actions?.OnSuccess != null)
            {
                Error("Output and Actions.OnSuccess both set the output; use one of them.");
            }

            var language = RuleExpressionType.Normalize(rule.RuleExpressionType);
            if (!options.Languages.ContainsKey(language)) Error($"RuleExpressionType `{language}` is not registered.");

            return new RuleNode(rule, op, children, SnapshotParams(rule.LocalParams), language,
                CreateAction(rule.Actions?.OnSuccess), CreateAction(rule.Actions?.OnFailure));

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
        }

        public IRuleAction Action { get; }
        public ActionArguments Arguments { get; }
    }
}
