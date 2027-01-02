using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>A registered workflow and the plans made for the input types seen so far.</summary>
    internal sealed class WorkflowEntry
    {
        private const int FastCacheLimit = 8;

        private readonly ConcurrentDictionary<InputShape, WorkflowPlan> _plans = new ConcurrentDictionary<InputShape, WorkflowPlan>();
        private readonly string _globalsLanguage;
        private readonly ScopedParam[] _globals;
        private readonly RuleNode[] _rules;
        private readonly HitPolicy _hitPolicy;
        private WorkflowPlan[] _fastPlans = Array.Empty<WorkflowPlan>();
        private int _planCount;

        private WorkflowEntry(string name, string[] injected, string globalsLanguage, ScopedParam[] globals, RuleNode[] rules,
            TableNode? table, HitPolicy hitPolicy)
        {
            _hitPolicy = hitPolicy;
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

        public WorkflowPlan[] FastPlans => Volatile.Read(ref _fastPlans);

        public WorkflowEntry WithoutPlans() => new WorkflowEntry(Name, Injected, _globalsLanguage, _globals, _rules, Table, _hitPolicy);

        public static WorkflowEntry Create(Workflow workflow, RuleEngineOptions options)
        {
            if (workflow == null) throw new ArgumentException("A workflow is null.");
            var errors = new List<string>();
            if (string.IsNullOrWhiteSpace(workflow.WorkflowName)) errors.Add("WorkflowName is required.");

            var injected = SnapshotInjected(workflow.WorkflowsToInject);
            IEnumerable<Rule>? rulesSource = workflow.Rules;
            bool hasRules;
            if (rulesSource == null)
            {
                hasRules = false;
            }
            else if (rulesSource is ICollection<Rule> ruleCol)
            {
                hasRules = ruleCol.Count > 0;
            }
            else if (rulesSource is IReadOnlyCollection<Rule> roRuleCol)
            {
                hasRules = roRuleCol.Count > 0;
            }
            else if (workflow.DecisionTable != null)
            {
                using var enumerator = rulesSource.GetEnumerator();
                hasRules = enumerator.MoveNext();
            }
            else
            {
                var materialized = new List<Rule>(rulesSource);
                rulesSource = materialized;
                hasRules = materialized.Count > 0;
            }

            if (workflow.DecisionTable != null)
            {
                if (hasRules) errors.Add("Rules and DecisionTable cannot both be set; the table's rows are the rules.");
                if (injected.Length > 0) errors.Add("WorkflowsToInject cannot be used with a DecisionTable.");
                if (workflow.HitPolicy != null) errors.Add("HitPolicy must be set on the DecisionTable, not on its workflow.");
            }
            else if (!hasRules && injected.Length == 0)
            {
                errors.Add("Rules, WorkflowsToInject or DecisionTable is required.");
            }

            if (workflow.HitPolicy is { } policy && (policy == HitPolicy.Unique || !Enum.IsDefined(typeof(HitPolicy), policy)))
            {
                errors.Add($"HitPolicy `{policy}` is not supported; use Collect, First or FirstPassed.");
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
                rules = hasRules ? RuleNode.CreateAll(rulesSource, options, errors, options.InvalidRules) : Array.Empty<RuleNode>();
            }

            if (errors.Count > 0) throw new WorkflowValidationException(workflow.WorkflowName, errors);
            return new WorkflowEntry(workflow.WorkflowName, injected, language, RuleNode.SnapshotParams(workflow.GlobalParams), rules, table,
                table?.HitPolicy ?? workflow.HitPolicy ?? HitPolicy.Collect);
        }

        public WorkflowPlan GetPlan(Dictionary<string, WorkflowEntry> workflows, RuleEngineOptions options, RuleInput[] inputs, Type[] types,
            bool skipFastCheck = false)
        {
            if (!skipFastCheck)
            {
                var fast = Volatile.Read(ref _fastPlans);
                for (var i = 0; i < fast.Length; i++)
                {
                    if (fast[i].Matches(inputs, types)) return fast[i];
                }
            }

            var names = inputs.Length == 0 ? Array.Empty<string>() : new string[inputs.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                names[i] = inputs[i].Name ?? throw new ArgumentException("An input needs a name.");
            }

            var shape = new InputShape(names, types);
            if (!_plans.TryGetValue(shape, out var plan))
            {
                RuleEngine.CheckNames(inputs);
                var created = new WorkflowPlan(Name, options, _globalsLanguage, _globals, CollectRules(workflows, options), Table, _hitPolicy, inputs, types, shape);
                if (Volatile.Read(ref _planCount) >= options.MaxCachedExpressions)
                {
                    _plans.Clear();
                    Volatile.Write(ref _planCount, 0);
                    Volatile.Write(ref _fastPlans, Array.Empty<WorkflowPlan>());
                }

                plan = _plans.GetOrAdd(shape, created);
                if (ReferenceEquals(plan, created)) Interlocked.Increment(ref _planCount);
            }

            TryCacheFast(plan);
            return plan;
        }

        private void TryCacheFast(WorkflowPlan plan)
        {
            while (true)
            {
                var current = Volatile.Read(ref _fastPlans);
                if (current.Length >= FastCacheLimit) return;
                for (var i = 0; i < current.Length; i++)
                {
                    if (ReferenceEquals(current[i], plan)) return;
                }

                var next = new WorkflowPlan[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = plan;
                if (ReferenceEquals(Interlocked.CompareExchange(ref _fastPlans, next, current), current)) return;
            }
        }

        public IReadOnlyList<RuleLoadError> GetLoadErrors(Dictionary<string, WorkflowEntry> workflows, RuleEngineOptions options) =>
            RuleNode.GetLoadErrors(CollectRules(workflows, options)).ToArray();

        private RuleNode[] CollectRules(Dictionary<string, WorkflowEntry> workflows, RuleEngineOptions options)
        {
            if (Injected.Length == 0) return _rules;
            var rules = new List<RuleNode>();
            Collect(this, new Stack<string>());

            if (options.InvalidRules == InvalidRuleMode.Fault) return RuleNode.MarkRepeated(rules, RepeatedName);
            var repeated = FindFirstRepeatedName(rules);
            if (repeated != null) throw new WorkflowValidationException(Name, new[] { RepeatedName(repeated) });
            return rules.ToArray();

            static string RepeatedName(string name) => $"Rule name `{name}` is used more than once after injection.";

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

        private static string[] SnapshotInjected(IEnumerable<string>? injected)
        {
            if (injected == null) return Array.Empty<string>();
            if (injected is ICollection<string> col)
            {
                if (col.Count == 0) return Array.Empty<string>();
                var arr = new string[col.Count];
                col.CopyTo(arr, 0);
                return arr;
            }

            if (injected is IReadOnlyCollection<string> roCol)
            {
                if (roCol.Count == 0) return Array.Empty<string>();
                var arr = new string[roCol.Count];
                var i = 0;
                foreach (var s in roCol) arr[i++] = s;
                return arr;
            }

            List<string>? list = null;
            foreach (var s in injected)
            {
                list ??= new List<string>();
                list.Add(s);
            }

            return list == null ? Array.Empty<string>() : list.ToArray();
        }

        private static string? FindFirstRepeatedName(List<RuleNode> rules)
        {
            var count = rules.Count;
            if (count <= 1) return null;
            if (count <= 4)
            {
                for (var i = 0; i < count; i++)
                {
                    var name = rules[i].Rule.RuleName;
                    for (var j = i + 1; j < count; j++)
                    {
                        if (string.Equals(rules[j].Rule.RuleName, name, StringComparison.Ordinal)) return name;
                    }
                }

                return null;
            }

            var seen = new HashSet<string>();
            HashSet<string>? duplicates = null;
            for (var i = 0; i < count; i++)
            {
                var name = rules[i].Rule.RuleName;
                if (!seen.Add(name))
                {
                    duplicates ??= new HashSet<string>();
                    duplicates.Add(name);
                }
            }

            if (duplicates == null) return null;
            for (var i = 0; i < count; i++)
            {
                var name = rules[i].Rule.RuleName;
                if (duplicates.Contains(name)) return name;
            }

            return null;
        }
    }
}
