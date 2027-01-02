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
        private const int FastAdHocCacheLimit = 8;

        private readonly RuleEngineOptions _options;
        private readonly IInputAdapter[] _adapters;
        private readonly bool _hasCustomAdapters;
        private readonly object _writeLock = new object();
        private readonly ConcurrentDictionary<InputShape, ExpressionScope> _adHocScopes =
            new ConcurrentDictionary<InputShape, ExpressionScope>();
        private AdHocEntry[] _fastAdHocScopes = Array.Empty<AdHocEntry>();
        private int _adHocScopeCount;

        // Replaced as a whole on every change, so executions always see a consistent set of workflows.
        private volatile Dictionary<string, WorkflowEntry> _workflows = new Dictionary<string, WorkflowEntry>();

        public RuleEngine(RuleEngineOptions? options = null)
        {
            _options = (options ?? new RuleEngineOptions()).Clone();
            _options.InputAdapters.Add(ExpandoAdapter.Instance);
            _adapters = _options.InputAdapters.ToArray();
            _hasCustomAdapters = _adapters.Length > 1;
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

        /// <summary>Adds workflows, replacing those of the same name. Executions in progress are not affected: they keep the
        /// definitions they started with, also for rules chained with EvaluateRule.</summary>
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
            var plan = GetPlanAndFrame(_workflows, workflowName, inputs, out var frame);
            return new WorkflowResult(workflowName, plan.EvaluateFrame(frame, cancellationToken));
        }

        /// <summary>
        /// Evaluates a workflow made from a <see cref="Workflow.DecisionTable"/> and returns the matching rows. With
        /// <see cref="HitPolicy.First"/> evaluation stops at the first row that matches, or that cannot be evaluated.
        /// </summary>
        /// <exception cref="ArgumentException">The workflow does not exist, has no decision table, or an input name is repeated.</exception>
        /// <exception cref="AggregateException">An evaluated row could not be compiled or evaluated, or its outputs failed.</exception>
        /// <exception cref="RuleException">With <see cref="RuleEngineOptions.ThrowOnError"/>, a row's condition failed.</exception>
        /// <exception cref="DecisionConflictException">With <see cref="HitPolicy.Unique"/>, several rows match.</exception>
        public DecisionResult EvaluateTable(string workflowName, params RuleInput[] inputs) =>
            EvaluateTable(workflowName, inputs, CancellationToken.None);

        /// <inheritdoc cref="EvaluateTable(string, RuleInput[])"/>
        /// <param name="workflowName">The workflow to run.</param>
        /// <param name="inputs">The values the table can use.</param>
        /// <param name="cancellationToken">Checked before every row.</param>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        public DecisionResult EvaluateTable(string workflowName, RuleInput[] inputs, CancellationToken cancellationToken)
        {
            var plan = GetPlanAndFrame(_workflows, workflowName, inputs, out var frame);
            var table = GetTable(plan, workflowName);
            var evaluated = plan.EvaluateFrame(frame, cancellationToken);
            var results = new WorkflowResult(workflowName, evaluated);
            DecisionHit[] hits;
            if (table.HitPolicy == HitPolicy.First)
            {
                if (evaluated.Length > 0)
                {
                    var last = evaluated[evaluated.Length - 1];
                    if (last.HasErrors) results.ThrowIfErrors();
                    hits = last.IsSuccess
                        ? new[] { new DecisionHit(last, last.Node.Row!.Number, table) }
                        : Array.Empty<DecisionHit>();
                }
                else
                {
                    hits = Array.Empty<DecisionHit>();
                }
            }
            else
            {
                var count = 0;
                for (var i = 0; i < evaluated.Length; i++)
                {
                    var r = evaluated[i];
                    if (r.HasErrors) results.ThrowIfErrors();
                    if (r.IsSuccess) count++;
                }

                if (count == 0)
                {
                    hits = Array.Empty<DecisionHit>();
                }
                else
                {
                    hits = new DecisionHit[count];
                    var pos = 0;
                    for (var i = 0; i < evaluated.Length; i++)
                    {
                        var r = evaluated[i];
                        if (r.IsSuccess) hits[pos++] = new DecisionHit(r, r.Node.Row!.Number, table);
                    }
                }
            }

            if (hits.Length > 1 && table.HitPolicy == HitPolicy.Unique) throw new DecisionConflictException(workflowName, hits);
            return new DecisionResult(results, hits);
        }

        /// <summary>
        /// Says for each cell of a decision table whether it matches, e.g. to show in an editor why a row was not chosen. It
        /// evaluates the conditions separately from <see cref="EvaluateTable(string, RuleInput[])"/>, in the same order and
        /// up to the same row, and is slower. A cell that fails does not make it throw. Outputs are not evaluated.
        /// </summary>
        /// <exception cref="ArgumentException">The workflow does not exist, has no decision table, or an input name is repeated.</exception>
        /// <exception cref="RuleException">A global param failed.</exception>
        public TableExplanation ExplainTable(string workflowName, params RuleInput[] inputs)
        {
            var plan = GetPlanAndFrame(_workflows, workflowName, inputs, out var frame);
            GetTable(plan, workflowName);
            return plan.ExplainTable(frame);
        }

        /// <summary>
        /// Looks for mistakes in how the rows of a decision table fit together: rows that are never reached, rows that
        /// overlap, and values for which no row matches. Input values are not needed, just as for <see cref="Validate"/>,
        /// which finds invalid cells.
        /// </summary>
        /// <exception cref="ArgumentException">The workflow does not exist, has no decision table, or an input name is repeated.</exception>
        public TableAnalysis AnalyzeTable(string workflowName, params RuleInput[] inputs) => AnalyzeTable(workflowName, null, inputs);

        /// <inheritdoc cref="AnalyzeTable(string, RuleInput[])"/>
        /// <param name="workflowName">The workflow with the table.</param>
        /// <param name="domains">
        /// The values that inputs can have, so that others are not reported as gaps. The key is the input as the table has it,
        /// and the value a condition as in a cell: <c>["order.Total"] = "&gt;= 0"</c>, <c>["order.Country"] = "\"DE\", \"FR\""</c>.
        /// </param>
        /// <param name="inputs">The inputs; see <see cref="RuleInput.OfType"/>.</param>
        /// <exception cref="ArgumentException">Also if a domain is not for an input of the table, or cannot be analyzed.</exception>
        /// <remarks>
        /// Inputs are taken to be independent of each other. If they are not, such as <c>order.Total</c> and
        /// <c>order.Total * 2</c>, a finding may be about values that do not occur together.
        /// </remarks>
        public TableAnalysis AnalyzeTable(string workflowName, IReadOnlyDictionary<string, string>? domains, params RuleInput[] inputs)
        {
            var plan = GetPlan(workflowName, inputs, out _);
            GetTable(plan, workflowName);
            return plan.AnalyzeTable(domains);
        }

        private static TableNode GetTable(WorkflowPlan plan, string workflowName) =>
            plan.Table ?? throw new ArgumentException($"Workflow `{workflowName}` has no DecisionTable.");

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
            var workflows = _workflows;
            var plan = GetPlanAndFrame(workflows, workflowName, inputs, out var frame);
            var results = plan.EvaluateFrame(frame, cancellationToken);
            var result = new WorkflowResult(workflowName, results);
            return plan.HasActions ? RunActions(workflows, result, results, cancellationToken) : new ValueTask<WorkflowResult>(result);
        }

        private ValueTask<WorkflowResult> RunActions(Dictionary<string, WorkflowEntry> workflows, WorkflowResult result,
            RuleResult[] rules, CancellationToken cancellationToken)
        {
            var workflowName = result.WorkflowName;
            for (var i = 0; i < rules.Length; i++)
            {
                var rule = rules[i];
                if (!rule.Node.HasActions) continue;
                var task = rule.Node.HasChildActions
                    ? RunRuleActions(workflows, workflowName, rule, cancellationToken)
                    : RunOwnAction(workflows, workflowName, rule, 0, cancellationToken);
                if (!task.IsCompletedSuccessfully) return ContinueRunActionsAsync(workflows, task, result, rules, i + 1, cancellationToken);
            }

            return new ValueTask<WorkflowResult>(result);
        }

        private async ValueTask<WorkflowResult> ContinueRunActionsAsync(Dictionary<string, WorkflowEntry> workflows, ValueTask pending,
            WorkflowResult result, RuleResult[] rules, int nextIndex, CancellationToken cancellationToken)
        {
            await pending.ConfigureAwait(false);
            var workflowName = result.WorkflowName;
            for (var i = nextIndex; i < rules.Length; i++)
            {
                var rule = rules[i];
                if (rule.Node.HasActions) await RunRuleActions(workflows, workflowName, rule, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        /// <summary>Evaluates a single top-level rule and runs its own action (not those of its children).</summary>
        /// <exception cref="ArgumentException">The workflow or an enabled rule of that name does not exist.</exception>
        public ValueTask<RuleResult> ExecuteRuleAsync(string workflowName, string ruleName, params RuleInput[] inputs) =>
            ExecuteRuleAsync(_workflows, workflowName, ruleName, inputs, 0, CancellationToken.None);

        /// <inheritdoc cref="ExecuteRuleAsync(string, string, RuleInput[])"/>
        public ValueTask<RuleResult> ExecuteRuleAsync(string workflowName, string ruleName, RuleInput[] inputs, CancellationToken cancellationToken) =>
            ExecuteRuleAsync(_workflows, workflowName, ruleName, inputs, 0, cancellationToken);

        // Takes the workflows, so that a chained rule comes from the same definitions as the rule before it.
        internal ValueTask<RuleResult> ExecuteRuleAsync(Dictionary<string, WorkflowEntry> workflows, string workflowName, string ruleName,
            RuleInput[] inputs, int depth, CancellationToken cancellationToken)
        {
            RuleResult result;
            try
            {
                var plan = GetPlanAndFrame(workflows, workflowName, inputs, out var frame);
                result = plan.EvaluateRuleFrame(ruleName, frame, cancellationToken) ??
                    throw new ArgumentException($"Workflow `{workflowName}` does not contain an enabled rule named `{ruleName}`.");
            }
            catch (Exception ex)
            {
                return FaultedResultAsync(ex);
            }

            var task = RunOwnAction(workflows, workflowName, result, depth, cancellationToken);
            return task.IsCompletedSuccessfully
                ? new ValueTask<RuleResult>(result)
                : ContinueExecuteRuleAsync(task, result);
        }

        private static async ValueTask<RuleResult> FaultedResultAsync(Exception ex)
        {
            await default(ValueTask);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            return null!;
        }

        private static async ValueTask FaultedAsync(Exception ex)
        {
            await default(ValueTask);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
        }

        private static async ValueTask<RuleResult> ContinueExecuteRuleAsync(ValueTask pending, RuleResult result)
        {
            await pending.ConfigureAwait(false);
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

        /// <summary>
        /// Compiles a single expression to a delegate, for code that evaluates it many times:
        /// <c>orders.Where(engine.Compile&lt;Order, bool&gt;("order.Quantity > 18", "order"))</c>. It is thread-safe; keep it.
        /// <para>
        /// The expression sees <typeparamref name="T"/> and not the runtime type of each value, as with
        /// <see cref="RuleInput.Of{T}"/>. Input adapters are not applied, as they choose the type by the value.
        /// </para>
        /// </summary>
        /// <param name="expression">The expression.</param>
        /// <param name="inputName">What the expression calls its input.</param>
        /// <returns>A delegate that throws a <see cref="RuleException"/> if the expression fails, as <see cref="EvaluateExpression{T}"/> does.</returns>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="ArgumentException"><typeparamref name="T"/> is object or ExpandoObject, which have no members to compile against.</exception>
        public Func<T, TResult> Compile<T, TResult>(string expression, string inputName)
        {
            var scope = GetAdHocScope(new[] { TypedInput<T>(inputName) }, out _);
            var compiled = scope.CompileTyped<Func<T, TResult>, TResult>(expression, f => frame => f((T)frame[0]!));
            return value =>
            {
                try
                {
                    return compiled(value);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    throw RuleException.ForExpression(expression, ex, scope.Explain<TResult>(expression, new object?[] { value }, ex));
                }
            };
        }

        /// <inheritdoc cref="Compile{T, TResult}(string, string)"/>
        /// <param name="expression">The expression.</param>
        /// <param name="inputName1">What the expression calls its first input.</param>
        /// <param name="inputName2">What the expression calls its second input.</param>
        /// <exception cref="ArgumentException">
        /// The names are the same, or an input is an object or ExpandoObject, which have no members to compile against.
        /// </exception>
        public Func<T1, T2, TResult> Compile<T1, T2, TResult>(string expression, string inputName1, string inputName2)
        {
            var scope = GetAdHocScope(new[] { TypedInput<T1>(inputName1), TypedInput<T2>(inputName2) }, out _);
            var compiled = scope.CompileTyped<Func<T1, T2, TResult>, TResult>(expression, f => frame => f((T1)frame[0]!, (T2)frame[1]!));
            return (value1, value2) =>
            {
                try
                {
                    return compiled(value1, value2);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    throw RuleException.ForExpression(expression, ex, scope.Explain<TResult>(expression, new object?[] { value1, value2 }, ex));
                }
            };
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

        private ValueTask RunRuleActions(Dictionary<string, WorkflowEntry> workflows, string workflowName, RuleResult result,
            CancellationToken cancellationToken)
        {
            if (result.Node.HasChildActions)
            {
                var children = result.Children;
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (!child.Node.HasActions) continue;
                    var task = RunRuleActions(workflows, workflowName, child, cancellationToken);
                    if (!task.IsCompletedSuccessfully) return ContinueRunRuleActionsAsync(workflows, task, workflowName, result, i + 1, cancellationToken);
                }
            }

            return RunOwnAction(workflows, workflowName, result, 0, cancellationToken);
        }

        private async ValueTask ContinueRunRuleActionsAsync(Dictionary<string, WorkflowEntry> workflows, ValueTask pending,
            string workflowName, RuleResult result, int nextChild, CancellationToken cancellationToken)
        {
            await pending.ConfigureAwait(false);
            var children = result.Children;
            for (var i = nextChild; i < children.Count; i++)
            {
                var child = children[i];
                if (child.Node.HasActions) await RunRuleActions(workflows, workflowName, child, cancellationToken).ConfigureAwait(false);
            }

            await RunOwnAction(workflows, workflowName, result, 0, cancellationToken).ConfigureAwait(false);
        }

        private ValueTask RunOwnAction(Dictionary<string, WorkflowEntry> workflows, string workflowName, RuleResult result, int depth,
            CancellationToken cancellationToken)
        {
            var isSuccess = result.IsSuccess;
            var action = isSuccess ? result.Node.OnSuccess : result.Node.OnFailure;
            if (action == null) return default;
            if (cancellationToken.IsCancellationRequested) return ThrowCanceled(cancellationToken);
            var observers = _options.Observers;
            var started = Observers.GetTimestamp(observers);
            Exception? error = null;

            // Fast synchronous path for the built-in OutputExpressionAction: avoids ActionContext allocation and dictionary lookups.
            if (action.OutputExpression != null)
            {
                try
                {
                    result.Output = result.EvaluateActionExpression(isSuccess, action.OutputExpression);
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    return FaultedAsync(ex);
                }
                catch (Exception ex)
                {
                    result.OutputException = error = ErrorCause.Of(ex).ToException(
                        $"Error while executing action `{action.Arguments.ActionName}` of rule `{result.RuleName}`", result.RuleName);
                }
            }
            else if (action.EvaluateRule != null)
            {
                try
                {
                    var task = RunEvaluateRuleFast(workflows, result, isSuccess, action.EvaluateRule, depth, cancellationToken);
                    if (!task.IsCompletedSuccessfully)
                    {
                        return CompleteActionAsync(task, workflowName, result, action, started, cancellationToken);
                    }

                    result.Output = task.Result;
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    return FaultedAsync(ex);
                }
                catch (Exception ex)
                {
                    result.OutputException = error = ErrorCause.Of(ex).ToException(
                        $"Error while executing action `{action.Arguments.ActionName}` of rule `{result.RuleName}`", result.RuleName);
                }
            }
            else
            {
                try
                {
                    var context = new ActionContext(this, workflows, result, action.Arguments, depth, cancellationToken);
                    var task = action.Action.ExecuteAsync(context);
                    if (!task.IsCompletedSuccessfully)
                    {
                        return CompleteActionAsync(task, workflowName, result, action, started, cancellationToken);
                    }

                    result.Output = task.Result;
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    return FaultedAsync(ex);
                }
                catch (Exception ex)
                {
                    result.OutputException = error = ErrorCause.Of(ex).ToException(
                        $"Error while executing action `{action.Arguments.ActionName}` of rule `{result.RuleName}`", result.RuleName);
                }
            }

            if (observers.Length > 0)
            {
                try
                {
                    Observers.ActionExecuted(observers, workflowName, result, error, started);
                }
                catch (Exception ex)
                {
                    return FaultedAsync(ex);
                }
            }

            return default;
        }

        private ValueTask<object?> RunEvaluateRuleFast(Dictionary<string, WorkflowEntry> workflows, RuleResult result, bool isSuccess,
            EvaluateRuleConfig config, int depth, CancellationToken cancellationToken)
        {
            if (depth >= EvaluateRuleAction.MaxDepth)
            {
                throw new InvalidOperationException($"EvaluateRule is nested more than {EvaluateRuleAction.MaxDepth} levels deep. Do these rules trigger each other?");
            }

            var slots = result.Scope.Slots;
            var frame = result.Frame;
            var filter = config.InputFilter;
            var additional = config.AdditionalInputs;
            var additionalCount = additional?.Length ?? 0;

            RuleInput[] inputs;
            if (filter == null)
            {
                var total = slots.Count + additionalCount;
                inputs = total == 0 ? Array.Empty<RuleInput>() : new RuleInput[total];
                for (var i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    inputs[i] = new RuleInput(s.Name, frame[s.Index]);
                }

                if (additional != null)
                {
                    for (var i = 0; i < additional.Length; i++)
                    {
                        var p = additional[i];
                        inputs[slots.Count + i] = new RuleInput(p.Name, result.EvaluateAdditionalInput(isSuccess, additional, i));
                    }
                }
            }
            else
            {
                var matched = 0;
                if (filter.Count > 0)
                {
                    for (var i = 0; i < slots.Count; i++)
                    {
                        if (filter.Contains(slots[i].Name)) matched++;
                    }
                }

                var total = matched + additionalCount;
                inputs = total == 0 ? Array.Empty<RuleInput>() : new RuleInput[total];
                var pos = 0;
                if (matched > 0)
                {
                    for (var i = 0; i < slots.Count; i++)
                    {
                        var s = slots[i];
                        if (filter.Contains(s.Name)) inputs[pos++] = new RuleInput(s.Name, frame[s.Index]);
                    }
                }

                if (additional != null)
                {
                    for (var i = 0; i < additional.Length; i++)
                    {
                        var p = additional[i];
                        inputs[pos++] = new RuleInput(p.Name, result.EvaluateAdditionalInput(isSuccess, additional, i));
                    }
                }
            }

            var chainedTask = ExecuteRuleAsync(workflows, config.WorkflowName, config.RuleName, inputs, depth + 1, cancellationToken);
            if (!chainedTask.IsCompletedSuccessfully)
            {
                return CompleteEvaluateRuleAsync(chainedTask);
            }

            var chained = chainedTask.Result;
            var chainedError = chained.Exception ?? chained.OutputException;
            if (chainedError != null) throw new InvalidOperationException($"Chained rule `{chained.RuleName}` failed: {chainedError.Message}", chainedError);
            return new ValueTask<object?>(chained.Output);
        }

        private static async ValueTask<object?> CompleteEvaluateRuleAsync(ValueTask<RuleResult> chainedTask)
        {
            var chained = await chainedTask.ConfigureAwait(false);
            var error = chained.Exception ?? chained.OutputException;
            if (error != null) throw new InvalidOperationException($"Chained rule `{chained.RuleName}` failed: {error.Message}", error);
            return chained.Output;
        }

        private static ValueTask ThrowCanceled(CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return default;
            }
            catch (OperationCanceledException ex)
            {
                return FaultedAsync(ex);
            }
        }

        private async ValueTask CompleteActionAsync(ValueTask<object?> task, string workflowName, RuleResult result,
            ActionNode action, long started, CancellationToken cancellationToken)
        {
            Exception? error = null;
            try
            {
                result.Output = await task.ConfigureAwait(false);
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

        private WorkflowPlan GetPlanAndFrame(Dictionary<string, WorkflowEntry> workflows, string workflowName, RuleInput[] inputs,
            out object?[] frame)
        {
            var entry = GetEntry(workflows, workflowName);
            var fast = entry.FastPlans;
            if (fast.Length == 1)
            {
                var single = fast[0];
                if (single.InputCount == inputs.Length)
                {
                    var candidate = single.FrameSize == 0 ? Array.Empty<object?>() : new object?[single.FrameSize];
                    var expectedNames = single.InputNames;
                    var expectedTypes = single.InputTypes;
                    for (var i = 0; i < inputs.Length; i++)
                    {
                        ref readonly var input = ref inputs[i];
                        var type = AdaptAndGetType(in input, out var value);
                        candidate[i] = value;
                        if (type != expectedTypes[i] || !NameEquals(input.Name, expectedNames[i]))
                        {
                            return GetPlanSlow(workflows, entry, inputs, single, candidate, i, type, out frame);
                        }
                    }

                    frame = candidate;
                    return single;
                }
            }
            else if (fast.Length > 1)
            {
                return GetPlanMulti(workflows, entry, fast, inputs, out frame);
            }

            Bind(inputs, out var values, out var types);
            var plan = entry.GetPlan(workflows, _options, inputs, types, skipFastCheck: true);
            frame = plan.FrameSize == values.Length ? values : plan.CreateFrame(values);
            return plan;
        }

        private WorkflowPlan GetPlanMulti(Dictionary<string, WorkflowEntry> workflows, WorkflowEntry entry, WorkflowPlan[] fast,
            RuleInput[] inputs, out object?[] frame)
        {
            var len = inputs.Length;
            if (len <= 4)
            {
                object? v0 = null, v1 = null, v2 = null, v3 = null;
                Type? t0 = null, t1 = null, t2 = null, t3 = null;
                if (len > 0) t0 = AdaptAndGetType(in inputs[0], out v0);
                if (len > 1) t1 = AdaptAndGetType(in inputs[1], out v1);
                if (len > 2) t2 = AdaptAndGetType(in inputs[2], out v2);
                if (len > 3) t3 = AdaptAndGetType(in inputs[3], out v3);

                for (var p = 0; p < fast.Length; p++)
                {
                    var plan = fast[p];
                    if (plan.InputCount != len) continue;
                    var names = plan.InputNames;
                    var types = plan.InputTypes;
                    if (len > 0 && (t0 != types[0] || !NameEquals(inputs[0].Name, names[0]))) continue;
                    if (len > 1 && (t1 != types[1] || !NameEquals(inputs[1].Name, names[1]))) continue;
                    if (len > 2 && (t2 != types[2] || !NameEquals(inputs[2].Name, names[2]))) continue;
                    if (len > 3 && (t3 != types[3] || !NameEquals(inputs[3].Name, names[3]))) continue;

                    frame = plan.FrameSize == 0 ? Array.Empty<object?>() : new object?[plan.FrameSize];
                    if (len > 0) frame[0] = v0;
                    if (len > 1) frame[1] = v1;
                    if (len > 2) frame[2] = v2;
                    if (len > 3) frame[3] = v3;
                    return plan;
                }

                var slowTypes = len == 0 ? Array.Empty<Type>() : new Type[len];
                if (len > 0) slowTypes[0] = t0!;
                if (len > 1) slowTypes[1] = t1!;
                if (len > 2) slowTypes[2] = t2!;
                if (len > 3) slowTypes[3] = t3!;
                var resolved = entry.GetPlan(workflows, _options, inputs, slowTypes, skipFastCheck: true);
                frame = resolved.FrameSize == 0 ? Array.Empty<object?>() : new object?[resolved.FrameSize];
                if (len > 0) frame[0] = v0;
                if (len > 1) frame[1] = v1;
                if (len > 2) frame[2] = v2;
                if (len > 3) frame[3] = v3;
                return resolved;
            }

            Bind(inputs, out var values, out var boundTypes);
            for (var p = 0; p < fast.Length; p++)
            {
                if (fast[p].Matches(inputs, boundTypes))
                {
                    var matched = fast[p];
                    frame = matched.FrameSize == values.Length ? values : matched.CreateFrame(values);
                    return matched;
                }
            }

            var fallback = entry.GetPlan(workflows, _options, inputs, boundTypes, skipFastCheck: true);
            frame = fallback.FrameSize == values.Length ? values : fallback.CreateFrame(values);
            return fallback;
        }

        private WorkflowPlan GetPlanSlow(Dictionary<string, WorkflowEntry> workflows, WorkflowEntry entry, RuleInput[] inputs,
            WorkflowPlan previous, object?[] partialValues, int mismatchIndex, Type mismatchType, out object?[] frame)
        {
            var types = new Type[inputs.Length];
            var prevTypes = previous.InputTypes;
            for (var i = 0; i < mismatchIndex; i++) types[i] = prevTypes[i];
            types[mismatchIndex] = mismatchType;
            for (var i = mismatchIndex + 1; i < inputs.Length; i++)
            {
                ref readonly var input = ref inputs[i];
                types[i] = AdaptAndGetType(in input, out var value);
                partialValues[i] = value;
            }

            var plan = entry.GetPlan(workflows, _options, inputs, types, skipFastCheck: true);
            if (partialValues.Length == plan.FrameSize)
            {
                frame = partialValues;
            }
            else
            {
                frame = plan.FrameSize == 0 ? Array.Empty<object?>() : new object?[plan.FrameSize];
                if (inputs.Length > 0) Array.Copy(partialValues, frame, inputs.Length);
            }

            return plan;
        }

        private static RuleInput TypedInput<T>(string name)
        {
            if (typeof(T) == typeof(object) || typeof(T) == typeof(System.Dynamic.ExpandoObject))
            {
                throw new ArgumentException($"Input `{name}` cannot be compiled for {typeof(T).Name}, as its members are only known " +
                                            $"at execution. Use a class, or {nameof(EvaluateExpression)}.");
            }

            return RuleInput.OfType(name, typeof(T));
        }

        private ExpressionScope GetAdHocScope(RuleInput[] inputs, out object?[] values)
        {
            var fast = Volatile.Read(ref _fastAdHocScopes);
            if (fast.Length == 1)
            {
                var single = fast[0];
                var shape = single.Shape;
                if (shape.Length == inputs.Length)
                {
                    var candidate = inputs.Length == 0 ? Array.Empty<object?>() : new object?[inputs.Length];
                    var expectedNames = shape.Names;
                    var expectedTypes = shape.Types;
                    for (var i = 0; i < inputs.Length; i++)
                    {
                        ref readonly var input = ref inputs[i];
                        var type = AdaptAndGetType(in input, out var value);
                        candidate[i] = value;
                        if (type != expectedTypes[i] || !NameEquals(input.Name, expectedNames[i]))
                        {
                            return GetAdHocScopeSlow(inputs, shape, candidate, i, type, out values);
                        }
                    }

                    values = candidate;
                    return single.Scope;
                }
            }
            else if (fast.Length > 1)
            {
                return GetAdHocScopeMulti(fast, inputs, out values);
            }

            Bind(inputs, out values, out var types);
            return ResolveAdHocScope(inputs, types);
        }

        private ExpressionScope GetAdHocScopeMulti(AdHocEntry[] fast, RuleInput[] inputs, out object?[] values)
        {
            var len = inputs.Length;
            if (len <= 4)
            {
                object? v0 = null, v1 = null, v2 = null, v3 = null;
                Type? t0 = null, t1 = null, t2 = null, t3 = null;
                if (len > 0) t0 = AdaptAndGetType(in inputs[0], out v0);
                if (len > 1) t1 = AdaptAndGetType(in inputs[1], out v1);
                if (len > 2) t2 = AdaptAndGetType(in inputs[2], out v2);
                if (len > 3) t3 = AdaptAndGetType(in inputs[3], out v3);

                for (var p = 0; p < fast.Length; p++)
                {
                    var shape = fast[p].Shape;
                    if (shape.Length != len) continue;
                    var names = shape.Names;
                    var types = shape.Types;
                    if (len > 0 && (t0 != types[0] || !NameEquals(inputs[0].Name, names[0]))) continue;
                    if (len > 1 && (t1 != types[1] || !NameEquals(inputs[1].Name, names[1]))) continue;
                    if (len > 2 && (t2 != types[2] || !NameEquals(inputs[2].Name, names[2]))) continue;
                    if (len > 3 && (t3 != types[3] || !NameEquals(inputs[3].Name, names[3]))) continue;

                    values = len == 0 ? Array.Empty<object?>() : new object?[len];
                    if (len > 0) values[0] = v0;
                    if (len > 1) values[1] = v1;
                    if (len > 2) values[2] = v2;
                    if (len > 3) values[3] = v3;
                    return fast[p].Scope;
                }

                var slowTypes = len == 0 ? Array.Empty<Type>() : new Type[len];
                if (len > 0) slowTypes[0] = t0!;
                if (len > 1) slowTypes[1] = t1!;
                if (len > 2) slowTypes[2] = t2!;
                if (len > 3) slowTypes[3] = t3!;
                values = len == 0 ? Array.Empty<object?>() : new object?[len];
                if (len > 0) values[0] = v0;
                if (len > 1) values[1] = v1;
                if (len > 2) values[2] = v2;
                if (len > 3) values[3] = v3;
                return ResolveAdHocScope(inputs, slowTypes);
            }

            Bind(inputs, out values, out var boundTypes);
            for (var p = 0; p < fast.Length; p++)
            {
                if (fast[p].Shape.Matches(inputs, boundTypes)) return fast[p].Scope;
            }

            return ResolveAdHocScope(inputs, boundTypes);
        }

        private ExpressionScope GetAdHocScopeSlow(RuleInput[] inputs, InputShape previous, object?[] partialValues,
            int mismatchIndex, Type mismatchType, out object?[] values)
        {
            var types = new Type[inputs.Length];
            var prevTypes = previous.Types;
            for (var i = 0; i < mismatchIndex; i++) types[i] = prevTypes[i];
            types[mismatchIndex] = mismatchType;
            for (var i = mismatchIndex + 1; i < inputs.Length; i++)
            {
                ref readonly var input = ref inputs[i];
                types[i] = AdaptAndGetType(in input, out var value);
                partialValues[i] = value;
            }

            values = partialValues;
            return ResolveAdHocScope(inputs, types);
        }

        private ExpressionScope ResolveAdHocScope(RuleInput[] inputs, Type[] types)
        {
            var names = inputs.Length == 0 ? Array.Empty<string>() : new string[inputs.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                names[i] = inputs[i].Name ?? throw new ArgumentException("An input needs a name.");
            }

            var shape = new InputShape(names, types);
            if (!_adHocScopes.TryGetValue(shape, out var scope))
            {
                CheckNames(inputs);
                var slots = inputs.Length == 0 ? Array.Empty<Slot>() : new Slot[inputs.Length];
                for (var i = 0; i < inputs.Length; i++) slots[i] = new Slot(names[i], types[i], i);
                var created = new ExpressionScope(_options, _options.Languages[RuleExpressionType.LambdaExpression], TypeSet.Create(_options, types), slots);
                if (Volatile.Read(ref _adHocScopeCount) >= _options.MaxCachedExpressions)
                {
                    _adHocScopes.Clear();
                    Volatile.Write(ref _adHocScopeCount, 0);
                    Volatile.Write(ref _fastAdHocScopes, Array.Empty<AdHocEntry>());
                }

                scope = _adHocScopes.GetOrAdd(shape, created);
                if (ReferenceEquals(scope, created)) Interlocked.Increment(ref _adHocScopeCount);
            }

            TryCacheFastAdHoc(shape, scope);
            return scope;
        }

        private void TryCacheFastAdHoc(InputShape shape, ExpressionScope scope)
        {
            AdHocEntry? entry = null;
            while (true)
            {
                var current = Volatile.Read(ref _fastAdHocScopes);
                if (current.Length >= FastAdHocCacheLimit) return;
                for (var i = 0; i < current.Length; i++)
                {
                    if (ReferenceEquals(current[i].Scope, scope)) return;
                }

                entry ??= new AdHocEntry(shape, scope);
                var next = new AdHocEntry[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = entry;
                if (ReferenceEquals(Interlocked.CompareExchange(ref _fastAdHocScopes, next, current), current)) return;
            }
        }

        private static bool NameEquals(string? a, string b) =>
            ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.Ordinal);

        private Type AdaptAndGetType(in RuleInput input, out object? value)
        {
            value = input.Value;
            var declaredType = input.DeclaredType;
            if (value != null && (_hasCustomAdapters || value is System.Dynamic.ExpandoObject))
            {
                Adapt(ref value, ref declaredType);
            }

            return declaredType ?? (value != null ? value.GetType() : typeof(object));
        }

        private void Adapt(ref object? value, ref Type? declaredType)
        {
            if (!_hasCustomAdapters)
            {
                if (value is System.Dynamic.ExpandoObject && ExpandoAdapter.Instance.TryAdapt(value, out var adapted))
                {
                    value = adapted;
                    declaredType = null;
                }

                return;
            }

            var adapters = _adapters;
            for (var j = 0; j < adapters.Length; j++)
            {
                if (!adapters[j].TryAdapt(value!, out var adapted)) continue;
                value = adapted;
                declaredType = null;
                return;
            }
        }

        private void Bind(RuleInput[] inputs, out object?[] values, out Type[] types)
        {
            values = inputs.Length == 0 ? Array.Empty<object?>() : new object?[inputs.Length];
            types = inputs.Length == 0 ? Array.Empty<Type>() : new Type[inputs.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                ref readonly var input = ref inputs[i];
                types[i] = AdaptAndGetType(in input, out var value);
                values[i] = value;
            }
        }

        internal static void CheckNames(RuleInput[] inputs)
        {
            for (var i = 0; i < inputs.Length; i++)
            {
                if (inputs[i].Name == null) throw new ArgumentException("An input needs a name.");
            }

            if (inputs.Length <= 1) return;
            if (inputs.Length <= 8)
            {
                for (var i = 1; i < inputs.Length; i++)
                {
                    var name = inputs[i].Name;
                    for (var j = 0; j < i; j++)
                    {
                        if (string.Equals(inputs[j].Name, name, StringComparison.Ordinal))
                        {
                            throw new ArgumentException($"Input `{name}` is given more than once.");
                        }
                    }
                }

                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < inputs.Length; i++)
            {
                var name = inputs[i].Name;
                if (!seen.Add(name)) throw new ArgumentException($"Input `{name}` is given more than once.");
            }
        }

        private sealed class AdHocEntry
        {
            public AdHocEntry(InputShape shape, ExpressionScope scope)
            {
                Shape = shape;
                Scope = scope;
            }

            public InputShape Shape { get; }
            public ExpressionScope Scope { get; }
        }
    }
}
