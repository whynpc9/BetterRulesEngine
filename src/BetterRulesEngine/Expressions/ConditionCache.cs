using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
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
        public Func<object?[], bool> Get(ExpressionScope scope, string text) =>
            GetEntry(scope, text).GetCondition();

        /// <summary>
        /// Parses and validates <paramref name="text"/> without compiling a delegate. If the condition is later
        /// evaluated via <see cref="Get"/>, the parsed AST is reused and then released.
        /// </summary>
        public RuleExpressionException? Check(ExpressionScope scope, string text, out bool isPure)
        {
            var entry = GetEntry(scope, text);
            isPure = entry.IsPure;
            return entry.Error;
        }

        private Entry GetEntry(ExpressionScope scope, string text)
        {
            var key = (scope.Language, text);
            if (_entries.TryGetValue(key, out var existing)) return existing.Value;
            return _entries.GetOrAdd(key,
                _ => new Lazy<Entry>(() => new Entry(scope, text), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }

        private static bool IsPureExpression(Expression? root)
        {
            if (root == null) return true;
            Stack<Expression>? stack = null;
            var current = root;

            while (true)
            {
                Expression? next = null;
                switch (current)
                {
                    case ConstantExpression _:
                    case ParameterExpression _:
                    case DefaultExpression _:
                        break;
                    case UnaryExpression u:
                        if (u.NodeType == ExpressionType.Throw || FrameLambda.FreeVariables.IsAssignment(u.NodeType)) return false;
                        if (u.Method != null && !IsPureOperatorMethod(u.Method)) return false;
                        next = u.Operand;
                        break;
                    case BinaryExpression b:
                        if (b.Conversion != null || FrameLambda.FreeVariables.IsAssignment(b.NodeType)) return false;
                        if (b.Method != null && !IsPureOperatorMethod(b.Method)) return false;
                        Push(ref stack, b.Right);
                        next = b.Left;
                        break;
                    case ConditionalExpression c:
                        Push(ref stack, c.IfFalse);
                        Push(ref stack, c.IfTrue);
                        next = c.Test;
                        break;
                    case TypeBinaryExpression tb:
                        next = tb.Expression;
                        break;
                    case NewArrayExpression na:
                        for (var i = na.Expressions.Count - 1; i >= 1; i--) Push(ref stack, na.Expressions[i]);
                        if (na.Expressions.Count > 0) next = na.Expressions[0];
                        break;
                    case MemberExpression m:
                        if (m.Member is PropertyInfo prop)
                        {
                            if (!IsPureProperty(prop, m.Expression?.Type)) return false;
                        }
                        else if (!(m.Member is FieldInfo))
                        {
                            return false;
                        }

                        next = m.Expression;
                        break;
                    case IndexExpression idx:
                        if (idx.Indexer != null && !IsPureIndexer(idx.Indexer, idx.Object?.Type)) return false;
                        for (var i = idx.Arguments.Count - 1; i >= 0; i--) Push(ref stack, idx.Arguments[i]);
                        next = idx.Object;
                        break;
                    case MethodCallExpression call:
                        if (!IsPureCall(call)) return false;
                        for (var i = call.Arguments.Count - 1; i >= 0; i--) Push(ref stack, call.Arguments[i]);
                        next = call.Object;
                        break;
                    default:
                        return false;
                }

                if (next != null)
                {
                    current = next;
                    continue;
                }

                if (stack == null || stack.Count == 0) return true;
                current = stack.Pop();
            }
        }

        private static void Push(ref Stack<Expression>? stack, Expression? node)
        {
            if (node == null || node is ConstantExpression || node is ParameterExpression || node is DefaultExpression) return;
            (stack ??= new Stack<Expression>()).Push(node);
        }

        private static bool IsPureOperatorType(Type? type) =>
            type != null && (type.IsPrimitive || type == typeof(string) || type == typeof(decimal) ||
                type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid));

        private static bool IsPureProperty(PropertyInfo prop, Type? receiverType)
        {
            var declaring = prop.DeclaringType;
            if (declaring == null) return false;
            var getter = prop.GetGetMethod(true);
            if (getter == null) return false;

            // Static properties (e.g. DateTime.Now, custom static counters) are treated as impure except known constants.
            if (getter.IsStatic)
            {
                return declaring == typeof(string) && prop.Name == nameof(string.Empty);
            }

            if (declaring == typeof(string) || declaring == typeof(Array) ||
                declaring == typeof(DateTime) || declaring == typeof(DateTimeOffset) ||
                declaring == typeof(TimeSpan) || declaring == typeof(Guid))
            {
                return true;
            }

            if (declaring.IsGenericType)
            {
                var def = declaring.GetGenericTypeDefinition();
                if (def == typeof(Nullable<>))
                {
                    return prop.Name == nameof(Nullable<int>.HasValue) || prop.Name == nameof(Nullable<int>.Value);
                }

                if (def == typeof(KeyValuePair<,>))
                {
                    return prop.Name == nameof(KeyValuePair<int, int>.Key) || prop.Name == nameof(KeyValuePair<int, int>.Value);
                }

                if (def == typeof(List<>) || def == typeof(Dictionary<,>) || def == typeof(HashSet<>))
                {
                    return prop.Name == nameof(List<int>.Count) &&
                        (!getter.IsVirtual || getter.IsFinal || (receiverType?.IsSealed ?? false));
                }
            }

            if (typeof(DynamicClass).IsAssignableFrom(declaring) ||
                (declaring.IsSealed && declaring.Assembly.IsDynamic))
            {
                return true;
            }

            // Auto-properties that cannot be overridden by a custom subclass.
            if (getter.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) &&
                (!getter.IsVirtual || getter.IsFinal || (receiverType?.IsSealed ?? false)))
            {
                return true;
            }

            return false;
        }

        private static bool IsPureIndexer(PropertyInfo indexer, Type? receiverType)
        {
            var declaring = indexer.DeclaringType;
            if (declaring == typeof(string)) return true;
            if (declaring != null && declaring.IsGenericType &&
                declaring.GetGenericTypeDefinition() == typeof(List<>))
            {
                return receiverType != null && (receiverType.IsSealed || receiverType == declaring);
            }

            return false;
        }

        private static bool IsPureCall(MethodCallExpression call)
        {
            var method = call.Method;
            var declaring = method.DeclaringType;
            if (declaring == null) return false;
            if (declaring == typeof(string) || declaring == typeof(ExpressionUtils)) return IsPureStringMethod(method);
            if (declaring == typeof(Math)) return IsPureMathMethod(method);
            if (declaring == typeof(decimal)) return IsPureDecimalMethod(method);
            if (declaring == typeof(Enumerable) && method.Name == nameof(Enumerable.Contains) &&
                method.IsGenericMethod &&
                call.Arguments.Count == 2 && call.Arguments[0] is NewArrayExpression)
            {
                var elemType = method.GetGenericArguments()[0];
                var underlying = Nullable.GetUnderlyingType(elemType) ?? elemType;
                return IsPureOperatorType(underlying) || underlying.IsEnum;
            }

            return false;
        }

        private static bool IsPureOperatorMethod(MethodInfo method)
        {
            var declaring = method.DeclaringType;
            if (!IsPureOperatorType(declaring)) return false;
            if (declaring == typeof(string)) return IsPureStringMethod(method);
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].ParameterType;
                if (type.IsByRef || !IsPureOperatorType(Nullable.GetUnderlyingType(type) ?? type))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsPureStringMethod(MethodInfo method)
        {
            if (method.ReturnType == typeof(void) || method.Name == nameof(string.Intern)) return false;
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].ParameterType;
                if (type.IsByRef) return false;
                if (type != typeof(string) && type != typeof(string[]) &&
                    type != typeof(char) && type != typeof(char[]) &&
                    type != typeof(int) && type != typeof(bool) &&
                    type != typeof(StringComparison) && type != typeof(StringSplitOptions) &&
                    type != typeof(CultureInfo))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsPureMathMethod(MethodInfo method)
        {
            if (method.ReturnType == typeof(void)) return false;
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].ParameterType;
                if (type.IsByRef) return false;
                if (!type.IsPrimitive && type != typeof(decimal) && type != typeof(MidpointRounding))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsPureDecimalMethod(MethodInfo method)
        {
            if (method.ReturnType == typeof(void)) return false;
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].ParameterType;
                if (type.IsByRef) return false;
                if (!type.IsPrimitive && type != typeof(decimal) && type != typeof(string) && type != typeof(MidpointRounding))
                {
                    return false;
                }
            }

            return true;
        }

        private sealed class Entry
        {
            private readonly ExpressionScope _scope;
            private readonly string _text;
            private readonly object _compileLock = new object();
            private Expression? _parsed;
            private Func<object?[], bool>? _condition;
            private RuleExpressionException? _error;

            public Entry(ExpressionScope scope, string text)
            {
                _scope = scope;
                _text = text;
                try
                {
                    var body = scope.Parse(text, typeof(bool));
                    IsPure = IsPureExpression(body);
                    _parsed = body;
                }
                catch (RuleExpressionException ex)
                {
                    _error = ex;
                }
            }

            public bool IsPure { get; }
            public RuleExpressionException? Error => Volatile.Read(ref _error);

            public Func<object?[], bool> GetCondition()
            {
                if (Volatile.Read(ref _condition) is { } existing) return existing;
                if (Volatile.Read(ref _error) is { } err) throw new RuleExpressionException(_text, err.InnerException!);

                lock (_compileLock)
                {
                    if (_condition != null) return _condition;
                    if (_error != null) throw new RuleExpressionException(_text, _error.InnerException!);
                    try
                    {
                        var compiled = _scope.CompileExpression<bool>(_parsed!);
                        Volatile.Write(ref _condition, compiled);
                        _parsed = null;
                        return compiled;
                    }
                    catch (RuleExpressionException ex)
                    {
                        Volatile.Write(ref _error, ex);
                        _parsed = null;
                        throw new RuleExpressionException(_text, ex.InnerException!);
                    }
                }
            }
        }
    }
}
