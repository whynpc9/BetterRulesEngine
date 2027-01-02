using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace BetterRulesEngine
{
    /// <summary>A named value and its position in the frame (the object array holding all values of one execution).</summary>
    internal sealed class Slot
    {
        public Slot(string name, Type type, int index)
        {
            Index = index;
            Parameter = Expression.Parameter(type, name);
        }

        public int Index { get; }
        public ParameterExpression Parameter { get; }
        public string Name => Parameter.Name!;
        public Type Type => Parameter.Type;
    }

    /// <summary>
    /// Compiles expressions to delegates that read their inputs from a frame.
    /// <para>
    /// Nested lambdas such as <c>items.Any(i => ...)</c> get special treatment: LINQ's own compiler creates a new
    /// DynamicMethod delegate for them on every evaluation, which can cost more than the rest of the rule. They are
    /// compiled once here and, when they use outer values, bound to them through a plain C# closure.
    /// </para>
    /// </summary>
    internal sealed class FrameLambda : ExpressionVisitor
    {
        private static readonly MethodInfo Bind1 = GetMethod(nameof(BindFrame));
        private static readonly MethodInfo BindOuterMethod = GetMethod(nameof(BindOuter));
        private static readonly MethodInfo Bind2 = GetMethod(nameof(BindFrameAndOuter));

        private readonly ParameterExpression _frame = Expression.Parameter(typeof(object[]), "frame");
        private readonly IReadOnlyList<Slot> _slots;
        private readonly Func<LambdaExpression, Delegate> _compiler;

        private FrameLambda(IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler)
        {
            _slots = slots;
            _compiler = compiler;
        }

#if !NETSTANDARD2_0
        public static Func<object?[], T> Compile<T>(Expression body, IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler,
            FastCompiler.ShapeCache? shapes = null)
        {
            if (body.Type != typeof(T)) body = Expression.Convert(body, typeof(T));
            body = WhereMerger.Merge(body, slots);
            if (ReferenceEquals(compiler, RuleEngineOptions.DefaultCompiler) &&
                FastCompiler.TryCompile<T>(body, slots, shapes) is { } fast)
            {
                return fast;
            }
            var builder = new FrameLambda(slots, compiler);
            var lambda = Expression.Lambda<Func<object?[], T>>(builder.Rewrite(body), builder._frame);
            return (Func<object?[], T>)compiler(lambda);
        }
#else
        public static Func<object?[], T> Compile<T>(Expression body, IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler)
        {
            if (body.Type != typeof(T)) body = Expression.Convert(body, typeof(T));
            body = WhereMerger.Merge(body, slots);
            var builder = new FrameLambda(slots, compiler);
            var lambda = Expression.Lambda<Func<object?[], T>>(builder.Rewrite(body), builder._frame);
            return (Func<object?[], T>)compiler(lambda);
        }
#endif

        public static TDelegate CompileTyped<TDelegate, TResult>(Expression body, IReadOnlyList<Slot> slots,
            ParameterExpression[] parameters, Func<LambdaExpression, Delegate> compiler) where TDelegate : Delegate
        {
            if (body.Type != typeof(TResult)) body = Expression.Convert(body, typeof(TResult));
            body = WhereMerger.Merge(body, slots);
#if !NETSTANDARD2_0
            if (ReferenceEquals(compiler, RuleEngineOptions.DefaultCompiler) &&
                FastCompiler.TryCompileTyped<TDelegate, TResult>(body, slots) is { } fast)
            {
                return fast;
            }
#endif
            if (!FreeVariables.Of(body).HasAssignment)
            {
                // Each predicate must see the original argument, even if an enclosing call
                // mutated its own copy. Introduce these locals before hoisting the lambdas.
                foreach (var parameter in parameters)
                {
                    if (IsMutableValueType(parameter.Type)) body = new InputCopies(parameter).Rewrite(body);
                }
                body = new FrameLambda(Array.Empty<Slot>(), compiler).Visit(body)!;
            }
            return (TDelegate)compiler(Expression.Lambda<TDelegate>(body, parameters));
        }

        private sealed class InputCopies : ExpressionVisitor
        {
            private readonly ParameterExpression _input;
            private ParameterExpression? _local;

            public InputCopies(ParameterExpression input) => _input = input;

            public Expression Rewrite(Expression body)
            {
                var enclosing = _local;
                _local = null;
                var result = Visit(body)!;
                if (_local != null)
                {
                    result = Expression.Block(new[] { _local }, Expression.Assign(_local, _input), result);
                }
                _local = enclosing;
                return result;
            }

            protected override Expression VisitParameter(ParameterExpression node) =>
                node == _input ? _local ??= Expression.Variable(node.Type, node.Name) : node;

            protected override Expression VisitLambda<T>(Expression<T> node) =>
                node.Parameters.Contains(_input) ? node : node.Update(Rewrite(node.Body), node.Parameters);

            protected override Expression VisitBlock(BlockExpression node) =>
                node.Variables.Contains(_input) ? node : base.VisitBlock(node);

            protected override Expression VisitUnary(UnaryExpression node) =>
                node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node);
        }

        /// <summary>Compiles params that may refer to earlier ones, storing each value in its slot in order.</summary>
        public static Action<object?[]> CompileAssignments(
            IReadOnlyList<(Slot Slot, Expression Value)> assignments, IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler,
            int progressIndex = -1, int madeBefore = 0)
        {
            assignments = assignments.Select(a => (a.Slot, WhereMerger.Merge(a.Value, slots))).ToList();
#if !NETSTANDARD2_0
            if (ReferenceEquals(compiler, RuleEngineOptions.DefaultCompiler) &&
                FastCompiler.TryCompileAssignments(assignments, slots, progressIndex, madeBefore) is { } fast)
            {
                return fast;
            }
#endif
            // If progressIndex is not negative, that element of the frame counts the assignments made so far, madeBefore included.
            var builder = new FrameLambda(slots, compiler);
            var steps = assignments.SelectMany((a, i) =>
            {
                var assign = (Expression)Expression.Assign(
                    Expression.ArrayAccess(builder._frame, Expression.Constant(a.Slot.Index)),
                    Expression.Convert(builder.Rewrite(a.Value), typeof(object)));
                return progressIndex < 0
                    ? new[] { assign }
                    : new[] { assign, Expression.Assign(Expression.ArrayAccess(builder._frame, Expression.Constant(progressIndex)), Expression.Constant(madeBefore + i + 1, typeof(object))) };
            });
            var lambda = Expression.Lambda<Action<object?[]>>(Expression.Block(typeof(void), steps), builder._frame);
            return (Action<object?[]>)compiler(lambda);
        }

        internal static Delegate CompileHoisted(LambdaExpression node, IReadOnlyList<Slot> slots, ParameterExpression? outer)
        {
            var builder = new FrameLambda(slots, RuleEngineOptions.DefaultCompiler);
            var item = node.Parameters[0];
            if (outer == null)
            {
                var type = typeof(Func<,,>).MakeGenericType(typeof(object[]), item.Type, node.ReturnType);
                var body = builder.Rewrite(node.Body);
                return Expression.Lambda(type, body, builder._frame, item).Compile();
            }
            else
            {
                var type = typeof(Func<,,,>).MakeGenericType(typeof(object[]), outer.Type, item.Type, node.ReturnType);
                var body = builder.Rewrite(node.Body);
                return Expression.Lambda(type, body, builder._frame, outer, item).Compile();
            }
        }

        /// <summary>Hoists nested lambdas, then loads the slots the remaining expression uses into typed variables.</summary>
        private Expression Rewrite(Expression body)
        {
            if (!FreeVariables.Of(body).HasAssignment) body = Visit(body)!;
            var free = FreeVariables.Of(body).Free;
            var used = _slots.Where(s => free.Contains(s.Parameter)).ToList();
            if (used.Count == 0) return body;

            var steps = used
                .Select(s => (Expression)Expression.Assign(s.Parameter,
                    Expression.Convert(Expression.ArrayIndex(_frame, Expression.Constant(s.Index)), s.Type)))
                .Append(body);
            return Expression.Block(body.Type, used.Select(s => s.Parameter), steps);
        }

        protected override Expression VisitUnary(UnaryExpression node) =>
            node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node); // IQueryable needs the tree itself

        /// <summary>Calls such as <c>items.Any(i => ...)</c> go to <see cref="FrameLinq"/>, which needs no closure or enumerator object.</summary>
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!FrameLinq.Replaces(node) || !(Hoist((LambdaExpression)node.Arguments[1]) is { } hoisted)) return base.VisitMethodCall(node);
            var source = Visit(node.Arguments[0])!;
            var function = Expression.Constant(hoisted.Function, hoisted.Type);
            var item = node.Method.GetGenericArguments()[0];
            var name = node.Method.Name;
            if (!hoisted.UsesFrame)
            {
                return hoisted.Outer == null
                    ? Expression.Call(FrameLinq.Get(name, 2).MakeGenericMethod(item), source, function)
                    : Expression.Call(FrameLinq.GetOuterOnly(name).MakeGenericMethod(hoisted.Outer.Type, item), source, function, hoisted.Outer);
            }

            return hoisted.Outer == null
                ? Expression.Call(FrameLinq.Get(name, 3).MakeGenericMethod(item), source, function, _frame)
                : Expression.Call(FrameLinq.Get(name, 4).MakeGenericMethod(hoisted.Outer.Type, item), source, function, _frame, hoisted.Outer);
        }

        protected override Expression VisitLambda<TDelegate>(Expression<TDelegate> node)
        {
            if (!(Hoist(node) is { } hoisted)) return base.VisitLambda(node);
            var function = Expression.Constant(hoisted.Function, hoisted.Type);
            var item = node.Parameters[0].Type;
            if (!hoisted.UsesFrame)
            {
                return hoisted.Outer == null
                    ? (Expression)function
                    : Expression.Call(BindOuterMethod.MakeGenericMethod(hoisted.Outer.Type, item, node.ReturnType), function, hoisted.Outer);
            }

            return hoisted.Outer == null
                ? Expression.Call(Bind1.MakeGenericMethod(item, node.ReturnType), function, _frame)
                : Expression.Call(Bind2.MakeGenericMethod(hoisted.Outer.Type, item, node.ReturnType), function, _frame, hoisted.Outer);
        }

        /// <summary>
        /// Compiles a nested lambda to a function that takes the outer values it uses before its own parameter: nothing,
        /// the frame, one variable of an enclosing lambda, or the frame and one variable. Returns null if it needs more.
        /// </summary>
        private Hoisted? Hoist(LambdaExpression node)
        {
            if (!node.Type.IsGenericType || node.Type.GetGenericTypeDefinition() != typeof(Func<,>)) return null;

            var vars = FreeVariables.Of(node);
            var free = vars.Free;
            var outer = free.Where(p => _slots.All(s => s.Parameter != p)).ToList();
            var usesFrame = free.Count > outer.Count;
            var item = node.Parameters[0];
            var result = node.ReturnType;

            if (free.Count == 0)
            {
                return new Hoisted(_compiler(Expression.Lambda(node.Type, Visit(node.Body)!, item)), node.Type, false, null);
            }

            if (outer.Count == 0)
            {
                if (free.Count == 1 && !vars.HasNestedLambda)
                {
                    var single = free.First();
                    // Hoist a single reference or nullable slot before the loop so each iteration skips frame indexing and casting.
                    // Non-nullable value types stay inside Rewrite so an empty source never unboxes a null frame slot.
                    // Nested lambdas stay on _frame so inner lambdas still hoist with FrameLinq(_frame, outer) instead of losing _frame.
                    if ((!single.Type.IsValueType || Nullable.GetUnderlyingType(single.Type) != null) && !IsMutableValueType(single.Type))
                    {
                        var outerType = typeof(Func<,,>).MakeGenericType(single.Type, item.Type, result);
                        return new Hoisted(_compiler(Expression.Lambda(outerType, Visit(node.Body)!, single, item)), outerType, false, single);
                    }
                }

                var type = typeof(Func<,,>).MakeGenericType(typeof(object[]), item.Type, result);
                return new Hoisted(_compiler(Expression.Lambda(type, Rewrite(node.Body), _frame, item)), type, true, null);
            }

            if (outer.Count == 1)
            {
                if (!usesFrame)
                {
                    var type = typeof(Func<,,>).MakeGenericType(outer[0].Type, item.Type, result);
                    return new Hoisted(_compiler(Expression.Lambda(type, Visit(node.Body)!, outer[0], item)), type, false, outer[0]);
                }

                var frameType = typeof(Func<,,,>).MakeGenericType(typeof(object[]), outer[0].Type, item.Type, result);
                return new Hoisted(_compiler(Expression.Lambda(frameType, Rewrite(node.Body), _frame, outer[0], item)), frameType, true, outer[0]);
            }

            return null;
        }

        private sealed class Hoisted
        {
            public Hoisted(Delegate function, Type type, bool usesFrame, ParameterExpression? outer)
            {
                Function = function;
                Type = type;
                UsesFrame = usesFrame;
                Outer = outer;
            }

            public Delegate Function { get; }
            public Type Type { get; }
            public bool UsesFrame { get; }
            public ParameterExpression? Outer { get; }
        }

        /// <summary>Whether a method of the type may change it, so that each lambda needs a copy of its own.</summary>
        internal static bool IsMutableValueType(Type type)
        {
            if (!type.IsValueType) return false;
            if (Nullable.GetUnderlyingType(type) is { } underlying) type = underlying;
            return !(type.IsPrimitive || type.IsEnum ||
                type == typeof(decimal) || type == typeof(DateTime) ||
                type == typeof(DateTimeOffset) || type == typeof(TimeSpan) ||
                type == typeof(Guid));
        }

        private static MethodInfo GetMethod(string name) =>
            typeof(FrameLambda).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        private static Func<T, TResult> BindFrame<T, TResult>(Func<object?[], T, TResult> function, object?[] frame) =>
            item => function(frame, item);

        private static Func<T, TResult> BindOuter<TOuter, T, TResult>(Func<TOuter, T, TResult> function, TOuter outer) =>
            item => function(outer, item);

        private static Func<T, TResult> BindFrameAndOuter<TOuter, T, TResult>(
            Func<object?[], TOuter, T, TResult> function, object?[] frame, TOuter outer) =>
            item => function(frame, outer, item);

        internal sealed class FreeVariables : ExpressionVisitor
        {
            private readonly HashSet<ParameterExpression> _bound = new HashSet<ParameterExpression>();
            private int _lambdaDepth;

            public HashSet<ParameterExpression> Free { get; } = new HashSet<ParameterExpression>();

            /// <summary>Capturing by value is only safe if nothing is reassigned. Only custom languages can do so.</summary>
            public bool HasAssignment { get; private set; }

            /// <summary>True when a lambda contains a nested lambda inside its body.</summary>
            public bool HasNestedLambda { get; private set; }

            public static FreeVariables Of(Expression expression)
            {
                var visitor = new FreeVariables();
                visitor.Visit(expression);
                return visitor;
            }

            public override Expression? Visit(Expression? node)
            {
                if (node != null && IsAssignment(node.NodeType)) HasAssignment = true;
                return base.Visit(node);
            }

            internal static bool IsAssignment(ExpressionType type)
            {
                switch (type)
                {
                    case ExpressionType.Assign:
                    case ExpressionType.AddAssign:
                    case ExpressionType.AndAssign:
                    case ExpressionType.DivideAssign:
                    case ExpressionType.ExclusiveOrAssign:
                    case ExpressionType.LeftShiftAssign:
                    case ExpressionType.ModuloAssign:
                    case ExpressionType.MultiplyAssign:
                    case ExpressionType.OrAssign:
                    case ExpressionType.PowerAssign:
                    case ExpressionType.RightShiftAssign:
                    case ExpressionType.SubtractAssign:
                    case ExpressionType.AddAssignChecked:
                    case ExpressionType.MultiplyAssignChecked:
                    case ExpressionType.SubtractAssignChecked:
                    case ExpressionType.PreIncrementAssign:
                    case ExpressionType.PreDecrementAssign:
                    case ExpressionType.PostIncrementAssign:
                    case ExpressionType.PostDecrementAssign:
                        return true;
                    default:
                        return false;
                }
            }

            protected override Expression VisitParameter(ParameterExpression node)
            {
                if (!_bound.Contains(node)) Free.Add(node);
                return node;
            }

            protected override Expression VisitLambda<T>(Expression<T> node)
            {
                if (_lambdaDepth > 0) HasNestedLambda = true;
                _lambdaDepth++;
                var added = node.Parameters.Where(_bound.Add).ToList();
                Visit(node.Body);
                _bound.ExceptWith(added);
                _lambdaDepth--;
                return node;
            }

            protected override Expression VisitBlock(BlockExpression node)
            {
                var added = node.Variables.Where(_bound.Add).ToList();
                foreach (var expression in node.Expressions) Visit(expression);
                _bound.ExceptWith(added);
                return node;
            }
        }
    }
}
