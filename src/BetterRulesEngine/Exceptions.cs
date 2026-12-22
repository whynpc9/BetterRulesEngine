using System;
using System.Collections.Generic;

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
        public string? Expression { get; }
    }

    /// <summary>An expression is not valid for the given inputs.</summary>
    public class RuleExpressionException : Exception
    {
        public RuleExpressionException(string expression, Exception inner) : this(expression, inner, FindDetails(inner)) { }

        private RuleExpressionException(string expression, Exception inner, ExpressionParseException? details)
            : base($"Exception while parsing expression `{expression}` - {inner.Message}" +
                   (details?.Position == null ? "" : $" (at position {details.Position}).") +
                   (details?.Suggestion == null ? "" : $" Did you mean `{details.Suggestion}`?"), inner)
        {
            Expression = expression;
            Position = details?.Position;
            Suggestion = details?.Suggestion;
        }

        public string Expression { get; }

        /// <summary>Zero-based index into <see cref="Expression"/> where the problem is, if known.</summary>
        public int? Position { get; }

        /// <summary>The name that was probably meant, if there is a likely one.</summary>
        public string? Suggestion { get; }

        private static ExpressionParseException? FindDetails(Exception? exception)
        {
            while (exception != null && !(exception is ExpressionParseException)) exception = exception.InnerException;
            return (ExpressionParseException?)exception;
        }
    }

    /// <summary>A cell or input column of a <see cref="DecisionTable"/> is invalid.</summary>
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
        }

        /// <summary>The row's position from 1, or null if the input column itself is invalid.</summary>
        public int? RowNumber { get; }

        /// <summary>The input expression, or the output name if <see cref="IsOutput"/>.</summary>
        public string Column { get; }

        public bool IsOutput { get; }

        /// <summary>The name that was probably meant, if there is a likely one.</summary>
        public string? Suggestion { get; }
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
