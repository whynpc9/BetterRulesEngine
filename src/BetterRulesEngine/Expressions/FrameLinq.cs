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

    internal interface ISelector<T, TResult>
    {
        TResult Select(T item);
    }

    internal readonly struct FrameSelector<T, TResult> : ISelector<T, TResult>
    {
        private readonly Func<object?[], T, TResult> _function;
        private readonly object?[] _frame;

        public FrameSelector(Func<object?[], T, TResult> function, object?[] frame)
        {
            _function = function;
            _frame = frame;
        }

        public TResult Select(T item) => _function(_frame, item);
    }

    internal readonly struct FrameAndOuterSelector<TOuter, T, TResult> : ISelector<T, TResult>
    {
        private readonly Func<object?[], TOuter, T, TResult> _function;
        private readonly object?[] _frame;
        private readonly TOuter _outer;

        public FrameAndOuterSelector(Func<object?[], TOuter, T, TResult> function, object?[] frame, TOuter outer)
        {
            _function = function;
            _frame = frame;
            _outer = outer;
        }

        public TResult Select(T item) => _function(_frame, _outer, item);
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
            private volatile Delegate? _compiled;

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
            public int SumInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumInt(source, new FrameSelector<T, int>((Func<object?[], T, int>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long SumLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumLong(source, new FrameSelector<T, long>((Func<object?[], T, long>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float SumFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumFloat(source, new FrameSelector<T, float>((Func<object?[], T, float>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double SumDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumDouble(source, new FrameSelector<T, double>((Func<object?[], T, double>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal SumDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumDecimal(source, new FrameSelector<T, decimal>((Func<object?[], T, decimal>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? SumNullableInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumNullableInt(source, new FrameSelector<T, int?>((Func<object?[], T, int?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? SumNullableLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumNullableLong(source, new FrameSelector<T, long?>((Func<object?[], T, long?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? SumNullableFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumNullableFloat(source, new FrameSelector<T, float?>((Func<object?[], T, float?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? SumNullableDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumNullableDouble(source, new FrameSelector<T, double?>((Func<object?[], T, double?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? SumNullableDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunSumNullableDecimal(source, new FrameSelector<T, decimal?>((Func<object?[], T, decimal?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int SumIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumInt(source, new FrameAndOuterSelector<TOuter, T, int>((Func<object?[], TOuter, T, int>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long SumLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumLong(source, new FrameAndOuterSelector<TOuter, T, long>((Func<object?[], TOuter, T, long>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float SumFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumFloat(source, new FrameAndOuterSelector<TOuter, T, float>((Func<object?[], TOuter, T, float>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double SumDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumDouble(source, new FrameAndOuterSelector<TOuter, T, double>((Func<object?[], TOuter, T, double>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal SumDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal>((Func<object?[], TOuter, T, decimal>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? SumNullableIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumNullableInt(source, new FrameAndOuterSelector<TOuter, T, int?>((Func<object?[], TOuter, T, int?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? SumNullableLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumNullableLong(source, new FrameAndOuterSelector<TOuter, T, long?>((Func<object?[], TOuter, T, long?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? SumNullableFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumNullableFloat(source, new FrameAndOuterSelector<TOuter, T, float?>((Func<object?[], TOuter, T, float?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? SumNullableDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumNullableDouble(source, new FrameAndOuterSelector<TOuter, T, double?>((Func<object?[], TOuter, T, double?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? SumNullableDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunSumNullableDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal?>((Func<object?[], TOuter, T, decimal?>)GetCompiled(), frame, outer));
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

        private static int RunSumInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source) checked { sum += selector.Select(item); }
            }
            else if (source is T[] array)
            {
                foreach (var item in array) checked { sum += selector.Select(item); }
            }
            else
            {
                foreach (var item in source) checked { sum += selector.Select(item); }
            }

            return sum;
        }

        private static long RunSumLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0L;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source) checked { sum += selector.Select(item); }
            }
            else if (source is T[] array)
            {
                foreach (var item in array) checked { sum += selector.Select(item); }
            }
            else
            {
                foreach (var item in source) checked { sum += selector.Select(item); }
            }

            return sum;
        }

        private static float RunSumFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0.0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source) sum += selector.Select(item);
            }
            else if (source is T[] array)
            {
                foreach (var item in array) sum += selector.Select(item);
            }
            else
            {
                foreach (var item in source) sum += selector.Select(item);
            }

            return (float)sum;
        }

        private static double RunSumDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0.0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source) sum += selector.Select(item);
            }
            else if (source is T[] array)
            {
                foreach (var item in array) sum += selector.Select(item);
            }
            else
            {
                foreach (var item in source) sum += selector.Select(item);
            }

            return sum;
        }

        private static decimal RunSumDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0m;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source) sum += selector.Select(item);
            }
            else if (source is T[] array)
            {
                foreach (var item in array) sum += selector.Select(item);
            }
            else
            {
                foreach (var item in source) sum += selector.Select(item);
            }

            return sum;
        }

        private static int? RunSumNullableInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }

            return sum;
        }

        private static long? RunSumNullableLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0L;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) checked { sum += v.GetValueOrDefault(); }
                }
            }

            return sum;
        }

        private static float? RunSumNullableFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0.0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }

            return (float)sum;
        }

        private static double? RunSumNullableDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0.0;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }

            return sum;
        }

        private static decimal? RunSumNullableDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var sum = 0m;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (v.HasValue) sum += v.GetValueOrDefault();
                }
            }

            return sum;
        }

        private readonly struct Not<T, TPredicate> : IPredicate<T> where TPredicate : struct, IPredicate<T>
        {
            private readonly TPredicate _predicate;
            public Not(TPredicate predicate) => _predicate = predicate;
            public bool Test(T item) => !_predicate.Test(item);
        }
    }
}
