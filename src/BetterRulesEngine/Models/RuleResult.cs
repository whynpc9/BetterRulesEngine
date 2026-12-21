using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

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
                private IReadOnlyDictionary<string, object?>? _inputs;
        private string? _errorMessage;

        internal RuleResult(RuleNode node, RuleStatus status, object?[] frame, ExpressionScope scope,
            Exception? exception, IReadOnlyList<RuleResult>? children)
        {
            Node = node;
            Frame = frame;
            Scope = scope;
            Status = status;
            Exception = exception;
            Children = children ?? Array.Empty<RuleResult>();
        }

        internal RuleNode Node { get; }
        internal object?[] Frame { get; }
        internal ExpressionScope Scope { get; }

        public Rule Rule => Node.Rule;
        public string RuleName => Node.Rule.RuleName;
        public RuleStatus Status { get; }
        public bool IsSuccess => Status == RuleStatus.Passed;

        /// <summary>Why the rule is <see cref="RuleStatus.Faulted"/>, else null. An unmet condition is not an exception.</summary>
        public Exception? Exception { get; }

        /// <summary>The rule's ErrorMessage with its $(...) placeholders filled in, or null if the rule passed or was skipped.</summary>
        public string? ErrorMessage => IsSuccess || Status == RuleStatus.Skipped || Rule.ErrorMessage == null
            ? null
            : _errorMessage ??= ErrorMessageFormatter.Format(Rule.ErrorMessage, Inputs);

        /// <summary>Results of the child rules that were evaluated; empty for a rule without children.</summary>
        public IReadOnlyList<RuleResult> Children { get; }

        /// <summary>The rule's <see cref="Rule.Message"/> with its placeholders filled in, if the rule passed.</summary>
        public string? Message { get; internal set; }

        /// <summary>
        /// The value of the rule's <see cref="Rule.Output"/> if it passed, or what its action returned. Actions only
        /// run in <see cref="RuleEngine.ExecuteAsync(string, RuleInput[])"/>.
        /// </summary>
        public object? Output { get; internal set; }

        /// <summary>Why <see cref="Message"/> or <see cref="Output"/> could not be produced, or the action failed.</summary>
        public Exception? OutputException { get; internal set; }

        /// <summary>The inputs, global params and local params the rule could see.</summary>
        public IReadOnlyDictionary<string, object?> Inputs
        {
            get
            {
                if (_inputs != null) return _inputs;
                var inputs = new Dictionary<string, object?>();
                foreach (var slot in Scope.Slots) inputs[slot.Name] = Frame[slot.Index];
                return _inputs = inputs;
            }
        }

        /// <summary>Every error in this result and its descendants, from rules, messages, outputs and actions.</summary>
        public IEnumerable<RuleError> Errors
        {
            get
            {
                if (Exception != null) yield return new RuleError(this, Exception, false);
                if (OutputException != null) yield return new RuleError(this, OutputException, true);
                foreach (var error in Children.SelectMany(c => c.Errors)) yield return error;
            }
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

    /// <summary>The results of a workflow's rules, in definition order.</summary>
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
        public RuleResult this[string ruleName] => _results.FirstOrDefault(r => r.RuleName == ruleName) ??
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
            var errors = Errors.ToList();
            if (errors.Count == 0) return this;
            throw new AggregateException(
                $"Workflow `{WorkflowName}`: {string.Join("; ", errors)}", errors.Select(e => e.Exception));
        }

        public IEnumerator<RuleResult> GetEnumerator() => ((IEnumerable<RuleResult>)_results).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
