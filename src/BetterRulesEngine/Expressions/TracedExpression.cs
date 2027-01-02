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
        private readonly int _valueSlots;
        private readonly int _itemSlots;

        private TracedExpression(Func<object?[], Trace, object?> function, Step[] steps, int valueSlots, int itemSlots)
        {
            _function = function;
            _steps = steps;
            _valueSlots = valueSlots;
            _itemSlots = itemSlots;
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
            var trace = new Trace(_valueSlots, _itemSlots);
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
            var offset = step.Offset;
            var values = trace.Values;
            var known = new Dictionary<string, object?>();
            for (var i = 0; i < operands.Length; i++)
            {
                if (HasValue(operands[i])) known[ExpressionPrinter.Print(operands[i])] = values[offset + i];
            }

            var items = new List<string>();
            for (var lambda = step.Lambda; lambda != null; lambda = lambda.Parent)
            {
                for (var i = 0; i < lambda.Parameters.Count; i++)
                {
                    var name = ExpressionPrinter.Print(lambda.Parameters[i]);
                    var item = trace.Items[lambda.Offset + i];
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
                if (operands.Length > 0 && values[offset] == null)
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
                    return $"`{first}` is of type {ExpressionPrinter.TypeName(values[offset]!.GetType())}{where}, so it cannot be used as {ExpressionPrinter.TypeName(node.Type)}.";
                }

                var nulls = operands.Where((o, i) => HasValue(o) && values[offset + i] == null).Select(o => $"`{ExpressionPrinter.Print(o)}` is null").Distinct().ToList();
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
            if (source < 0 || !(trace.Values[lambda.Caller.Offset + source] is IList list)) return null;
            for (var i = 0; i < list.Count; i++)
            {
                if (parameter.Type.IsValueType ? Equals(list[i], item) : ReferenceEquals(list[i], item))
                {
                    return $"{ExpressionPrinter.Print(lambda.Caller.Operands[source])}[{i}]";
                }
            }

            return null;
        }

        /// <summary>What one run has noted. Flat pre-allocated slot arrays avoid per-step/per-iteration allocations.</summary>
        private sealed class Trace
        {
            private readonly int _thread = Thread.CurrentThread.ManagedThreadId;

            public Trace(int valueSlots, int itemSlots)
            {
                Values = valueSlots == 0 ? Array.Empty<object?>() : new object?[valueSlots];
                Items = itemSlots == 0 ? Array.Empty<object?>() : new object?[itemSlots];
            }

            public int Current { get; private set; } = -1;

            /// <summary>Flat array of operands of each step, and arguments of each lambda, the last time it was reached.</summary>
            public object?[] Values { get; }
            public object?[] Items { get; }

            /// <summary>If a method ran a lambda on another thread, the last step noted means nothing.</summary>
            public bool HasOtherThreads { get; private set; }

            public void Begin0(int step) => Current = step;

            public void Begin1(int step, int offset, object? v0)
            {
                Current = step;
                Values[offset] = v0;
            }

            public void Begin2(int step, int offset, object? v0, object? v1)
            {
                Current = step;
                Values[offset] = v0;
                Values[offset + 1] = v1;
            }

            public void Begin3(int step, int offset, object? v0, object? v1, object? v2)
            {
                Current = step;
                Values[offset] = v0;
                Values[offset + 1] = v1;
                Values[offset + 2] = v2;
            }

            public void BeginN(int step, int offset, object?[] values)
            {
                Current = step;
                Array.Copy(values, 0, Values, offset, values.Length);
            }

            /// <summary>Returns the step that runs the lambda, which goes on when the lambda is done.</summary>
            public int Enter0()
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) HasOtherThreads = true;
                return Current;
            }

            public int Enter1(int offset, object? p0)
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) HasOtherThreads = true;
                Items[offset] = p0;
                return Current;
            }

            public int Enter2(int offset, object? p0, object? p1)
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) HasOtherThreads = true;
                Items[offset] = p0;
                Items[offset + 1] = p1;
                return Current;
            }

            public int EnterN(int offset, object?[] items)
            {
                if (Thread.CurrentThread.ManagedThreadId != _thread) HasOtherThreads = true;
                Array.Copy(items, 0, Items, offset, items.Length);
                return Current;
            }

            public void Exit(int caller) => Current = caller;
        }

        private sealed class Step
        {
            public Step(int id, int offset, Expression node, Expression[] operands, LambdaInfo? lambda)
            {
                Id = id;
                Offset = offset;
                Node = node;
                Operands = operands;
                Lambda = lambda;
            }

            public int Id { get; }
            public int Offset { get; }
            public Expression Node { get; }
            public Expression[] Operands { get; }

            /// <summary>The innermost lambda around the step.</summary>
            public LambdaInfo? Lambda { get; }
        }

        private sealed class LambdaInfo
        {
            public LambdaInfo(int offset, IReadOnlyList<ParameterExpression> parameters, Step? caller, LambdaInfo? parent)
            {
                Offset = offset;
                Parameters = parameters;
                Caller = caller;
                Parent = parent;
            }

            public int Offset { get; }
            public IReadOnlyList<ParameterExpression> Parameters { get; }

            /// <summary>The call the lambda is an argument of.</summary>
            public Step? Caller { get; }
            public LambdaInfo? Parent { get; }
        }

        private sealed class Builder
        {
            private static readonly MethodInfo Begin0 = typeof(Trace).GetMethod(nameof(Trace.Begin0))!;
            private static readonly MethodInfo Begin1 = typeof(Trace).GetMethod(nameof(Trace.Begin1))!;
            private static readonly MethodInfo Begin2 = typeof(Trace).GetMethod(nameof(Trace.Begin2))!;
            private static readonly MethodInfo Begin3 = typeof(Trace).GetMethod(nameof(Trace.Begin3))!;
            private static readonly MethodInfo BeginN = typeof(Trace).GetMethod(nameof(Trace.BeginN))!;
            private static readonly MethodInfo Enter0 = typeof(Trace).GetMethod(nameof(Trace.Enter0))!;
            private static readonly MethodInfo Enter1 = typeof(Trace).GetMethod(nameof(Trace.Enter1))!;
            private static readonly MethodInfo Enter2 = typeof(Trace).GetMethod(nameof(Trace.Enter2))!;
            private static readonly MethodInfo EnterN = typeof(Trace).GetMethod(nameof(Trace.EnterN))!;
            private static readonly MethodInfo Exit = typeof(Trace).GetMethod(nameof(Trace.Exit))!;

            private readonly ParameterExpression _frame = Expression.Parameter(typeof(object[]), "frame");
            private readonly ParameterExpression _trace = Expression.Parameter(typeof(Trace), "trace");
            private readonly List<Step> _steps = new List<Step>();
            private int _valueSlots;
            private int _itemSlots;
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
                return new TracedExpression(lambda.Compile(), _steps.ToArray(), _valueSlots, _itemSlots);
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

                var noted = new Expression[rewritten.Length];
                for (var i = 0; i < rewritten.Length; i++)
                {
                    noted[i] = HasValue(step.Operands[i]) || rewritten[i] is ConstantExpression ? rewritten[i] : Expression.Constant(null);
                }

                body.Add(Note(step, noted));
                body.Add(rebuild(rewritten));
                return Expression.Block(node.Type, variables, body);
            }

            private Expression RewriteLambda(LambdaExpression node, Step? caller)
            {
                var offset = _itemSlots;
                _itemSlots += node.Parameters.Count;
                var info = _lambda = new LambdaInfo(offset, node.Parameters, caller, _lambda);
                var body = Rewrite(node.Body);
                _lambda = info.Parent;

                var previous = Expression.Variable(typeof(int));
                Expression enterCall;
                switch (node.Parameters.Count)
                {
                    case 0:
                        enterCall = Expression.Call(_trace, Enter0);
                        break;
                    case 1:
                        enterCall = Expression.Call(_trace, Enter1, Expression.Constant(offset), BoxOne(node.Parameters[0]));
                        break;
                    case 2:
                        enterCall = Expression.Call(_trace, Enter2, Expression.Constant(offset), BoxOne(node.Parameters[0]), BoxOne(node.Parameters[1]));
                        break;
                    default:
                        enterCall = Expression.Call(_trace, EnterN, Expression.Constant(offset), Box(node.Parameters));
                        break;
                }

                var enter = Expression.Assign(previous, enterCall);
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
                var offset = _valueSlots;
                _valueSlots += operands.Length;
                var step = new Step(_steps.Count, offset, node, operands, _lambda);
                _steps.Add(step);
                return step;
            }

            private Expression Note(Step step, params Expression[] values)
            {
                switch (values.Length)
                {
                    case 0:
                        return Expression.Call(_trace, Begin0, Expression.Constant(step.Id));
                    case 1:
                        return Expression.Call(_trace, Begin1, Expression.Constant(step.Id), Expression.Constant(step.Offset), BoxOne(values[0]));
                    case 2:
                        return Expression.Call(_trace, Begin2, Expression.Constant(step.Id), Expression.Constant(step.Offset), BoxOne(values[0]), BoxOne(values[1]));
                    case 3:
                        return Expression.Call(_trace, Begin3, Expression.Constant(step.Id), Expression.Constant(step.Offset), BoxOne(values[0]), BoxOne(values[1]), BoxOne(values[2]));
                    default:
                        return Expression.Call(_trace, BeginN, Expression.Constant(step.Id), Expression.Constant(step.Offset), Box(values));
                }
            }

            private static Expression BoxOne(Expression value) =>
                value.Type == typeof(object) ? value : Expression.Convert(value, typeof(object));

            private static Expression Box(IEnumerable<Expression> values) =>
                Expression.NewArrayInit(typeof(object), values.Select(BoxOne));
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
