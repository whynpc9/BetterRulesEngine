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
        private static readonly MethodInfo Bind2 = GetMethod(nameof(BindFrameAndOuter));

        private readonly ParameterExpression _frame = Expression.Parameter(typeof(object[]), "frame");
        private readonly IReadOnlyList<Slot> _slots;
        private readonly Func<LambdaExpression, Delegate> _compiler;

        private FrameLambda(IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler)
        {
            _slots = slots;
            _compiler = compiler;
        }

        public static Func<object?[], T> Compile<T>(Expression body, IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler)
        {
            if (body.Type != typeof(T)) body = Expression.Convert(body, typeof(T));
            var builder = new FrameLambda(slots, compiler);
            var lambda = Expression.Lambda<Func<object?[], T>>(builder.Rewrite(body), builder._frame);
            return (Func<object?[], T>)compiler(lambda);
        }

        /// <summary>Compiles params that may refer to earlier ones, storing each value in its slot in order.</summary>
        public static Action<object?[]> CompileAssignments(
            IReadOnlyList<(Slot Slot, Expression Value)> assignments, IReadOnlyList<Slot> slots, Func<LambdaExpression, Delegate> compiler)
        {
            var builder = new FrameLambda(slots, compiler);
            var steps = assignments.Select(a => (Expression)Expression.Assign(
                Expression.ArrayAccess(builder._frame, Expression.Constant(a.Slot.Index)),
                Expression.Convert(builder.Rewrite(a.Value), typeof(object))));
            var lambda = Expression.Lambda<Action<object?[]>>(Expression.Block(typeof(void), steps), builder._frame);
            return (Action<object?[]>)compiler(lambda);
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

        protected override Expression VisitLambda<TDelegate>(Expression<TDelegate> node)
        {
            if (!node.Type.IsGenericType || node.Type.GetGenericTypeDefinition() != typeof(Func<,>))
            {
                return base.VisitLambda(node);
            }

            var free = FreeVariables.Of(node).Free;
            var outer = free.Where(p => _slots.All(s => s.Parameter != p)).ToList();
            var item = node.Parameters[0];
            var result = node.ReturnType;

            if (free.Count == 0)
            {
                return Expression.Constant(_compiler(Expression.Lambda(node.Type, Visit(node.Body)!, item)), node.Type);
            }

            if (outer.Count == 0)
            {
                var type = typeof(Func<,,>).MakeGenericType(typeof(object[]), item.Type, result);
                var function = _compiler(Expression.Lambda(type, Rewrite(node.Body), _frame, item));
                return Expression.Call(Bind1.MakeGenericMethod(item.Type, result), Expression.Constant(function, type), _frame);
            }

            if (outer.Count == 1)
            {
                var type = typeof(Func<,,,>).MakeGenericType(typeof(object[]), outer[0].Type, item.Type, result);
                var function = _compiler(Expression.Lambda(type, Rewrite(node.Body), _frame, outer[0], item));
                return Expression.Call(Bind2.MakeGenericMethod(outer[0].Type, item.Type, result),
                    Expression.Constant(function, type), _frame, outer[0]);
            }

            return base.VisitLambda(node);
        }

        private static MethodInfo GetMethod(string name) =>
            typeof(FrameLambda).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        private static Func<T, TResult> BindFrame<T, TResult>(Func<object?[], T, TResult> function, object?[] frame) =>
            item => function(frame, item);

        private static Func<T, TResult> BindFrameAndOuter<TOuter, T, TResult>(
            Func<object?[], TOuter, T, TResult> function, object?[] frame, TOuter outer) =>
            item => function(frame, outer, item);

        private sealed class FreeVariables : ExpressionVisitor
        {
            private readonly HashSet<ParameterExpression> _bound = new HashSet<ParameterExpression>();

            public HashSet<ParameterExpression> Free { get; } = new HashSet<ParameterExpression>();

            /// <summary>Capturing by value is only safe if nothing is reassigned. Only custom languages can do so.</summary>
            public bool HasAssignment { get; private set; }

            public static FreeVariables Of(Expression expression)
            {
                var visitor = new FreeVariables();
                visitor.Visit(expression);
                return visitor;
            }

            public override Expression? Visit(Expression? node)
            {
                if (node != null && (node is BinaryExpression || node is UnaryExpression) &&
                    node.NodeType.ToString().EndsWith("Assign", StringComparison.Ordinal)) HasAssignment = true;
                return base.Visit(node);
            }

            protected override Expression VisitParameter(ParameterExpression node)
            {
                if (!_bound.Contains(node)) Free.Add(node);
                return node;
            }

            protected override Expression VisitLambda<T>(Expression<T> node)
            {
                var added = node.Parameters.Where(_bound.Add).ToList();
                Visit(node.Body);
                _bound.ExceptWith(added);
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
