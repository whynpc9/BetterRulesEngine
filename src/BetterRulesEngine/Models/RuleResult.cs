using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BetterRulesEngine
{
    public enum RuleStatus
    {
        Passed,

        /// <summary>Evaluated normally, and the condition was not met.</summary>
        Failed,

        /// <summary>The rule's <see cref="Rule.Guard"/> says it does not apply.</summary>
        Skipped,

        /// <summary>Could not be compiled or evaluated; see <see cref="RuleResult.Exception"/>.</summary>
        Faulted,
    }

    /// <summary>The outcome of one rule.</summary>
    public sealed class RuleResult
    {
        private readonly RuleProgram _program;
        private readonly RuleResult[] _children;
        private Details? _details;

        internal RuleResult(RuleProgram program, RuleStatus status, object?[] frame, Exception? exception, RuleResult[]? children)
        {
            _program = program;
            Frame = frame;
            Status = status;
            _children = children ?? Array.Empty<RuleResult>();
            if (exception != null) _details = new Details { Exception = exception };
        }

        internal RuleNode Node => _program.Node;
        internal object?[] Frame { get; }
        internal ExpressionScope Scope => _program.Scope;
        internal object? EvaluateActionExpression(bool isSuccess, string expression) =>
            _program.EvaluateActionExpression(isSuccess, expression, Frame);

        public Rule Rule => Node.Rule;
        public string RuleName => Node.Rule.RuleName;
        public RuleStatus Status { get; }
        public bool IsSuccess => Status == RuleStatus.Passed;

        /// <summary>Why the rule is <see cref="RuleStatus.Faulted"/>, else null. An unmet condition is not an exception.</summary>
        public Exception? Exception => _details?.Exception;

        /// <summary>The rule's ErrorMessage with its $(...) placeholders filled in, or null if the rule passed or was skipped.</summary>
        public string? ErrorMessage => IsSuccess || Status == RuleStatus.Skipped || Rule.ErrorMessage == null
            ? null
            : GetDetails().ErrorMessage ??= ErrorMessageFormatter.Format(Rule.ErrorMessage, Inputs, Scope.AllowReflection);

        /// <summary>Results of the child rules that were evaluated; empty for a rule without children.</summary>
        public IReadOnlyList<RuleResult> Children => _children;

        /// <summary>The rule's <see cref="Rule.Message"/> with its placeholders filled in, if the rule passed.</summary>
        public string? Message { get; internal set; }

        /// <summary>
        /// The value of the rule's <see cref="Rule.Output"/> if it passed, or what its action returned. Actions only
        /// run in <see cref="RuleEngine.ExecuteAsync(string, RuleInput[])"/>.
        /// </summary>
        public object? Output { get; internal set; }

        /// <summary>Why <see cref="Message"/> or <see cref="Output"/> could not be produced, or the action failed.</summary>
        public Exception? OutputException
        {
            get => _details?.OutputException;
            internal set => GetDetails().OutputException = value;
        }

        /// <summary>
        /// The inputs, global params and local params the rule could see. Local params that were not computed, because
        /// the rule was skipped or failed before, are null.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Inputs
        {
            get
            {
                var details = GetDetails();
                if (details.Inputs != null) return details.Inputs;
                var inputs = new Dictionary<string, object?>();
                foreach (var slot in Scope.Slots) inputs[slot.Name] = Frame[slot.Index];
                return details.Inputs = inputs;
            }
        }

        /// <summary>
        /// Evaluates another expression over the inputs, global params and local params the rule could see. It is compiled
        /// only once, however often the rule is evaluated.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The rule was skipped or faulted, so its params may not have been computed.
        /// </exception>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="RuleException">The expression failed. The inner exception is the original one.</exception>
        public T Evaluate<T>(string expression)
        {
            RequireParams();
            return Scope.Evaluate<T>(expression, Frame);
        }

        /// <summary>
        /// Fills in another template with {expression} and {expression:format} placeholders, over what the rule could
        /// see, as <see cref="Message"/> does.
        /// </summary>
        /// <inheritdoc cref="Evaluate{T}" path="/exception"/>
        public string Format(string template)
        {
            RequireParams();
            return Scope.Format(template, Frame);
        }

        /// <summary>Every error in this result and its descendants, from rules, messages, outputs and actions.</summary>
        public IEnumerable<RuleError> Errors
        {
            get
            {
                if (Exception != null) yield return new RuleError(this, Exception, false);
                if (OutputException != null) yield return new RuleError(this, OutputException, true);
                foreach (var error in _children.SelectMany(c => c.Errors)) yield return error;
            }
        }

        /// <summary>Whether there are <see cref="Errors"/>.</summary>
        internal bool HasErrors
        {
            get
            {
                if (_details != null && (_details.Exception != null || _details.OutputException != null)) return true;
                foreach (var child in _children)
                {
                    if (child.HasErrors) return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Whether the rule might have passed but for a fault, in itself or in a child. A group that fails whatever its
        /// faulted children would have given is decided. Children that were not evaluated are not taken into account.
        /// </summary>
        internal bool IsUndecided
        {
            get
            {
                if (Status != RuleStatus.Failed) return Status == RuleStatus.Faulted;
                // Looks at each child once, as doing so twice would double the work with each level.
                var undecided = false;
                foreach (var child in _children)
                {
                    if (child.IsSuccess) continue;
                    if (child.IsUndecided) undecided = true;
                    else if (Node.Operator == RuleOperator.And) return false;
                }

                return undecided;
            }
        }

        private void RequireParams()
        {
            if (Status == RuleStatus.Passed || Status == RuleStatus.Failed) return;
            throw new InvalidOperationException($"Rule `{RuleName}` is {Status}, so its params may not have been computed. " +
                "Only a passed or failed result can evaluate expressions.");
        }

        // Another thread may read a result while an action of its rule still runs, so there must only ever be one instance.
        private Details GetDetails() => _details ?? Interlocked.CompareExchange(ref _details, new Details(), null) ?? _details;

        /// <summary>What most results do not have, or are never asked for. Kept apart, as an execution creates many results.</summary>
        private sealed class Details
        {
            public Exception? Exception;
            public Exception? OutputException;
            public IReadOnlyDictionary<string, object?>? Inputs;
            public string? ErrorMessage;
        }
    }

    public sealed class RuleError
    {
        internal RuleError(RuleResult result, Exception exception, bool isOutputError)
        {
            Result = result;
            Exception = exception;
            IsOutputError = isOutputError;
        }

        public RuleResult Result { get; }
        public Exception Exception { get; }

        /// <summary>True if the rule itself was evaluated, but its message, output or action failed.</summary>
        public bool IsOutputError { get; }
        public override string ToString() => $"{Result.RuleName}: {Exception.Message}";
    }

    /// <summary>
    /// The results of a workflow's rules, in definition order. If its <see cref="HitPolicy"/> made it stop early, the
    /// rules after that are not included.
    /// </summary>
    public sealed class WorkflowResult : IReadOnlyList<RuleResult>
    {
        private readonly RuleResult[] _results;

        internal WorkflowResult(string workflowName, RuleResult[] results)
        {
            WorkflowName = workflowName;
            _results = results;
        }

        public string WorkflowName { get; }
        public int Count => _results.Length;
        public RuleResult this[int index] => _results[index];

        /// <summary>Finds a top-level rule's result by name.</summary>
        public RuleResult this[string ruleName] => Array.Find(_results, r => r.RuleName == ruleName) ??
            throw new KeyNotFoundException($"Workflow `{WorkflowName}` has no result for rule `{ruleName}`.");

        public bool AnyPassed => FirstPassed != null;
        public bool AllPassed => Array.TrueForAll(_results, r => r.IsSuccess);
        public RuleResult? FirstPassed => Array.Find(_results, r => r.IsSuccess);
        public IEnumerable<RuleResult> Passed => _results.Where(r => r.IsSuccess);

        /// <summary>Rules whose condition was not met. Skipped and faulted rules are not included.</summary>
        public IEnumerable<RuleResult> Failed => _results.Where(r => r.Status == RuleStatus.Failed);

        /// <summary>Every error at any depth: rules, messages, outputs and actions.</summary>
        public IEnumerable<RuleError> Errors => _results.SelectMany(r => r.Errors);

        /// <summary>Throws an <see cref="AggregateException"/> if there are <see cref="Errors"/>.</summary>
        public WorkflowResult ThrowIfErrors()
        {
            var hasErrors = false;
            var results = _results;
            for (var i = 0; i < results.Length; i++)
            {
                if (results[i].HasErrors)
                {
                    hasErrors = true;
                    break;
                }
            }

            if (!hasErrors) return this;
            var errors = Errors.ToList();
            throw new AggregateException(
                $"Workflow `{WorkflowName}`: {string.Join("; ", errors)}", errors.Select(e => e.Exception));
        }

        public IEnumerator<RuleResult> GetEnumerator() => ((IEnumerable<RuleResult>)_results).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
