using System;
using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Keeps expressions from using reflection, unless <see cref="RuleEngineOptions.AllowReflection"/> is set. From
    /// <c>order.GetType()</c> they could otherwise reach every type that is loaded, and call its methods. Only the names of
    /// a type or member can be read.
    /// </summary>
    internal sealed class ReflectionGuard : ChainVisitor
    {
        private static readonly MethodInfo CheckMethod = typeof(ReflectionGuard).GetMethod(nameof(Check), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly ConditionalWeakTable<Type, BoxedBool> ReflectionCache = new ConditionalWeakTable<Type, BoxedBool>();
        private static readonly BoxedBool BoxTrue = new BoxedBool(true);
        private static readonly BoxedBool BoxFalse = new BoxedBool(false);

        private readonly string _text;

        private ReflectionGuard(string text) => _text = text;

        /// <summary>Returns the expression to use, in which members that are only looked up at execution are checked then.</summary>
        /// <exception cref="ExpressionParseException">The expression uses reflection.</exception>
        public static Expression Apply(Expression body, string text) => new ReflectionGuard(text).Visit(body)!;

        protected override Expression VisitMember(MemberExpression node)
        {
            if (IsReflection(node.Expression?.Type ?? node.Member.DeclaringType) && !IsName(node.Member.Name)) throw Error(node.Member.Name);
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if ((IsReflection(node.Object?.Type) || IsReflection(node.Method.DeclaringType)) && !IsHarmless(node.Method))
            {
                var name = node.Method.Name;
                var isGetter = node.Method.IsSpecialName && name.StartsWith("get_", StringComparison.Ordinal);
                if (isGetter) name = name.Substring(4);
                if (!isGetter || !IsName(name)) throw Error(name);
            }

            return base.VisitMethodCall(node);
        }

        /// <summary>A member of an untyped value, as in <c>object(order.GetType()).Assembly</c>.</summary>
        protected override Expression VisitDynamicMember(DynamicExpression node)
        {
            var visited = (DynamicExpression)base.VisitDynamicMember(node);
            return visited.Binder is GetMemberBinder binder && !(binder is GuardedBinder) && !IsName(binder.Name)
                ? Expression.MakeDynamic(visited.DelegateType, new GuardedBinder(binder), visited.Arguments)
                : visited;
        }

        /// <summary>Equals, GetHashCode, ToString and the GetType without arguments. Type has an overload of Equals.</summary>
        private static bool IsHarmless(MethodInfo method) =>
            method.GetBaseDefinition().DeclaringType == typeof(object) || method.Name == nameof(Equals);

        private static bool IsName(string member) =>
            string.Equals(member, nameof(Type.Name), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(member, nameof(Type.FullName), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(member, nameof(Type.Namespace), StringComparison.OrdinalIgnoreCase);

        // Type is a MemberInfo.
        private static bool IsReflection(Type? type)
        {
            if (type == null || type.IsPrimitive || type.IsEnum || type.IsArray ||
                type == typeof(string) || type == typeof(decimal) || type == typeof(object) ||
                type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid))
            {
                return false;
            }

            if (ReflectionCache.TryGetValue(type, out var cached)) return cached.Value;
            return ReflectionCache.GetValue(type, static t =>
                (typeof(ICustomAttributeProvider).IsAssignableFrom(t) || typeof(IReflect).IsAssignableFrom(t) ||
                 typeof(CustomAttributeData).IsAssignableFrom(t) || typeof(MethodBody).IsAssignableFrom(t) || t == typeof(AssemblyName) ||
                 t == typeof(RuntimeTypeHandle) || t == typeof(RuntimeMethodHandle) || t == typeof(RuntimeFieldHandle))
                    ? BoxTrue : BoxFalse).Value;
        }

        private static string GetMessage(string member) =>
            $"'{member}' cannot be used, as expressions have no access to reflection unless {nameof(RuleEngineOptions)}.{nameof(RuleEngineOptions.AllowReflection)} is set.";

        private ExpressionParseException Error(string member)
        {
            var matches = Regex.Matches(_text, $@"(?<!\w){Regex.Escape(member)}(?!\w)", RegexOptions.IgnoreCase);
            return new ExpressionParseException(GetMessage(member), matches.Count == 1 ? matches[0].Index : (int?)null);
        }

        /// <summary>Whether the value belongs to reflection and is not to be asked for this member.</summary>
        public static bool Rejects(object? value, string member) => value != null && IsReflection(value.GetType()) && !IsName(member);

        private static void Check(object? value, string member)
        {
            if (Rejects(value, member)) throw new InvalidOperationException(GetMessage(member));
        }

        private sealed class BoxedBool
        {
            public readonly bool Value;
            public BoxedBool(bool value) => Value = value;
        }

        /// <summary>Looks at the value before the actual binder reads its member. Dictionaries with that key do not get here.</summary>
        private sealed class GuardedBinder : GetMemberBinder
        {
            private readonly GetMemberBinder _binder;

            public GuardedBinder(GetMemberBinder binder) : base(binder.Name, binder.IgnoreCase) => _binder = binder;

            public override DynamicMetaObject FallbackGetMember(DynamicMetaObject target, DynamicMetaObject? errorSuggestion)
            {
                var result = _binder.FallbackGetMember(target, errorSuggestion);
                var check = Expression.Call(CheckMethod, Expression.Convert(target.Expression, typeof(object)), Expression.Constant(Name));
                return new DynamicMetaObject(Expression.Block(result.Expression.Type, check, result.Expression), result.Restrictions);
            }
        }
    }
}
