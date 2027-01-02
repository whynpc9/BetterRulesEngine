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

    internal readonly struct IdentitySelector<T> : ISelector<T, T>
    {
        public T Select(T item) => item;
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
            call.Arguments.Count == 2 && call.Arguments[1] is LambdaExpression lambda &&
            lambda.Parameters.Count == 1 && lambda.ReturnType == typeof(bool) &&
            Methods.ContainsKey((call.Method.Name, 2));

        /// <summary>The method that takes the source, the function and the outer values the function needs.</summary>
        public static MethodInfo Get(string name, int parameters) => Methods[(name, parameters)];

        public static MethodInfo GetOuterOnly(string name) => OuterOnlyMethods[name];

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowSourceNull() => throw new ArgumentNullException("source");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowNoElements() => throw new InvalidOperationException("Sequence contains no elements");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowNoMatch() => throw new InvalidOperationException("Sequence contains no matching element");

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
            public T First<T>(IEnumerable<T> source, object?[] frame) =>
                FrameLinq.First(source, (Func<object?[], T, bool>)GetCompiled(), frame);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T FirstOrDefault<T>(IEnumerable<T> source, object?[] frame) =>
                FrameLinq.FirstOrDefault(source, (Func<object?[], T, bool>)GetCompiled(), frame);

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
            public T FirstOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                FrameLinq.First(source, (Func<object?[], TOuter, T, bool>)GetCompiled(), frame, outer);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T FirstOrDefaultOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                FrameLinq.FirstOrDefault(source, (Func<object?[], TOuter, T, bool>)GetCompiled(), frame, outer);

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

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int MinInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinInt(source, new FrameSelector<T, int>((Func<object?[], T, int>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long MinLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinLong(source, new FrameSelector<T, long>((Func<object?[], T, long>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float MinFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinFloat(source, new FrameSelector<T, float>((Func<object?[], T, float>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double MinDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinDouble(source, new FrameSelector<T, double>((Func<object?[], T, double>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal MinDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinDecimal(source, new FrameSelector<T, decimal>((Func<object?[], T, decimal>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? MinNullableInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinNullableInt(source, new FrameSelector<T, int?>((Func<object?[], T, int?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? MinNullableLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinNullableLong(source, new FrameSelector<T, long?>((Func<object?[], T, long?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? MinNullableFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinNullableFloat(source, new FrameSelector<T, float?>((Func<object?[], T, float?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? MinNullableDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinNullableDouble(source, new FrameSelector<T, double?>((Func<object?[], T, double?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? MinNullableDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunMinNullableDecimal(source, new FrameSelector<T, decimal?>((Func<object?[], T, decimal?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TResult MinGeneric<T, TResult>(IEnumerable<T> source, object?[] frame) =>
                RunMinGeneric<T, TResult, FrameSelector<T, TResult>>(source, new FrameSelector<T, TResult>((Func<object?[], T, TResult>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int MinIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinInt(source, new FrameAndOuterSelector<TOuter, T, int>((Func<object?[], TOuter, T, int>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long MinLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinLong(source, new FrameAndOuterSelector<TOuter, T, long>((Func<object?[], TOuter, T, long>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float MinFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinFloat(source, new FrameAndOuterSelector<TOuter, T, float>((Func<object?[], TOuter, T, float>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double MinDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinDouble(source, new FrameAndOuterSelector<TOuter, T, double>((Func<object?[], TOuter, T, double>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal MinDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal>((Func<object?[], TOuter, T, decimal>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? MinNullableIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinNullableInt(source, new FrameAndOuterSelector<TOuter, T, int?>((Func<object?[], TOuter, T, int?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? MinNullableLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinNullableLong(source, new FrameAndOuterSelector<TOuter, T, long?>((Func<object?[], TOuter, T, long?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? MinNullableFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinNullableFloat(source, new FrameAndOuterSelector<TOuter, T, float?>((Func<object?[], TOuter, T, float?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? MinNullableDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinNullableDouble(source, new FrameAndOuterSelector<TOuter, T, double?>((Func<object?[], TOuter, T, double?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? MinNullableDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinNullableDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal?>((Func<object?[], TOuter, T, decimal?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TResult MinGenericOuter<TOuter, T, TResult>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMinGeneric<T, TResult, FrameAndOuterSelector<TOuter, T, TResult>>(source, new FrameAndOuterSelector<TOuter, T, TResult>((Func<object?[], TOuter, T, TResult>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int MaxInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxInt(source, new FrameSelector<T, int>((Func<object?[], T, int>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long MaxLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxLong(source, new FrameSelector<T, long>((Func<object?[], T, long>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float MaxFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxFloat(source, new FrameSelector<T, float>((Func<object?[], T, float>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double MaxDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxDouble(source, new FrameSelector<T, double>((Func<object?[], T, double>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal MaxDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxDecimal(source, new FrameSelector<T, decimal>((Func<object?[], T, decimal>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? MaxNullableInt<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxNullableInt(source, new FrameSelector<T, int?>((Func<object?[], T, int?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? MaxNullableLong<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxNullableLong(source, new FrameSelector<T, long?>((Func<object?[], T, long?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? MaxNullableFloat<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxNullableFloat(source, new FrameSelector<T, float?>((Func<object?[], T, float?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? MaxNullableDouble<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxNullableDouble(source, new FrameSelector<T, double?>((Func<object?[], T, double?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? MaxNullableDecimal<T>(IEnumerable<T> source, object?[] frame) =>
                RunMaxNullableDecimal(source, new FrameSelector<T, decimal?>((Func<object?[], T, decimal?>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TResult MaxGeneric<T, TResult>(IEnumerable<T> source, object?[] frame) =>
                RunMaxGeneric<T, TResult, FrameSelector<T, TResult>>(source, new FrameSelector<T, TResult>((Func<object?[], T, TResult>)GetCompiled(), frame));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int MaxIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxInt(source, new FrameAndOuterSelector<TOuter, T, int>((Func<object?[], TOuter, T, int>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long MaxLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxLong(source, new FrameAndOuterSelector<TOuter, T, long>((Func<object?[], TOuter, T, long>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float MaxFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxFloat(source, new FrameAndOuterSelector<TOuter, T, float>((Func<object?[], TOuter, T, float>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double MaxDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxDouble(source, new FrameAndOuterSelector<TOuter, T, double>((Func<object?[], TOuter, T, double>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal MaxDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal>((Func<object?[], TOuter, T, decimal>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int? MaxNullableIntOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxNullableInt(source, new FrameAndOuterSelector<TOuter, T, int?>((Func<object?[], TOuter, T, int?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public long? MaxNullableLongOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxNullableLong(source, new FrameAndOuterSelector<TOuter, T, long?>((Func<object?[], TOuter, T, long?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public float? MaxNullableFloatOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxNullableFloat(source, new FrameAndOuterSelector<TOuter, T, float?>((Func<object?[], TOuter, T, float?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public double? MaxNullableDoubleOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxNullableDouble(source, new FrameAndOuterSelector<TOuter, T, double?>((Func<object?[], TOuter, T, double?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public decimal? MaxNullableDecimalOuter<TOuter, T>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxNullableDecimal(source, new FrameAndOuterSelector<TOuter, T, decimal?>((Func<object?[], TOuter, T, decimal?>)GetCompiled(), frame, outer));

            [MethodImpl(MethodImplOptions.NoInlining)]
            public TResult MaxGenericOuter<TOuter, T, TResult>(IEnumerable<T> source, object?[] frame, TOuter outer) =>
                RunMaxGeneric<T, TResult, FrameAndOuterSelector<TOuter, T, TResult>>(source, new FrameAndOuterSelector<TOuter, T, TResult>((Func<object?[], TOuter, T, TResult>)GetCompiled(), frame, outer));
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T First<T>(IEnumerable<T> source, Func<T, bool> function) =>
            RunFirst(source, new PlainPredicate<T>(function));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T First<T>(IEnumerable<T> source, Func<object?[], T, bool> function, object?[] frame) =>
            RunFirst(source, new FramePredicate<T>(function, frame));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T FirstOuter<TOuter, T>(IEnumerable<T> source, Func<TOuter, T, bool> function, TOuter outer) =>
            RunFirst(source, new OuterPredicate<TOuter, T>(function, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T First<TOuter, T>(IEnumerable<T> source, Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer) =>
            RunFirst(source, new FrameAndOuterPredicate<TOuter, T>(function, frame, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T FirstOrDefault<T>(IEnumerable<T> source, Func<T, bool> function) =>
            RunFirstOrDefault(source, new PlainPredicate<T>(function));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T FirstOrDefault<T>(IEnumerable<T> source, Func<object?[], T, bool> function, object?[] frame) =>
            RunFirstOrDefault(source, new FramePredicate<T>(function, frame));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T FirstOrDefaultOuter<TOuter, T>(IEnumerable<T> source, Func<TOuter, T, bool> function, TOuter outer) =>
            RunFirstOrDefault(source, new OuterPredicate<TOuter, T>(function, outer));

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T FirstOrDefault<TOuter, T>(IEnumerable<T> source, Func<object?[], TOuter, T, bool> function, object?[] frame, TOuter outer) =>
            RunFirstOrDefault(source, new FrameAndOuterPredicate<TOuter, T>(function, frame, outer));

        // Internal 1-arg helpers (not public so FrameLinq.Methods only collects predicate-taking overloads).
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static T FirstNoPredicate<T>(IEnumerable<T> source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.GetType() == typeof(List<T>))
            {
                var list = (List<T>)source;
                if (list.Count > 0) return list[0];
            }
            else if (source is T[] array)
            {
                if (array.Length > 0) return array[0];
            }
            else
            {
                foreach (var item in source) return item;
            }

            ThrowNoElements();
            return default!;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static T FirstOrDefaultNoPredicate<T>(IEnumerable<T> source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.GetType() == typeof(List<T>))
            {
                var list = (List<T>)source;
                if (list.Count > 0) return list[0];
            }
            else if (source is T[] array)
            {
                if (array.Length > 0) return array[0];
            }
            else
            {
                foreach (var item in source) return item;
            }

            return default!;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int MinInt(IEnumerable<int> source) => RunMinInt(source, default(IdentitySelector<int>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static long MinLong(IEnumerable<long> source) => RunMinLong(source, default(IdentitySelector<long>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static float MinFloat(IEnumerable<float> source) => RunMinFloat(source, default(IdentitySelector<float>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static double MinDouble(IEnumerable<double> source) => RunMinDouble(source, default(IdentitySelector<double>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static decimal MinDecimal(IEnumerable<decimal> source) => RunMinDecimal(source, default(IdentitySelector<decimal>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int? MinNullableInt(IEnumerable<int?> source) => RunMinNullableInt(source, default(IdentitySelector<int?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static long? MinNullableLong(IEnumerable<long?> source) => RunMinNullableLong(source, default(IdentitySelector<long?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static float? MinNullableFloat(IEnumerable<float?> source) => RunMinNullableFloat(source, default(IdentitySelector<float?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static double? MinNullableDouble(IEnumerable<double?> source) => RunMinNullableDouble(source, default(IdentitySelector<double?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static decimal? MinNullableDecimal(IEnumerable<decimal?> source) => RunMinNullableDecimal(source, default(IdentitySelector<decimal?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static T MinGeneric<T>(IEnumerable<T> source) => RunMinGeneric<T, T, IdentitySelector<T>>(source, default);

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int MaxInt(IEnumerable<int> source) => RunMaxInt(source, default(IdentitySelector<int>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static long MaxLong(IEnumerable<long> source) => RunMaxLong(source, default(IdentitySelector<long>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static float MaxFloat(IEnumerable<float> source) => RunMaxFloat(source, default(IdentitySelector<float>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static double MaxDouble(IEnumerable<double> source) => RunMaxDouble(source, default(IdentitySelector<double>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static decimal MaxDecimal(IEnumerable<decimal> source) => RunMaxDecimal(source, default(IdentitySelector<decimal>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static int? MaxNullableInt(IEnumerable<int?> source) => RunMaxNullableInt(source, default(IdentitySelector<int?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static long? MaxNullableLong(IEnumerable<long?> source) => RunMaxNullableLong(source, default(IdentitySelector<long?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static float? MaxNullableFloat(IEnumerable<float?> source) => RunMaxNullableFloat(source, default(IdentitySelector<float?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static double? MaxNullableDouble(IEnumerable<double?> source) => RunMaxNullableDouble(source, default(IdentitySelector<double?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static decimal? MaxNullableDecimal(IEnumerable<decimal?> source) => RunMaxNullableDecimal(source, default(IdentitySelector<decimal?>));

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static T MaxGeneric<T>(IEnumerable<T> source) => RunMaxGeneric<T, T, IdentitySelector<T>>(source, default);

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

        private static T RunFirst<T, TPredicate>(IEnumerable<T> source, TPredicate predicate) where TPredicate : struct, IPredicate<T>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    if (predicate.Test(item)) return item;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    if (predicate.Test(item)) return item;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    if (predicate.Test(item)) return item;
                }
            }

            ThrowNoMatch();
            return default!;
        }

        private static T RunFirstOrDefault<T, TPredicate>(IEnumerable<T> source, TPredicate predicate) where TPredicate : struct, IPredicate<T>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    if (predicate.Test(item)) return item;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    if (predicate.Test(item)) return item;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    if (predicate.Test(item)) return item;
                }
            }

            return default!;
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

        private static int RunMinInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static long RunMinLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0L;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static float RunMinFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0f;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || float.IsNaN(v)) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || float.IsNaN(v)) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || float.IsNaN(v)) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static double RunMinDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0d;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || double.IsNaN(v)) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || double.IsNaN(v)) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v < best || double.IsNaN(v)) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static decimal RunMinDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0m;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v < best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static int? RunMinNullableInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (int?)null;
        }

        private static long? RunMinNullableLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0L;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (long?)null;
        }

        private static float? RunMinNullableFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0f;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || float.IsNaN(v)) best = v;
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || float.IsNaN(v)) best = v;
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || float.IsNaN(v)) best = v;
                    }
                }
            }

            return hasValue ? best : (float?)null;
        }

        private static double? RunMinNullableDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0d;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || double.IsNaN(v)) best = v;
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || double.IsNaN(v)) best = v;
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v < best || double.IsNaN(v)) best = v;
                    }
                }
            }

            return hasValue ? best : (double?)null;
        }

        private static decimal? RunMinNullableDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0m;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v < best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (decimal?)null;
        }

        private static TResult RunMinGeneric<T, TResult, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, TResult>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var comparer = Comparer<TResult>.Default;
            TResult best = default!;
            var hasValue = false;
            if (default(TResult) == null)
            {
                if (source.GetType() == typeof(List<T>))
                {
                    foreach (var item in (List<T>)source)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) < 0) { best = v; hasValue = true; }
                    }
                }
                else if (source is T[] array)
                {
                    foreach (var item in array)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) < 0) { best = v; hasValue = true; }
                    }
                }
                else
                {
                    foreach (var item in source)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) < 0) { best = v; hasValue = true; }
                    }
                }

                return best;
            }

            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) < 0) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) < 0) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) < 0) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static int RunMaxInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static long RunMaxLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0L;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static float RunMaxFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0f;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || float.IsNaN(best)) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || float.IsNaN(best)) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || float.IsNaN(best)) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static double RunMaxDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0d;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || double.IsNaN(best)) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || double.IsNaN(best)) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (v > best || double.IsNaN(best)) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static decimal RunMaxDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0m;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue || v > best) { best = v; hasValue = true; }
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private static int? RunMaxNullableInt<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, int?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (int?)null;
        }

        private static long? RunMaxNullableLong<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, long?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0L;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (long?)null;
        }

        private static float? RunMaxNullableFloat<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, float?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0f;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || float.IsNaN(best)) best = v;
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || float.IsNaN(best)) best = v;
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || float.IsNaN(best)) best = v;
                    }
                }
            }

            return hasValue ? best : (float?)null;
        }

        private static double? RunMaxNullableDouble<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, double?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0d;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || double.IsNaN(best)) best = v;
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || double.IsNaN(best)) best = v;
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue) { best = v; hasValue = true; }
                        else if (v > best || double.IsNaN(best)) best = v;
                    }
                }
            }

            return hasValue ? best : (double?)null;
        }

        private static decimal? RunMaxNullableDecimal<T, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, decimal?>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var best = 0m;
            var hasValue = false;
            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var nv = selector.Select(item);
                    if (nv.HasValue)
                    {
                        var v = nv.GetValueOrDefault();
                        if (!hasValue || v > best) { best = v; hasValue = true; }
                    }
                }
            }

            return hasValue ? best : (decimal?)null;
        }

        private static TResult RunMaxGeneric<T, TResult, TSelector>(IEnumerable<T> source, TSelector selector) where TSelector : struct, ISelector<T, TResult>
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var comparer = Comparer<TResult>.Default;
            TResult best = default!;
            var hasValue = false;
            if (default(TResult) == null)
            {
                if (source.GetType() == typeof(List<T>))
                {
                    foreach (var item in (List<T>)source)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) > 0) { best = v; hasValue = true; }
                    }
                }
                else if (source is T[] array)
                {
                    foreach (var item in array)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) > 0) { best = v; hasValue = true; }
                    }
                }
                else
                {
                    foreach (var item in source)
                    {
                        var v = selector.Select(item);
                        if (v == null) continue;
                        if (!hasValue || comparer.Compare(v, best) > 0) { best = v; hasValue = true; }
                    }
                }

                return best;
            }

            if (source.GetType() == typeof(List<T>))
            {
                foreach (var item in (List<T>)source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) > 0) best = v;
                }
            }
            else if (source is T[] array)
            {
                foreach (var item in array)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) > 0) best = v;
                }
            }
            else
            {
                foreach (var item in source)
                {
                    var v = selector.Select(item);
                    if (!hasValue) { best = v; hasValue = true; }
                    else if (comparer.Compare(v, best) > 0) best = v;
                }
            }

            if (!hasValue) ThrowNoElements();
            return best;
        }

        private readonly struct Not<T, TPredicate> : IPredicate<T> where TPredicate : struct, IPredicate<T>
        {
            private readonly TPredicate _predicate;
            public Not(TPredicate predicate) => _predicate = predicate;
            public bool Test(T item) => !_predicate.Test(item);
        }
    }
}
