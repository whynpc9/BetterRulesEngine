using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// An expression compiled so that it notes each step before taking it. Only used after the ordinary version has failed,
    /// which therefore needs no extra code: when this one fails too, the last step noted is the one to blame.
    /// </summary>
    internal sealed class TracedExpression
    {
        private readonly Func<object?[], Trace, object?> _function;
        private readonly Step[] _steps;
        private readonly int _lambdaCount;

        private TracedExpression(Func<object?[], Trace, object?> function, Step[] steps, int lambdaCount)
        {
            _function = function;
            _steps = steps;
            _lambdaCount = lambdaCount;
        }

        /// <summary>Returns null for expressions that cannot be traced, such as those of custom languages that assign or loop.</summary>
        public static TracedExpression? Create(string text, Expression body, Type resultType, IReadOnlyList<Slot> slots)
        {
            try
            {
                return new Builder().Build(LambdaNames.Restore(body, text), resultType, slots);
            }
            catch (Exception)
            {
                return null; // an explanation is a bonus, and must not hide the error it is for
            }
        }

        /// <summary>Not for running out of memory, or for a method that gave up waiting, as it would wait again.</summary>
        public static bool IsWorthRepeating(Exception error) =>
            !(error is OutOfMemoryException || error is OperationCanceledException || error is TimeoutException);

        public TraceRun Run(object?[] frame)
        {
            var trace = new Trace(_steps.Length, _lambdaCount);
            try
            {
                return new TraceRun(_function(frame, trace), null, null);
            }
            catch (Exception ex)
            {
                return new TraceRun(null, ex, Explain(trace, ex));
            }
        }

        private ExpressionFailure? Explain(Trace trace, Exception error)
        {
            if (trace.Current < 0 || trace.HasOtherThreads) return null;
            try
            {
                return Explain(_steps[trace.Current], trace, error);
            }
            catch (Exception)
            {
                return null; // reading the data for the explanation can fail too
            }
        }

        private static ExpressionFailure Explain(Step step, Trace trace, Exception error)
        {
            var operands = step.Operands;
            var values = trace.Values[step.Id]!;
            var known = new Dictionary<string, object?>();
            for (var i = 0; i < operands.Length; i++)
            {
                if (HasValue(operands[i])) known[ExpressionPrinter.Print(operands[i])] = values[i];
            }

            var items = new List<string>();
            for (var lambda = step.Lambda; lambda != null; lambda = lambda.Parent)
            {
                for (var i = 0; i < lambda.Parameters.Count; i++)
                {
                    var name = ExpressionPrinter.Print(lambda.Parameters[i]);
                    var item = trace.Items[lambda.Id]![i];
                    if (!known.ContainsKey(name)) known[name] = item;
                    if (FindItem(lambda, lambda.Parameters[i], item, trace) is { } place) items.Insert(0, $"{name} = {place}");
                }
            }

            var where = items.Count == 0 ? "" : " for " + string.Join(", ", items);
            var node = step.Node;
            var part = ExpressionPrinter.Print(node);
            return new ExpressionFailure(GetMessage(), part, known);

            string GetMessage()
            {
                var first = operands.Length == 0 ? "" : ExpressionPrinter.Print(operands[0]);
                if (operands.Length > 0 && values[0] == null)
                {
                    if (IsConversion(node)) return $"`{first}` is null{where}, so it cannot be used as {ExpressionPrinter.TypeName(node.Type)}.";
                    if (NeedsFirstOperand(node, error))
                    {
                        var verb = node is MethodCallExpression { Method: { IsSpecialName: false } } ? "called" : "read";
                        return $"`{first}` is null{where}, so `{ExpressionPrinter.PrintAccess(node)}` cannot be {verb}.";
                    }
                }

                if (IsConversion(node) && error is InvalidCastException)
                {
                    return $"`{first}` is of type {ExpressionPrinter.TypeName(values[0]!.GetType())}{where}, so it cannot be used as {ExpressionPrinter.TypeName(node.Type)}.";
                }

                var nulls = operands.Where((o, i) => HasValue(o) && values[i] == null).Select(o => $"`{ExpressionPrinter.Print(o)}` is null").Distinct().ToList();
                return $"`{part}` failed{where}{(nulls.Count == 0 ? "" : $" ({string.Join(", ", nulls)})")}: {error.Message}";
            }
        }

        /// <summary>Whether a null first operand is what makes the node fail.</summary>
        private static bool NeedsFirstOperand(Expression node, Exception error) => node switch
        {
            MemberExpression member => member.Expression != null,
            MethodCallExpression call => call.Object != null || error is ArgumentNullException && ExpressionPrinter.IsExtensionCall(call),
            IndexExpression index => index.Object != null,
            DynamicExpression { Binder: System.Dynamic.GetMemberBinder _ } => true,
            _ => node.NodeType == ExpressionType.ArrayIndex || node.NodeType == ExpressionType.ArrayLength,
        };

        private static bool IsConversion(Expression node) => node is UnaryExpression { Method: null } unary &&
            (unary.NodeType == ExpressionType.Convert || unary.NodeType == ExpressionType.ConvertChecked);

        private static bool HasValue(Expression operand) =>
            !(operand is ConstantExpression || operand is LambdaExpression || operand.NodeType == ExpressionType.Quote);

        /// <summary>Says which item of its list a lambda is at, such as <c>order.Lines[1]</c>.</summary>
        private static string? FindItem(LambdaInfo lambda, ParameterExpression parameter, object? item, Trace trace)
        {
            if (lambda.Caller == null) return null;
            var source = Array.FindIndex(lambda.Caller.Operands, o => HasValue(o) && ReferenceCollector.GetItemType(o.Type) == parameter.Type);
            if (source < 0 || !(trace.Values[lambda.Caller.Id]?[source] is IList list)) return null;
            for (var i = 0; i < list.Count; i++)
            {
                if (parameter.Type.IsValueType ? Equals(list[i], item) : ReferenceEquals(list[i], item))
                {
                    return $"{ExpressionPrinter.Print(lambda.Caller.Operands[source])}[{i}]";
                }
            }

            return null;
        }

        /// <summary>What one run has noted. The methods are called by the compiled expression.</summary>
        private sealed class Trace
        {
            private readonly int _thread = Thread.CurrentThread.ManagedThreadId;

            public Trace(int steps, int lambdas)
            {
                Values = new object?[]?[steps];
                Items = new object?[]?[lambdas];
            }

            public int Current { get; private set; } = -1;

            /// <summary>The operands of each step, and the arguments of each lambda, the last time it was reached.</summary>
            public object?[]?[] Values { get; }
            public object?[]?[] Items { get; }

            /// <summary>If a method ran a lambda on another thread, the last step noted means nothing.</summary>
            public bool HasOtherThreads { get; private set; }

            public void Begin(int step, object?[] values)
            {
                Current = step;
                Values[step] = values;
            }

            /// <summary>Returns the step that runs the lambda, which goes on when the lambda is done.</summary>
            public int Enter(int lambda, object?[] items)
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) HasOtherThreads = true;
                Items[lambda] = items;
                return Current;
            }

            public void Exit(int caller) => Current = caller;
        }

        private sealed class Step
        {
            public Step(int id, Expression node, Expression[] operands, LambdaInfo? lambda)
            {
                Id = id;
                Node = node;
                Operands = operands;
                Lambda = lambda;
            }

            public int Id { get; }
            public Expression Node { get; }
            public Expression[] Operands { get; }

            /// <summary>The innermost lambda around the step.</summary>
            public LambdaInfo? Lambda { get; }
        }

        private sealed class LambdaInfo
        {
            public LambdaInfo(int id, IReadOnlyList<ParameterExpression> parameters, Step? caller, LambdaInfo? parent)
            {
                Id = id;
                Parameters = parameters;
                Caller = caller;
                Parent = parent;
            }

            public int Id { get; }
            public IReadOnlyList<ParameterExpression> Parameters { get; }

            /// <summary>The call the lambda is an argument of.</summary>
            public Step? Caller { get; }
            public LambdaInfo? Parent { get; }
        }

        private sealed class Builder
        {
            private static readonly MethodInfo Begin = typeof(Trace).GetMethod(nameof(Trace.Begin))!;
            private static readonly MethodInfo Enter = typeof(Trace).GetMethod(nameof(Trace.Enter))!;
            private static readonly MethodInfo Exit = typeof(Trace).GetMethod(nameof(Trace.Exit))!;

            private readonly ParameterExpression _frame = Expression.Parameter(typeof(object[]), "frame");
            private readonly ParameterExpression _trace = Expression.Parameter(typeof(Trace), "trace");
            private readonly List<Step> _steps = new List<Step>();
            private int _lambdaCount;
            private LambdaInfo? _lambda;

            public TracedExpression Build(Expression body, Type resultType, IReadOnlyList<Slot> slots)
            {
                if (body.Type != resultType) body = Expression.Convert(body, resultType);
                var traced = Rewrite(body); // first, as it checks that the stack is deep enough
                var free = FrameLambda.FreeVariables.Of(body);
                if (free.HasAssignment) throw new NotSupportedException("Running an expression that assigns again could change data.");

                var used = slots.Where(s => free.Free.Contains(s.Parameter)).ToList();
                var steps = new List<Expression>();
                foreach (var slot in used)
                {
                    var value = Expression.ArrayIndex(_frame, Expression.Constant(slot.Index));
                    var conversion = Expression.Convert(Expression.Parameter(typeof(object), slot.Name), slot.Type);
                    steps.Add(Note(AddStep(conversion, conversion.Operand), value));
                    steps.Add(Expression.Assign(slot.Parameter, Expression.Convert(value, slot.Type)));
                }

                steps.Add(Expression.Convert(traced, typeof(object)));
                var lambda = Expression.Lambda<Func<object?[], Trace, object?>>(
                    Expression.Block(typeof(object), used.Select(s => s.Parameter), steps), _frame, _trace);
                return new TracedExpression(lambda.Compile(), _steps.ToArray(), _lambdaCount);
            }

            private Expression Rewrite(Expression node)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                switch (node)
                {
                    case ConstantExpression _:
                    case ParameterExpression _:
                    case DefaultExpression _:
                    case UnaryExpression { NodeType: ExpressionType.Quote }: // IQueryable needs the tree itself
                        return node;
                    case MemberExpression { Expression: null }:
                        return Record(node, Array.Empty<Expression>(), _ => node);
                    case MemberExpression member:
                        return Record(node, new[] { member.Expression }, o => member.Update(o[0]));
                    case MethodCallExpression call when !call.Method.GetParameters().Any(p => p.ParameterType.IsByRef):
                        return call.Object == null
                            ? Record(node, call.Arguments, o => call.Update(null, o))
                            : Record(node, call.Arguments.Prepend(call.Object), o => call.Update(o[0], o.Skip(1)));
                    case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Coalesce } binary
                        when binary.Method == null && binary.Conversion == null:
                        return binary.Update(Rewrite(binary.Left), null, Rewrite(binary.Right)); // the right side may not run
                    case BinaryExpression { NodeType: not (ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Coalesce) } binary:
                        return Record(node, new[] { binary.Left, binary.Right }, o => binary.Update(o[0], binary.Conversion, o[1]));
                    case UnaryExpression { NodeType: not ExpressionType.Throw } unary:
                        return Record(node, new[] { unary.Operand }, o => unary.Update(o[0]));
                    case ConditionalExpression conditional:
                        return conditional.Update(Rewrite(conditional.Test), Rewrite(conditional.IfTrue), Rewrite(conditional.IfFalse));
                    case TypeBinaryExpression type:
                        return type.Update(Rewrite(type.Expression));
                    case LambdaExpression lambda:
                        return RewriteLambda(lambda, null);
                    case InvocationExpression invocation:
                        return Record(node, invocation.Arguments.Prepend(invocation.Expression), o => invocation.Update(o[0], o.Skip(1)));
                    case NewExpression create:
                        return Record(node, create.Arguments, create.Update);
                    case MemberInitExpression init when init.Bindings.All(b => b is MemberAssignment):
                        var count = init.NewExpression.Arguments.Count;
                        return Record(node, init.NewExpression.Arguments.Concat(init.Bindings.Select(b => ((MemberAssignment)b).Expression)), o =>
                            init.Update(init.NewExpression.Update(o.Take(count)), init.Bindings.Select((b, i) => ((MemberAssignment)b).Update(o[count + i]))));
                    case NewArrayExpression array:
                        return Record(node, array.Expressions, array.Update);
                    case IndexExpression { Object: { } } index:
                        return Record(node, index.Arguments.Prepend(index.Object), o => index.Update(o[0], o.Skip(1)));
                    case DynamicExpression dynamic:
                        return Record(node, dynamic.Arguments, dynamic.Update);
                    default:
                        throw new NotSupportedException($"Cannot trace {node.NodeType}.");
                }
            }

            /// <summary>Evaluates the operands into variables, notes the step with their values, then takes it.</summary>
            private Expression Record(Expression node, IEnumerable<Expression> operands, Func<Expression[], Expression> rebuild)
            {
                var step = AddStep(node, operands.ToArray());
                var variables = new List<ParameterExpression>();
                var body = new List<Expression>();
                var rewritten = new Expression[step.Operands.Length];
                for (var i = 0; i < rewritten.Length; i++)
                {
                    var operand = step.Operands[i];
                    rewritten[i] = operand is LambdaExpression lambda ? RewriteLambda(lambda, step) : Rewrite(operand);
                    if (!HasValue(operand) || operand is ParameterExpression) continue;
                    var variable = Expression.Variable(operand.Type);
                    variables.Add(variable);
                    body.Add(Expression.Assign(variable, rewritten[i]));
                    rewritten[i] = variable;
                }

                body.Add(Note(step, rewritten.Select((r, i) => HasValue(step.Operands[i]) || r is ConstantExpression ? r : Expression.Constant(null)).ToArray()));
                body.Add(rebuild(rewritten));
                return Expression.Block(node.Type, variables, body);
            }

            private Expression RewriteLambda(LambdaExpression node, Step? caller)
            {
                var info = _lambda = new LambdaInfo(_lambdaCount++, node.Parameters, caller, _lambda);
                var body = Rewrite(node.Body);
                _lambda = info.Parent;

                var previous = Expression.Variable(typeof(int));
                var enter = Expression.Assign(previous, Expression.Call(_trace, Enter, Expression.Constant(info.Id), Box(node.Parameters)));
                var exit = Expression.Call(_trace, Exit, previous);
                if (node.ReturnType == typeof(void))
                {
                    return Expression.Lambda(node.Type, Expression.Block(typeof(void), new[] { previous }, enter, body, exit), node.Parameters);
                }

                var result = Expression.Variable(body.Type);
                return Expression.Lambda(node.Type, Expression.Block(node.ReturnType, new[] { previous, result },
                    enter, Expression.Assign(result, body), exit, result), node.Parameters);
            }

            private Step AddStep(Expression node, params Expression[] operands)
            {
                var step = new Step(_steps.Count, node, operands, _lambda);
                _steps.Add(step);
                return step;
            }

            private Expression Note(Step step, params Expression[] values) =>
                Expression.Call(_trace, Begin, Expression.Constant(step.Id), Box(values));

            private static Expression Box(IEnumerable<Expression> values) =>
                Expression.NewArrayInit(typeof(object), values.Select(v => Expression.Convert(v, typeof(object))));
        }
    }

    /// <summary>The outcome of a traced run: a value, or an error with its explanation if there is one.</summary>
    internal sealed class TraceRun
    {
        public TraceRun(object? value, Exception? error, ExpressionFailure? failure)
        {
            Value = value;
            Error = error;
            Failure = failure;
        }

        public object? Value { get; }
        public Exception? Error { get; }
        public ExpressionFailure? Failure { get; }

        /// <summary>Whether this is the same error again. If not, the explanation would be a guess.</summary>
        public bool Repeats(Exception error) => Error != null && Error.GetType() == error.GetType() && Error.Message == error.Message;
    }
}
