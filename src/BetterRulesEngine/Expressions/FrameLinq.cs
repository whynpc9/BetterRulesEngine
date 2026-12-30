using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>A hoisted lambda with the outer values it uses. As these are structs, a call allocates nothing.</summary>
    internal interface IPredicate<T>
    {
        bool Test(T item);
    }

    internal readonly struct PlainPredicate<T> : IPredicate<T>
    {
        private readonly Func<T, bool> _function;
        public PlainPredicate(Func<T, bool> function) => _function = function;
        public bool Test(T item) => _function(item);
    }

    internal readonly struct FramePredicate<T> : IPredicate<T>
    {
        private readonly Func<object?[], T, bool> _function;
        private readonly object?[] _frame;

        public FramePredicate(Func<object?[], T, bool> function, object?[] frame)
        {
            _function = function;
            _frame = frame;
        }

        public bool Test(T item) => _function(_frame, item);
    }

    internal readonly struct OuterPredicate<TOuter, T> : IPredicate<T>
    {
        private readonly Func<TOuter, T, bool> _function;
        private readonly TOuter _outer;

        public OuterPredicate(Func<TOuter, T, bool> function, TOuter outer)
        {
            _function = function;
            _outer = outer;
        }

        public bool Test(T item) => _function(_outer, item);
    }

    internal readonly struct FrameAndOuterPredicate<TOuter, T> : IPredicate<T>
    {
        private readonly Func<object?[], TOuter, T, bool> _function;
        private readonly object?[] _frame;
        private readonly TOuter _outer;

        public FrameAndOuterPredicate(Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer)
        {
            _function = function;
            _frame = frame;
            _outer = outer;
        }

        public bool Test(T item) => _function(_frame, _outer, item);
    }

    /// <summary>
    /// The LINQ methods conditions use most, with the same results and exceptions. Lists and arrays are read directly.
    /// Only an exact List, as a derived class may enumerate differently. Whether a list that is changed during the loop
    /// is noticed differs, as it does between versions of LINQ: here it is, in the loops of FastCompiler it mostly is not.
    /// </summary>
    internal static class FrameLinq
    {
        // The methods called by compiled expressions are not inlined, as that would make compiling each of them slower.
        private static readonly Dictionary<(string Name, int Parameters), MethodInfo> Methods =
            typeof(FrameLinq).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.IsGenericMethodDefinition && !m.Name.EndsWith("Outer", StringComparison.Ordinal))
                .ToDictionary(m => (m.Name, m.GetParameters().Length));

        private static readonly Dictionary<string, MethodInfo> OuterOnlyMethods =
            typeof(FrameLinq).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.IsGenericMethodDefinition && m.Name.EndsWith("Outer", StringComparison.Ordinal))
                .ToDictionary(m => m.Name.Substring(0, m.Name.Length - 5));

        /// <summary>Whether the call has the form <c>Enumerable.Any(source, item => ...)</c> and a method here can replace it.</summary>
        public static bool Replaces(MethodCallExpression call) => call.Method.DeclaringType == typeof(Enumerable) &&
            call.Arguments.Count == 2 && call.Arguments[1] is LambdaExpression && Methods.ContainsKey((call.Method.Name, 2));

        /// <summary>The method that takes the source, the function and the outer values the function needs.</summary>
        public static MethodInfo Get(string name, int parameters) => Methods[(name, parameters)];

        public static MethodInfo GetOuterOnly(string name) => OuterOnlyMethods[name];

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowSourceNull() => throw new ArgumentNullException("source");

        /// <summary>
        /// Lazy fallback used when an inlined loop receives a non-List source
        /// (e.g. a subclass of List&lt;T&gt; or another IEnumerable&lt;T&gt;). Never compiles unless actually hit at runtime.
        /// </summary>
        internal sealed class LazyFallback
        {
            private readonly LambdaExpression _predicate;
            private readonly IReadOnlyList<Slot> _slots;
            private readonly ParameterExpression? _outer;
            private Delegate? _compiled;

            public LazyFallback(LambdaExpression predicate, IReadOnlyList<Slot> slots, ParameterExpression? outer = null)
            {
                _predicate = predicate;
                _slots = slots;
                _outer = outer;
            }

            private Delegate GetCompiled() =>
                _compiled ??= FrameLambda.CompileHoisted(_predicate, _slots, _outer);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool Any<T>(IEnumerable<T> source, object?[] frame) =>
                FrameLinq.Any(source, (Func<object?[], T, bool>)GetCompiled(), frame);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool All<T>(IEnumerable<T> source, object?[] frame) =>
                FrameLinq.All(source, (Func<object?[], T, bool>)GetCompiled(), frame);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Count<T>(IEnumerable<T> source, object?[] frame) =>
                FrameLinq.Count(source, (Func<object?[], T, bool>)GetCompiled(), frame);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool AnyOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                FrameLinq.Any(source, (Func<object?[], TOuter, T, bool>)GetCompiled(), frame, outer);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool AllOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                FrameLinq.All(source, (Func<object?[], TOuter, T, bool>)GetCompiled(), frame, outer);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int CountOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                FrameLinq.Count(source, (Func<object?[], TOuter, T, bool>)GetCompiled(), frame, outer);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TValue Sum<T, TValue>(IEnumerable<T> source, object?[] frame)
            {
                var function = (Func<object?[], T, TValue>)GetCompiled();
                return Sum<T, TValue>(source, item => function(frame, item));
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TValue SumOuter<TOuter, T, TValue>(IEnumerable<T> source, object?[] frame, TOuter outer)
            {
                var function = (Func<object?[], TOuter, T, TValue>)GetCompiled();
                return Sum<T, TValue>(source, item => function(frame, outer, item));
            }

            private static TValue Sum<T, TValue>(IEnumerable<T> source, Func<T, TValue> function)
            {
                switch ((object)function)
                {
                    case Func<T, int> f: return (TValue)(object)source.Sum(f);
                    case Func<T, long> f: return (TValue)(object)source.Sum(f);
                    case Func<T, float> f: return (TValue)(object)source.Sum(f);
                    case Func<T, double> f: return (TValue)(object)source.Sum(f);
                    case Func<T, decimal> f: return (TValue)(object)source.Sum(f);
                    case Func<T, int?> f: return (TValue)(object)source.Sum(f)!;
                    case Func<T, long?> f: return (TValue)(object)source.Sum(f)!;
                    case Func<T, float?> f: return (TValue)(object)source.Sum(f)!;
                    case Func<T, double?> f: return (TValue)(object)source.Sum(f)!;
                    case Func<T, decimal?> f: return (TValue)(object)source.Sum(f)!;
                    default: throw new NotSupportedException($"Cannot sum {typeof(TValue)}.");
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Any<T>(IEnumerable<T> source, Func<T, bool> function) =>
            RunAny(source, new PlainPredicate<T>(function));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Any<T>(IEnumerable<T> source, Func<object?[], T, bool> function, object?[] frame) =>
            RunAny(source, new FramePredicate<T>(function, frame));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool AnyOuter<TOuter, T>(IEnumerable<T> source, Func<TOuter, T, bool> function, TOuter outer) =>
            RunAny(source, new OuterPredicate<TOuter, T>(function, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Any<TOuter, T>(IEnumerable<T> source, Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer) =>
            RunAny(source, new FrameAndOuterPredicate<TOuter, T>(function, frame, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool All<T>(IEnumerable<T> source, Func<T, bool> function) =>
            RunAll(source, new PlainPredicate<T>(function));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool All<T>(IEnumerable<T> source, Func<object?[], T, bool> function, object?[] frame) =>
            RunAll(source, new FramePredicate<T>(function, frame));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool AllOuter<TOuter, T>(IEnumerable<T> source, Func<TOuter, T, bool> function, TOuter outer) =>
            RunAll(source, new OuterPredicate<TOuter, T>(function, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool All<TOuter, T>(IEnumerable<T> source, Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer) =>
            RunAll(source, new FrameAndOuterPredicate<TOuter, T>(function, frame, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Count<T>(IEnumerable<T> source, Func<T, bool> function) =>
            RunCount(source, new PlainPredicate<T>(function));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Count<T>(IEnumerable<T> source, Func<object?[], T, bool> function, object?[] frame) =>
            RunCount(source, new FramePredicate<T>(function, frame));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CountOuter<TOuter, T>(IEnumerable<T> source, Func<TOuter, T, bool> function, TOuter outer) =>
            RunCount(source, new OuterPredicate<TOuter, T>(function, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Count<TOuter, T>(IEnumerable<T> source, Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer) =>
            RunCount(source, new FrameAndOuterPredicate<TOuter, T>(function, frame, outer));

        private static bool RunAny<T, TPredicate>(IEnumerable<T> source, TPredicate predicate) where TPredicate : struct, IPredicate<T>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    if (predicate.Test(item)) return true;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    if (predicate.Test(item)) return true;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    if (predicate.Test(item)) return true;
                }
            }

            return false;
        }

        private static bool RunAll<T, TPredicate>(IEnumerable<T> source, TPredicate predicate) where TPredicate : struct, IPredicate<T> =>
            !RunAny<T, Not<T, TPredicate>>(source, new Not<T, TPredicate>(predicate));

        private static int RunCount<T, TPredicate>(IEnumerable<T> source, TPredicate predicate) where TPredicate : struct, IPredicate<T>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var count = 0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    if (predicate.Test(item)) count++;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    if (predicate.Test(item)) count++;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    if (predicate.Test(item)) checked { count++; }
                }
            }

            return count;
        }

        private readonly struct Not<T, TPredicate> : IPredicate<T> where TPredicate : struct, IPredicate<T>
        {
            private readonly TPredicate _predicate;
            public Not(TPredicate predicate) => _predicate = predicate;
            public bool Test(T item) => !_predicate.Test(item);
        }
    }
}
