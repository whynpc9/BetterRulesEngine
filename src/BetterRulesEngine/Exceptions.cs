using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    /// <summary>A rule (or one of its params) could not be compiled or evaluated.</summary>
    public class RuleException : Exception
    {
        public RuleException(string message, string? ruleName, string? expression, Exception? inner = null)
            : base(message, inner)
        {
            RuleName = ruleName;
            Expression = expression;
        }

        public string? RuleName { get; }

        /// <summary>
        /// The expression at fault: the condition, guard, param, output or part of a message that failed. Null if that is
        /// not known.
        /// </summary>
        public string? Expression { get; }

        /// <summary>
        /// Which part of <see cref="Expression"/> failed and why, if it failed while it was evaluated. Null if it is invalid,
        /// if the failure did not occur again, or if <see cref="RuleEngineOptions.ExplainErrors"/> is off.
        /// </summary>
        public ExpressionFailure? Failure { get; internal set; }

        /// <summary>Whether this only adds the expression to the inner exception, so that a rule can report that one itself.</summary>
        internal bool IsWrapper { get; private set; }

        internal static RuleException ForExpression(string expression, Exception error, ExpressionFailure? failure) =>
            new RuleException($"Error while evaluating expression `{expression}` - {failure?.Message ?? error.Message}", null, expression, error)
            {
                Failure = failure,
                IsWrapper = true,
            };
    }

    /// <summary>An error, and what is known about the expression that caused it.</summary>
    internal sealed class ErrorCause
    {
        public ErrorCause(Exception error, string? expression, ExpressionFailure? failure = null, string? paramName = null)
        {
            Error = error;
            Expression = expression;
            Failure = failure;
            Message = (paramName == null ? "" : $"param `{paramName}`: ") + (failure?.Message ?? error.Message);
        }

        public Exception Error { get; }
        public string? Expression { get; }
        public ExpressionFailure? Failure { get; }
        public string Message { get; }

        /// <summary>For errors from expressions that report themselves, such as those of messages and actions.</summary>
        public static ErrorCause Of(Exception error) => error is RuleException { IsWrapper: true } wrapper
            ? new ErrorCause(wrapper.InnerException!, wrapper.Expression, wrapper.Failure)
            : new ErrorCause(error, (error as RuleExpressionException)?.Expression);

        public RuleException ToException(string message, string? ruleName) =>
            new RuleException($"{message} - {Message}", ruleName, Expression, Error) { Failure = Failure };
    }

    /// <summary>An expression is not valid for the given inputs.</summary>
    public class RuleExpressionException : Exception
    {
        public RuleExpressionException(string expression, Exception inner) : this(expression, inner, FindDetails(inner)) { }

        private RuleExpressionException(string expression, Exception inner, ExpressionParseException? details)
            : base($"Exception while parsing expression `{expression}` - {inner.Message}" +
                   (details?.Position == null ? "" : $" (at position {details.Position}).") +
                   (details?.Suggestion == null ? "" : $" Did you mean `{details.Suggestion}`?") +
                   (details?.Hint == null ? "" : " " + details.Hint), inner)
        {
            Expression = expression;
            Position = details?.Position;
            Suggestion = details?.Suggestion;
            Hint = details?.Hint;
        }

        public string Expression { get; }

        /// <summary>Zero-based index into <see cref="Expression"/> where the problem is, if known.</summary>
        public int? Position { get; }

        /// <summary>The name that was probably meant, if there is a likely one.</summary>
        public string? Suggestion { get; }

        /// <summary>What to write instead, if a different name is not enough and it is known.</summary>
        public string? Hint { get; }

        private static ExpressionParseException? FindDetails(Exception? exception)
        {
            while (exception != null && !(exception is ExpressionParseException)) exception = exception.InnerException;
            return (ExpressionParseException?)exception;
        }
    }

    /// <summary>A cell or input column of a <see cref="DecisionTable"/> is invalid, or a cell could not be evaluated.</summary>
    public class DecisionCellException : RuleException
    {
        public DecisionCellException(string message, string? rowName, int? rowNumber, string column, bool isOutput, string? cell,
            Exception? inner = null)
            : base(message, rowName, cell, inner)
        {
            RowNumber = rowNumber;
            Column = column;
            IsOutput = isOutput;
            Suggestion = (inner as RuleExpressionException)?.Suggestion;
            Hint = (inner as RuleExpressionException)?.Hint;
        }

        /// <summary>The row's position from 1, or null if the input column itself is invalid.</summary>
        public int? RowNumber { get; }

        /// <summary>The input expression, or the output name if <see cref="IsOutput"/>.</summary>
        public string Column { get; }

        public bool IsOutput { get; }

        /// <summary>The name that was probably meant, if there is a likely one.</summary>
        public string? Suggestion { get; }

        /// <summary>What to write instead, if a different name is not enough and it is known.</summary>
        public string? Hint { get; }
    }

    /// <summary>Several rows of a <see cref="DecisionTable"/> match, although <see cref="HitPolicy.Unique"/> allows only one.</summary>
    public class DecisionConflictException : Exception
    {
        public DecisionConflictException(string workflowName, IReadOnlyList<DecisionHit> hits)
            : base($"Only one row of decision table `{workflowName}` may match, but {hits.Count} do: " +
                   string.Join(", ", hits.Select(h => DecisionTableRules.Label(h.Row, h.RowNumber))) + ".")
        {
            WorkflowName = workflowName;
            Hits = hits;
        }

        public string WorkflowName { get; }

        /// <summary>The rows that match, in table order.</summary>
        public IReadOnlyList<DecisionHit> Hits { get; }
    }

    /// <summary>A rule that was loaded although its definition is invalid; see <see cref="RuleEngineOptions.InvalidRules"/>.</summary>
    public sealed class RuleLoadError
    {
        internal RuleLoadError(Rule rule, IReadOnlyList<string> errors)
        {
            Rule = rule;
            Errors = errors;
        }

        /// <summary>The rule as it was given, which may be a child of another one. Its name may be empty or repeated.</summary>
        public Rule Rule { get; }

        /// <summary>Everything that is wrong with it.</summary>
        public IReadOnlyList<string> Errors { get; }

        public override string ToString() => RuleNode.DescribeProblems(Rule, Errors);
    }

    /// <summary>A workflow definition is structurally invalid. Lists every problem found.</summary>
    public class WorkflowValidationException : Exception
    {
        public WorkflowValidationException(string? workflowName, IReadOnlyList<string> errors)
            : base($"Workflow `{workflowName}` is invalid:{Environment.NewLine} - " +
                   string.Join(Environment.NewLine + " - ", errors)) => Errors = errors;

        public IReadOnlyList<string> Errors { get; }
    }
}
