using System;
using System.Collections.Concurrent;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// The compiled conditions of all rules that see the same names, so that one they have in common is compiled once,
    /// also when several threads need it at the same time. Not bounded: it only holds what is configured.
    /// </summary>
    internal sealed class ConditionCache
    {
        private readonly ConcurrentDictionary<(IExpressionLanguage, string), Lazy<Entry>> _entries =
            new ConcurrentDictionary<(IExpressionLanguage, string), Lazy<Entry>>();

#if !NETSTANDARD2_0
        private FastCompiler.ShapeCache? _shapes;
        internal FastCompiler.ShapeCache Shapes => LazyInitializer.EnsureInitialized(ref _shapes)!;
#endif

        /// <exception cref="RuleExpressionException">The expression is invalid. It is not parsed again next time.</exception>
        public Func<object?[], bool> Get(ExpressionScope scope, string text)
        {
            var entry = _entries.GetOrAdd((scope.Language, text),
                _ => new Lazy<Entry>(() => new Entry(scope, text), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            return entry.Condition ?? throw new RuleExpressionException(text, entry.Error!.InnerException!);
        }

        private sealed class Entry
        {
            public Entry(ExpressionScope scope, string text)
            {
                try
                {
                    Condition = scope.Compile<bool>(text);
                }
                catch (RuleExpressionException ex)
                {
                    Error = ex;
                }
            }

            public Func<object?[], bool>? Condition { get; }
            public RuleExpressionException? Error { get; }
        }
    }
}
