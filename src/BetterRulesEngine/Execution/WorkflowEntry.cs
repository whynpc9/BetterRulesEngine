using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    /// <summary>A registered workflow and the plans made for the input types seen so far.</summary>
    internal sealed class WorkflowEntry
    {
        private readonly ConcurrentDictionary<InputShape, WorkflowPlan> _plans = new ConcurrentDictionary<InputShape, WorkflowPlan>();
        private readonly string _globalsLanguage;
        private readonly ScopedParam[] _globals;
        private readonly RuleNode[] _rules;
        private WorkflowPlan? _lastPlan;

        private WorkflowEntry(string name, string[] injected, string globalsLanguage, ScopedParam[] globals, RuleNode[] rules,
            TableNode? table)
        {
            Name = name;
            Table = table;
            Injected = injected;
            _globalsLanguage = globalsLanguage;
            _globals = globals;
            _rules = rules;
        }

        public string Name { get; }
        public string[] Injected { get; }

        /// <summary>The decision table the rules were made from, if any.</summary>
        public TableNode? Table { get; }

        public WorkflowEntry WithoutPlans() => new WorkflowEntry(Name, Injected, _globalsLanguage, _globals, _rules, Table);

        public static WorkflowEntry Create(Workflow workflow, RuleEngineOptions options)
        {
            if (workflow == null) throw new ArgumentException("A workflow is null.");
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(workflow.WorkflowName)) errors.Add("WorkflowName is required.");

            var injected = workflow.WorkflowsToInject?.ToArray() ?? Array.Empty<string>();
            var hasRules = workflow.Rules?.Any() == true;
            if (workflow.DecisionTable != null)
            {
                if (hasRules) errors.Add("Rules and DecisionTable cannot both be set; the table's rows are the rules.");
                if (injected.Length > 0) errors.Add("WorkflowsToInject cannot be used with a DecisionTable.");
            }
            else if (!hasRules && injected.Length == 0)
            {
                errors.Add("Rules, WorkflowsToInject or DecisionTable is required.");
            }

            var language = RuleExpressionType.Normalize(workflow.RuleExpressionType);
            if (!options.Languages.ContainsKey(language)) errors.Add($"RuleExpressionType `{language}` is not registered.");

            TableNode? table = null;
            RuleNode[] rules;
            if (workflow.DecisionTable != null)
            {
                var (node, tableRules, rows) = DecisionTableRules.Create(workflow.DecisionTable, errors);
                table = node;
                rules = RuleNode.CreateRows(tableRules, rows, options, errors);
            }
            else
            {
                rules = RuleNode.CreateAll(workflow.Rules, options, errors);
            }

            if (errors.Count > 0) throw new WorkflowValidationException(workflow.WorkflowName, errors);
            return new WorkflowEntry(workflow.WorkflowName, injected, language, RuleNode.SnapshotParams(workflow.GlobalParams), rules, table);
        }

        public WorkflowPlan GetPlan(Dictionary<string, WorkflowEntry> workflows, RuleEngineOptions options, RuleInput[] inputs, Type[] types)
        {
            // Nearly all calls repeat the shape of the previous one.
            var last = _lastPlan;
            if (last != null && last.Matches(inputs, types)) return last;

            var shape = new InputShape(inputs.Select(i => i.Name).ToArray(), types);
            if (!_plans.TryGetValue(shape, out var plan))
            {
                RuleEngine.CheckNames(inputs);
                plan = new WorkflowPlan(Name, options, _globalsLanguage, _globals, CollectRules(workflows), Table, inputs, types, shape);
                if (_plans.Count >= options.MaxCachedExpressions) _plans.Clear();
                plan = _plans.GetOrAdd(shape, plan);
            }

            return _lastPlan = plan;
        }

        private RuleNode[] CollectRules(Dictionary<string, WorkflowEntry> workflows)
        {
            if (Injected.Length == 0) return _rules;
            var rules = new List<RuleNode>();
            Collect(this, new Stack<string>());

            var repeated = rules.GroupBy(r => r.Rule.RuleName).FirstOrDefault(g => g.Count() > 1);
            if (repeated != null) throw new WorkflowValidationException(Name, new[] { $"Rule name `{repeated.Key}` is used more than once after injection." });
            return rules.ToArray();

            void Collect(WorkflowEntry entry, Stack<string> path)
            {
                if (path.Contains(entry.Name)) throw new WorkflowValidationException(Name, new[] { $"Workflow `{entry.Name}` injects itself." });
                path.Push(entry.Name);
                rules.AddRange(entry._rules);
                foreach (var name in entry.Injected)
                {
                    if (!workflows.TryGetValue(name, out var injected)) throw new WorkflowValidationException(Name, new[] { $"Could not find injected workflow `{name}`." });
                    if (injected.Table != null) throw new WorkflowValidationException(Name, new[] { $"Workflow `{name}` is a decision table and cannot be injected." });
                    Collect(injected, path);
                }

                path.Pop();
            }
        }
    }
}
