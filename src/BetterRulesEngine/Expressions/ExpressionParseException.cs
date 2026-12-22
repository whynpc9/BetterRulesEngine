using System;

namespace BetterRulesEngine
{
    /// <summary>
    /// Thrown by an <see cref="IExpressionLanguage"/> that knows where the text is wrong, or how to correct it.
    /// Callers find the details on <see cref="RuleExpressionException"/>.
    /// </summary>
    public class ExpressionParseException : Exception
    {
        public ExpressionParseException(string message, int? position = null, string? suggestion = null, Exception? inner = null)
            : base(message, inner)
        {
            Position = position;
            Suggestion = suggestion;
        }

        /// <summary>Zero-based index into the expression, if known.</summary>
        public int? Position { get; }

        /// <summary>The name that was probably meant, if there is a likely one.</summary>
        public string? Suggestion { get; }

        /// <summary>
        /// A sentence that says what to write instead, if a different name is not enough, such as
        /// <c>Use `order.Total`.</c> for <c>order["Total"]</c>.
        /// </summary>
        public string? Hint { get; set; }
    }
}
