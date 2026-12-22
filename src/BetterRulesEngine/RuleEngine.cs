using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    /// <summary>
    /// Evaluates workflows, and single expressions, against named inputs. Thread-safe. Compiled code is kept per
    /// engine, so create one and reuse it.
    /// </summary>
    public sealed class RuleEngine
    {
        private readonly RuleEngineOptions _options;
        private readonly object _writeLock = new object();
        private readonly ConcurrentDictionary<InputShape, ExpressionScope> _adHocScopes =
            new ConcurrentDictionary<InputShape, ExpressionScope>();
        private Tuple<InputShape, ExpressionScope>? _lastAdHocScope;

        // Replaced as a whole on every change, so executions always see a consistent set of workflows.
        private volatile Dictionary<string, WorkflowEntry> _workflows = new Dictionary<string, WorkflowEntry>();

        public RuleEngine(RuleEngineOptions? options = null)
        {
            _options = (options ?? new RuleEngineOptions()).Clone();
            _options.InputAdapters.Add(ExpandoAdapter.Instance);
        }

        public RuleEngine(IEnumerable<Workflow> workflows, RuleEngineOptions? options = null) : this(options) =>
            Update(workflows, false);

        /// <summary>Creates an engine from RulesEngine JSON; see <see cref="Workflow.ParseJson"/>.</summary>
        public static RuleEngine FromJson(string json, RuleEngineOptions? options = null) =>
            new RuleEngine(Workflow.ParseJson(json), options);

        public IReadOnlyCollection<string> WorkflowNames => _workflows.Keys;

        public bool ContainsWorkflow(string workflowName) => _workflows.ContainsKey(workflowName);

        /// <summary>Adds workflows. Either all of them are added, or none.</summary>
        /// <exception cref="WorkflowValidationException">A definition is invalid, or its name is taken.</exception>
        public void AddWorkflow(params Workflow[] workflows) => Update(workflows, false);

        /// <summary>Adds workflows, replacing those of the same name. Executions in progress are not affected.</summary>
        /// <exception cref="WorkflowValidationException">A definition is invalid.</exception>
        public void AddOrUpdateWorkflow(params Workflow[] workflows) => Update(workflows, true);

        public bool RemoveWorkflow(string workflowName)
        {
            lock (_writeLock)
            {
                var next = CopyWorkflows();
                if (!next.Remove(workflowName)) return false;
                _workflows = next;
                return true;
            }
        }

        public void ClearWorkflows()
        {
            lock (_writeLock) _workflows = new Dictionary<string, WorkflowEntry>();
        }

        /// <summary>
        /// Lists the workflow's rules that are invalid but were kept because of <see cref="RuleEngineOptions.InvalidRules"/>,
        /// including child rules and those of injected workflows. Expressions are not checked; use <see cref="Validate"/>.
        /// </summary>
        /// <exception cref="ArgumentException">The workflow does not exist.</exception>
        /// <exception cref="WorkflowValidationException">A workflow it injects does not exist.</exception>
        public IReadOnlyList<RuleLoadError> GetLoadErrors(string workflowName)
        {
            var workflows = _workflows;
            return GetEntry(workflows, workflowName).GetLoadErrors(workflows, _options);
        }

        /// <summary>Evaluates the rules of a workflow without running their actions.</summary>
        /// <exception cref="ArgumentException">The workflow does not exist, or an input name is repeated.</exception>
        public WorkflowResult Evaluate(string workflowName, params RuleInput[] inputs) =>
            Evaluate(workflowName, inputs, CancellationToken.None);

        /// <inheritdoc cref="Evaluate(string, RuleInput[])"/>
        /// <param name="workflowName">The workflow to run.</param>
        /// <param name="inputs">The values rules can use.</param>
        /// <param name="cancellationToken">Checked before every rule. A running expression cannot be interrupted.</param>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        public WorkflowResult Evaluate(string workflowName, RuleInput[] inputs, CancellationToken cancellationToken)
        {
            var plan = GetPlan(workflowName, inputs, out var values);
            return new WorkflowResult(workflowName, plan.Evaluate(values, cancellationToken));
        }

        /// <summary>
        /// Evaluates a workflow made from a <see cref="Workflow.DecisionTable"/> and returns the matching rows. With
        /// <see cref="HitPolicy.First"/> evaluation stops at the first row that matches, or that cannot be evaluated.
        /// </summary>
        /// <exception cref="ArgumentException">The workflow does not exist, has no decision table, or an input name is repeated.</exception>
        /// <exception cref="AggregateException">An evaluated row could not be compiled or evaluated, or its outputs failed.</exception>
        /// <exception cref="RuleException">With <see cref="RuleEngineOptions.ThrowOnError"/>, a row's condition failed.</exception>
        public DecisionResult EvaluateTable(string workflowName, params RuleInput[] inputs) =>
            EvaluateTable(workflowName, inputs, CancellationToken.None);

        /// <inheritdoc cref="EvaluateTable(string, RuleInput[])"/>
        /// <param name="workflowName">The workflow to run.</param>
        /// <param name="inputs">The values the table can use.</param>
        /// <param name="cancellationToken">Checked before every row.</param>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        public DecisionResult EvaluateTable(string workflowName, RuleInput[] inputs, CancellationToken cancellationToken)
        {
            var plan = GetPlan(workflowName, inputs, out var values);
            var table = plan.Table ?? throw new ArgumentException($"Workflow `{workflowName}` has no DecisionTable.");
            var results = new WorkflowResult(workflowName, plan.Evaluate(values, cancellationToken)).ThrowIfErrors();
            var hits = new List<DecisionHit>();
            foreach (var result in results)
            {
                if (result.IsSuccess) hits.Add(new DecisionHit(result, result.Node.Row!.Number, table.Outputs));
            }

            return new DecisionResult(results, hits.ToArray());
        }

        /// <summary>Evaluates the rules of a workflow, then runs the action of each result, children first.</summary>
        /// <inheritdoc cref="Evaluate(string, RuleInput[])" path="/exception"/>
        public ValueTask<WorkflowResult> ExecuteAsync(string workflowName, params RuleInput[] inputs) =>
            ExecuteAsync(workflowName, inputs, CancellationToken.None);

        /// <inheritdoc cref="ExecuteAsync(string, RuleInput[])"/>
        /// <param name="workflowName">The workflow to run.</param>
        /// <param name="inputs">The values rules can use.</param>
        /// <param name="cancellationToken">Checked before every rule and action, and passed to actions.</param>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        public ValueTask<WorkflowResult> ExecuteAsync(string workflowName, RuleInput[] inputs, CancellationToken cancellationToken)
        {
            var plan = GetPlan(workflowName, inputs, out var values);
            var results = plan.Evaluate(values, cancellationToken);
            var result = new WorkflowResult(workflowName, results);
            return plan.HasActions ? RunActionsAsync(result, results, cancellationToken) : new ValueTask<WorkflowResult>(result);
        }

        private async ValueTask<WorkflowResult> RunActionsAsync(WorkflowResult result, RuleResult[] rules, CancellationToken cancellationToken)
        {
            foreach (var rule in rules)
            {
                if (rule.Node.HasActions) await RunActionsAsync(result.WorkflowName, rule, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        /// <summary>Evaluates a single top-level rule and runs its own action (not those of its children).</summary>
        /// <exception cref="ArgumentException">The workflow or an enabled rule of that name does not exist.</exception>
        public ValueTask<RuleResult> ExecuteRuleAsync(string workflowName, string ruleName, params RuleInput[] inputs) =>
            ExecuteRuleAsync(workflowName, ruleName, inputs, 0, CancellationToken.None);

        /// <inheritdoc cref="ExecuteRuleAsync(string, string, RuleInput[])"/>
        public ValueTask<RuleResult> ExecuteRuleAsync(string workflowName, string ruleName, RuleInput[] inputs, CancellationToken cancellationToken) =>
            ExecuteRuleAsync(workflowName, ruleName, inputs, 0, cancellationToken);

        internal async ValueTask<RuleResult> ExecuteRuleAsync(string workflowName, string ruleName, RuleInput[] inputs,
            int depth, CancellationToken cancellationToken)
        {
            var plan = GetPlan(workflowName, inputs, out var values);
            var result = plan.EvaluateRule(ruleName, values, cancellationToken) ??
                throw new ArgumentException($"Workflow `{workflowName}` does not contain an enabled rule named `{ruleName}`.");
            await RunActionAsync(workflowName, result, depth, cancellationToken).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Compiles a workflow for the given inputs and returns everything that is invalid, action expressions included.
        /// Values are not needed: <c>engine.Validate("Discount", RuleInput.OfType("customer", typeof(Customer)))</c>.
        /// What was compiled is kept, so this also warms up the engine for inputs of these types. It uses several threads
        /// for large workflows, unless <see cref="RuleEngineOptions.ExpressionCompiler"/> is replaced.
        /// </summary>
        public IReadOnlyList<RuleException> Validate(string workflowName, params RuleInput[] inputs) =>
            GetPlan(workflowName, inputs, out _).Validate();

        /// <summary>Evaluates a single expression. It is compiled only once per set of input types.</summary>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="RuleException">The expression failed. The inner exception is the original one.</exception>
        public T EvaluateExpression<T>(string expression, params RuleInput[] inputs)
        {
            var scope = GetAdHocScope(inputs, out var values);
            return scope.Evaluate<T>(expression, values);
        }

        /// <summary>Checks an expression without evaluating it. Returns null if it is valid.</summary>
        public RuleExpressionException? CheckExpression<T>(string expression, params RuleInput[] inputs) =>
            GetAdHocScope(inputs, out _).Check<T>(expression);

        /// <summary>Lists the inputs and members an expression reads, without evaluating it.</summary>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        public ExpressionReferences GetExpressionReferences(string expression, params RuleInput[] inputs)
        {
            var scope = GetAdHocScope(inputs, out _);
            var references = new ReferenceCollector(scope.Slots);
            var error = scope.Collect<object?>(expression, references);
            if (error != null) throw error;
            return new ExpressionReferences(references.Inputs, references.Members);
        }

        /// <summary>
        /// Lists the inputs and members each top-level rule reads, e.g. to find the rules affected by a change. Values are
        /// not needed: pass <see cref="RuleInput.OfType"/>. Custom actions are covered if they implement
        /// <see cref="IRuleAction.Validate"/>. A rule chained with EvaluateRule is listed with its own workflow.
        /// </summary>
        public IReadOnlyList<RuleReferences> GetRuleReferences(string workflowName, params RuleInput[] inputs) =>
            GetPlan(workflowName, inputs, out _).GetReferences();

        /// <summary>Fills in a template: <c>engine.Format("Shipped {order.ShippedAt:yyyy-MM-dd}", ("order", order))</c>.</summary>
        /// <exception cref="RuleExpressionException">An expression in the template is invalid.</exception>
        /// <exception cref="RuleException">An expression in the template failed. The inner exception is the original one.</exception>
        public string Format(string template, params RuleInput[] inputs)
        {
            var scope = GetAdHocScope(inputs, out var values);
            return scope.Format(template, values);
        }

        private async ValueTask RunActionsAsync(string workflowName, RuleResult result, CancellationToken cancellationToken)
        {
            for (var i = 0; i < result.Children.Count; i++)
            {
                var child = result.Children[i];
                if (child.Node.HasActions) await RunActionsAsync(workflowName, child, cancellationToken).ConfigureAwait(false);
            }

            await RunActionAsync(workflowName, result, 0, cancellationToken).ConfigureAwait(false);
        }

        private async ValueTask RunActionAsync(string workflowName, RuleResult result, int depth, CancellationToken cancellationToken)
        {
            var action = result.IsSuccess ? result.Node.OnSuccess : result.Node.OnFailure;
            if (action == null) return;
            cancellationToken.ThrowIfCancellationRequested();
            var started = Observers.GetTimestamp(_options.Observers);
            Exception? error = null;
            try
            {
                var context = new ActionContext(this, result, action.Arguments, depth, cancellationToken);
                result.Output = await action.Action.ExecuteAsync(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.OutputException = error = ErrorCause.Of(ex).ToException(
                    $"Error while executing action `{action.Arguments.ActionName}` of rule `{result.RuleName}`", result.RuleName);
            }

            Observers.ActionExecuted(_options.Observers, workflowName, result, error, started);
        }

        private void Update(IEnumerable<Workflow> workflows, bool replace)
        {
            if (workflows == null) throw new ArgumentNullException(nameof(workflows));
            lock (_writeLock)
            {
                var next = CopyWorkflows();
                foreach (var workflow in workflows)
                {
                    var entry = WorkflowEntry.Create(workflow, _options);
                    if (!replace && next.ContainsKey(entry.Name))
                    {
                        throw new WorkflowValidationException(entry.Name,
                            new[] { "A workflow of this name already exists. Use AddOrUpdateWorkflow to replace it." });
                    }

                    next[entry.Name] = entry;
                }

                _workflows = next;
            }
        }

        // Plans of workflows that inject others may be outdated after any change.
        private Dictionary<string, WorkflowEntry> CopyWorkflows() =>
            _workflows.ToDictionary(p => p.Key, p => p.Value.Injected.Length == 0 ? p.Value : p.Value.WithoutPlans());

        private static WorkflowEntry GetEntry(Dictionary<string, WorkflowEntry> workflows, string workflowName) =>
            workflows.TryGetValue(workflowName, out var entry) ? entry : throw new ArgumentException($"Workflow `{workflowName}` does not exist.");

        private WorkflowPlan GetPlan(string workflowName, RuleInput[] inputs, out object?[] values)
        {
            var workflows = _workflows;
            var entry = GetEntry(workflows, workflowName);
            Bind(inputs, out values, out var types);
            return entry.GetPlan(workflows, _options, inputs, types);
        }

        private ExpressionScope GetAdHocScope(RuleInput[] inputs, out object?[] values)
        {
            Bind(inputs, out values, out var types);
            var last = _lastAdHocScope;
            if (last != null && last.Item1.Matches(inputs, types)) return last.Item2;

            var shape = new InputShape(inputs.Select(i => i.Name).ToArray(), types);
            if (_adHocScopes.TryGetValue(shape, out var scope))
            {
                _lastAdHocScope = Tuple.Create(shape, scope);
                return scope;
            }

            CheckNames(inputs);
            var slots = inputs.Select((input, i) => new Slot(input.Name, types[i], i)).ToArray();
            scope = new ExpressionScope(_options, _options.Languages[RuleExpressionType.LambdaExpression], TypeSet.Create(_options, types), slots);
            if (_adHocScopes.Count >= _options.MaxCachedExpressions) _adHocScopes.Clear();
            _adHocScopes[shape] = scope;
            _lastAdHocScope = Tuple.Create(shape, scope);
            return scope;
        }

        private void Bind(RuleInput[] inputs, out object?[] values, out Type[] types)
        {
            values = new object?[inputs.Length];
            types = new Type[inputs.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                var value = inputs[i].Value;
                var declaredType = inputs[i].DeclaredType;
                if (value != null)
                {
                    foreach (var adapter in _options.InputAdapters)
                    {
                        if (!adapter.TryAdapt(value, out var adapted)) continue;
                        value = adapted;
                        declaredType = null;
                        break;
                    }
                }

                values[i] = value;
                types[i] = declaredType ?? value?.GetType() ?? typeof(object);
            }
        }

        internal static void CheckNames(RuleInput[] inputs)
        {
            if (inputs.Any(i => i.Name == null)) throw new ArgumentException("An input needs a name.");
            var repeated = inputs.GroupBy(i => i.Name).FirstOrDefault(g => g.Count() > 1);
            if (repeated != null) throw new ArgumentException($"Input `{repeated.Key}` is given more than once.");
        }
    }
}
