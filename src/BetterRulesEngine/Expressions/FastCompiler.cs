#if !NETSTANDARD2_0
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// Compiles common expression trees directly to a <see cref="DynamicMethod"/>, avoiding the overhead of
    /// <see cref="LambdaExpression.Compile()"/> and inlining <see cref="Enumerable.Any{TSource}(IEnumerable{TSource}, Func{TSource, bool})"/>,
    /// <see cref="Enumerable.All{TSource}"/> and <see cref="Enumerable.Count{TSource}(IEnumerable{TSource}, Func{TSource, bool})"/>
    /// over lists and arrays. Loop-containing expressions with the same structure share a single JIT-compiled
    /// <see cref="DynamicMethod"/> via <see cref="ShapeCache"/> with closure constants hoisted into typed locals.
    /// Returns null for anything unsupported or on AOT-only runtimes, so callers fall back to LINQ's compiler.
    /// </summary>
    internal sealed class FastCompiler
    {
        private static readonly Type[] ClosureAndFrameParams = { typeof(object?[]), typeof(object?[]) };
        private static readonly object?[] DummyClosure = Array.Empty<object?>();
        private static readonly FieldInfo DummyClosureField = typeof(FastCompiler).GetField(nameof(DummyClosure), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly object BoxedTrue = true;
        private static readonly object BoxedFalse = false;
        private static readonly MethodInfo BoxBoolMethod = typeof(FastCompiler).GetMethod(nameof(BoxBool), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo StringEquality = typeof(string).GetMethod("op_Equality", new[] { typeof(string), typeof(string) })!;
        private static readonly MethodInfo StringInequality = typeof(string).GetMethod("op_Inequality", new[] { typeof(string), typeof(string) })!;
        private static readonly MethodInfo TypedFallbackAny0 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.Any0))!;
        private static readonly MethodInfo TypedFallbackAll0 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.All0))!;
        private static readonly MethodInfo TypedFallbackCount0 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.Count0))!;
        private static readonly MethodInfo TypedFallbackFirst0 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.First0))!;
        private static readonly MethodInfo TypedFallbackFirstOrDefault0 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.FirstOrDefault0))!;
        private static readonly MethodInfo TypedFallbackAny1 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.Any1))!;
        private static readonly MethodInfo TypedFallbackAll1 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.All1))!;
        private static readonly MethodInfo TypedFallbackCount1 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.Count1))!;
        private static readonly MethodInfo TypedFallbackFirst1 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.First1))!;
        private static readonly MethodInfo TypedFallbackFirstOrDefault1 = typeof(TypedLazyFallback).GetMethod(nameof(TypedLazyFallback.FirstOrDefault1))!;
        private static readonly MethodInfo TypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!;
        private static readonly MethodInfo ObjectGetType = typeof(object).GetMethod(nameof(object.GetType))!;
        private static readonly MethodInfo ThrowSourceNull = typeof(FrameLinq).GetMethod(nameof(FrameLinq.ThrowSourceNull))!;
        private static readonly MethodInfo ThrowNoElements = typeof(FrameLinq).GetMethod(nameof(FrameLinq.ThrowNoElements))!;
        private static readonly MethodInfo ThrowNoMatch = typeof(FrameLinq).GetMethod(nameof(FrameLinq.ThrowNoMatch))!;
        private static readonly ConstructorInfo DecimalFromInt = typeof(decimal).GetConstructor(new[] { typeof(int) })!;
        private static readonly ConstructorInfo DecimalFromBits = typeof(decimal).GetConstructor(new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(byte) })!;
        private static readonly MethodInfo FallbackAny = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.Any))!;
        private static readonly MethodInfo FallbackAll = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.All))!;
        private static readonly MethodInfo FallbackCount = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.Count))!;
        private static readonly MethodInfo FallbackFirst = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.First))!;
        private static readonly MethodInfo FallbackFirstOrDefault = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.FirstOrDefault))!;
        private static readonly MethodInfo FallbackAnyOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.AnyOuter))!;
        private static readonly MethodInfo FallbackAllOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.AllOuter))!;
        private static readonly MethodInfo FallbackCountOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.CountOuter))!;
        private static readonly MethodInfo FallbackFirstOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.FirstOuter))!;
        private static readonly MethodInfo FallbackFirstOrDefaultOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.FirstOrDefaultOuter))!;
        private static readonly MethodInfo NoPredFirst = typeof(FrameLinq).GetMethod(nameof(FrameLinq.FirstNoPredicate), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoPredFirstOrDefault = typeof(FrameLinq).GetMethod(nameof(FrameLinq.FirstOrDefaultNoPredicate), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo FallbackSumInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumInt))!;
        private static readonly MethodInfo FallbackSumLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumLong))!;
        private static readonly MethodInfo FallbackSumFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumFloat))!;
        private static readonly MethodInfo FallbackSumDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumDouble))!;
        private static readonly MethodInfo FallbackSumDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumDecimal))!;
        private static readonly MethodInfo FallbackSumNullableInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableInt))!;
        private static readonly MethodInfo FallbackSumNullableLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableLong))!;
        private static readonly MethodInfo FallbackSumNullableFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableFloat))!;
        private static readonly MethodInfo FallbackSumNullableDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableDouble))!;
        private static readonly MethodInfo FallbackSumNullableDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableDecimal))!;
        private static readonly MethodInfo FallbackSumIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumIntOuter))!;
        private static readonly MethodInfo FallbackSumLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumLongOuter))!;
        private static readonly MethodInfo FallbackSumFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumFloatOuter))!;
        private static readonly MethodInfo FallbackSumDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumDoubleOuter))!;
        private static readonly MethodInfo FallbackSumDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumDecimalOuter))!;
        private static readonly MethodInfo FallbackSumNullableIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableIntOuter))!;
        private static readonly MethodInfo FallbackSumNullableLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableLongOuter))!;
        private static readonly MethodInfo FallbackSumNullableFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableFloatOuter))!;
        private static readonly MethodInfo FallbackSumNullableDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableDoubleOuter))!;
        private static readonly MethodInfo FallbackSumNullableDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.SumNullableDecimalOuter))!;
        private static readonly MethodInfo FallbackMinInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinInt))!;
        private static readonly MethodInfo FallbackMinLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinLong))!;
        private static readonly MethodInfo FallbackMinFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinFloat))!;
        private static readonly MethodInfo FallbackMinDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinDouble))!;
        private static readonly MethodInfo FallbackMinDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinDecimal))!;
        private static readonly MethodInfo FallbackMinNullableInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableInt))!;
        private static readonly MethodInfo FallbackMinNullableLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableLong))!;
        private static readonly MethodInfo FallbackMinNullableFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableFloat))!;
        private static readonly MethodInfo FallbackMinNullableDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableDouble))!;
        private static readonly MethodInfo FallbackMinNullableDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableDecimal))!;
        private static readonly MethodInfo FallbackMinGeneric = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinGeneric))!;
        private static readonly MethodInfo FallbackMinIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinIntOuter))!;
        private static readonly MethodInfo FallbackMinLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinLongOuter))!;
        private static readonly MethodInfo FallbackMinFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinFloatOuter))!;
        private static readonly MethodInfo FallbackMinDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinDoubleOuter))!;
        private static readonly MethodInfo FallbackMinDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinDecimalOuter))!;
        private static readonly MethodInfo FallbackMinNullableIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableIntOuter))!;
        private static readonly MethodInfo FallbackMinNullableLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableLongOuter))!;
        private static readonly MethodInfo FallbackMinNullableFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableFloatOuter))!;
        private static readonly MethodInfo FallbackMinNullableDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableDoubleOuter))!;
        private static readonly MethodInfo FallbackMinNullableDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinNullableDecimalOuter))!;
        private static readonly MethodInfo FallbackMinGenericOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MinGenericOuter))!;
        private static readonly MethodInfo FallbackMaxInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxInt))!;
        private static readonly MethodInfo FallbackMaxLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxLong))!;
        private static readonly MethodInfo FallbackMaxFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxFloat))!;
        private static readonly MethodInfo FallbackMaxDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxDouble))!;
        private static readonly MethodInfo FallbackMaxDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxDecimal))!;
        private static readonly MethodInfo FallbackMaxNullableInt = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableInt))!;
        private static readonly MethodInfo FallbackMaxNullableLong = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableLong))!;
        private static readonly MethodInfo FallbackMaxNullableFloat = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableFloat))!;
        private static readonly MethodInfo FallbackMaxNullableDouble = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableDouble))!;
        private static readonly MethodInfo FallbackMaxNullableDecimal = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableDecimal))!;
        private static readonly MethodInfo FallbackMaxGeneric = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxGeneric))!;
        private static readonly MethodInfo FallbackMaxIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxIntOuter))!;
        private static readonly MethodInfo FallbackMaxLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxLongOuter))!;
        private static readonly MethodInfo FallbackMaxFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxFloatOuter))!;
        private static readonly MethodInfo FallbackMaxDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxDoubleOuter))!;
        private static readonly MethodInfo FallbackMaxDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxDecimalOuter))!;
        private static readonly MethodInfo FallbackMaxNullableIntOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableIntOuter))!;
        private static readonly MethodInfo FallbackMaxNullableLongOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableLongOuter))!;
        private static readonly MethodInfo FallbackMaxNullableFloatOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableFloatOuter))!;
        private static readonly MethodInfo FallbackMaxNullableDoubleOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableDoubleOuter))!;
        private static readonly MethodInfo FallbackMaxNullableDecimalOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxNullableDecimalOuter))!;
        private static readonly MethodInfo FallbackMaxGenericOuter = typeof(FrameLinq.LazyFallback).GetMethod(nameof(FrameLinq.LazyFallback.MaxGenericOuter))!;
        private static readonly MethodInfo NoSelMinInt = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinInt), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinLong = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinLong), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinFloat = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinFloat), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinDouble = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinDouble), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinDecimal = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinDecimal), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinNullableInt = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinNullableInt), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinNullableLong = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinNullableLong), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinNullableFloat = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinNullableFloat), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinNullableDouble = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinNullableDouble), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinNullableDecimal = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinNullableDecimal), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMinGeneric = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MinGeneric), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxInt = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxInt), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxLong = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxLong), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxFloat = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxFloat), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxDouble = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxDouble), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxDecimal = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxDecimal), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxNullableInt = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxNullableInt), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxNullableLong = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxNullableLong), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxNullableFloat = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxNullableFloat), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxNullableDouble = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxNullableDouble), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxNullableDecimal = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxNullableDecimal), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo NoSelMaxGeneric = typeof(FrameLinq).GetMethod(nameof(FrameLinq.MaxGeneric), BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo AddDecimals = typeof(decimal).GetMethod("op_Addition", new[] { typeof(decimal), typeof(decimal) })!;
        private static readonly MethodInfo DecimalLessThan = typeof(decimal).GetMethod("op_LessThan", new[] { typeof(decimal), typeof(decimal) })!;
        private static readonly MethodInfo DecimalGreaterThan = typeof(decimal).GetMethod("op_GreaterThan", new[] { typeof(decimal), typeof(decimal) })!;

        // CollectionsMarshal.AsSpan, which netstandard2.1 does not have but .NET 5 and later do; null on older runtimes.
        private static readonly MethodInfo? ListAsSpan = typeof(List<>).Assembly
            .GetType("System.Runtime.InteropServices.CollectionsMarshal")?
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "AsSpan" && m.IsGenericMethodDefinition && m.GetParameters() is { Length: 1 } parameters &&
                parameters[0].ParameterType.IsGenericType && parameters[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>));

        private static readonly object[] BoxedInts = Enumerable.Range(0, 64).Select(i => (object)i).ToArray();

        private readonly ILGenerator _il;
        private readonly IReadOnlyList<Slot> _slots;
        private readonly bool _typedInputs;
        private LocalBuilder? _fallbackFrame;
        private readonly bool _hasClosure;
        private readonly bool _parameterizeConstants;
        private readonly List<object?>? _constants;
        private readonly LocalBuilder?[]? _hoistedConstants;
        private readonly Dictionary<ParameterExpression, LocalBuilder> _locals = new Dictionary<ParameterExpression, LocalBuilder>();
        private readonly List<ParameterExpression> _outerLocalParams = new List<ParameterExpression>();
        private int _constIndex;

        private FastCompiler(ILGenerator il, IReadOnlyList<Slot> slots, bool hasClosure, bool parameterizeConstants,
            List<object?>? constants, LocalBuilder?[]? hoistedConstants, bool typedInputs = false)
        {
            _il = il;
            _typedInputs = typedInputs;
            _slots = slots;
            _hasClosure = hasClosure;
            _parameterizeConstants = parameterizeConstants;
            _constants = constants;
            _hoistedConstants = hoistedConstants;
        }

        public static Func<object?[], T>? TryCompile<T>(Expression body, IReadOnlyList<Slot> slots, ShapeCache? shapes = null) =>
            TryCompile<Func<object?[], T>, T>(body, slots, shapes, typedInputs: false);

        // Frame methods and typed methods have different signatures; never share their shape cache.
        public static TDelegate? TryCompileTyped<TDelegate, T>(Expression body, IReadOnlyList<Slot> slots) where TDelegate : Delegate =>
            TryCompile<TDelegate, T>(body, slots, null, typedInputs: true);

        private static TDelegate? TryCompile<TDelegate, T>(Expression body, IReadOnlyList<Slot> slots, ShapeCache? shapes,
            bool typedInputs) where TDelegate : Delegate
        {
            if (!RuntimeFeature.IsDynamicCodeCompiled) return null;
            try
            {
                // When a shape cache is provided (workflows, rules, decision tables), parameterize constants in a single
                // scan so rules with the same structure share one JIT-compiled DynamicMethod. Constants inside loops are
                // hoisted into typed locals once at entry; non-loop constants load lazily at their point of use so
                // short-circuited branches pay nothing for constants they never reach.
                var parameterize = shapes != null;
                var scan = new PreScan(slots, parameterize, typedInputs);
                if (!scan.Scan(body, typeof(T))) return null;

                var hasClosure = scan.Constants.Count > 0;
                DynamicMethod? method;
                if (parameterize)
                {
                    var key = scan.BuildShapeKey();
                    method = shapes!.GetOrCreate(key, () => BuildMethodSafe(typeof(T), body, slots, scan, hasClosure, parameterize: true));
                }
                else
                {
                    method = BuildMethodSafe(typeof(T), body, slots, scan, hasClosure, parameterize: false, typedInputs);
                }

                if (method == null) return null;

                // Always bind a closed delegate (DummyClosure when no constants) to avoid CoreCLR's open-static-delegate shuffle thunk.
                return (TDelegate)method.CreateDelegate(
                    typeof(TDelegate),
                    hasClosure ? scan.Constants.ToArray() : DummyClosure);
            }
            catch
            {
                return null;
            }
        }

        private static DynamicMethod? BuildMethodSafe(Type returnType, Expression body, IReadOnlyList<Slot> slots,
            PreScan scan, bool hasClosure, bool parameterize, bool typedInputs = false)
        {
            try
            {
                var method = new DynamicMethod(
                    "Rule",
                    returnType,
                    typedInputs ? slots.Select(s => s.Type).Prepend(typeof(object[])).ToArray() : ClosureAndFrameParams,
                    typeof(FastCompiler).Module,
                    skipVisibility: true);

                var il = method.GetILGenerator();
                LocalBuilder?[]? hoisted = null;
                if (parameterize && hasClosure && scan.HasInlinableLoop)
                {
                    // Hoist loop-used parameterized ConstantExpression values into typed locals once at entry so loops
                    // never reload/unbox them; non-loop constants stay null here and load lazily at their use site.
                    hoisted = new LocalBuilder?[scan.ConstantTypes!.Count];
                    for (var i = 0; i < hoisted.Length; i++)
                    {
                        var constType = scan.ConstantTypes[i];
                        if (constType == null) continue; // non-loop constant or cold LazyFallback stays in closure
                        var local = il.DeclareLocal(constType);
                        il.Emit(OpCodes.Ldarg_0);
                        EmitInt(il, i);
                        il.Emit(OpCodes.Ldelem_Ref);
                        if (constType.IsValueType) il.Emit(OpCodes.Unbox_Any, constType);
                        else if (constType != typeof(object)) il.Emit(OpCodes.Castclass, constType);
                        il.Emit(OpCodes.Stloc, local);
                        hoisted[i] = local;
                    }
                }

                var compiler = new FastCompiler(il, slots, hasClosure, parameterize, parameterize ? null : scan.Constants, hoisted, typedInputs);
                compiler.UnpackSlots(scan.EntrySlots);
                if (!compiler.Emit(body)) return null;
                if (compiler._constIndex != scan.Constants.Count) return null;
                compiler._il.Emit(OpCodes.Ret);
                return method;
            }
            catch
            {
                return null;
            }
        }

        public static Action<object?[]>? TryCompileAssignments(
            IReadOnlyList<(Slot Slot, Expression Value)> assignments,
            IReadOnlyList<Slot> slots,
            int progressIndex,
            int madeBefore)
        {
            if (!RuntimeFeature.IsDynamicCodeCompiled) return null;
            try
            {
                var scans = new PreScan[assignments.Count];
                var allConstants = new List<object?>();
                var usedLater = new HashSet<ParameterExpression>();
                for (var i = 0; i < assignments.Count; i++)
                {
                    var s = new PreScan(slots, parameterize: false);
                    if (!s.ScanPart(assignments[i].Value)) return null;
                    s.FinalizeUsedSlots();
                    scans[i] = s;
                    if (s.Constants.Count > 0) allConstants.AddRange(s.Constants);
                    foreach (var p in s.UsedParameters) usedLater.Add(p);
                }

                var hasClosure = allConstants.Count > 0 || progressIndex >= 0;
                var method = new DynamicMethod(
                    "AssignParams",
                    typeof(void),
                    ClosureAndFrameParams,
                    typeof(FastCompiler).Module,
                    skipVisibility: true);

                var constants = hasClosure ? new List<object?>(allConstants) : null;
                var compiler = new FastCompiler(method.GetILGenerator(), slots, hasClosure, parameterizeConstants: false, constants, null);
                var expectedConstCount = allConstants.Count;

                for (var i = 0; i < assignments.Count; i++)
                {
                    // Unpack entry slots for this assignment: reference types and immutable value types are cached across
                    // assignments; mutable value types are reloaded fresh per assignment to prevent mutations from leaking.
                    var entrySlots = scans[i].EntrySlots;
                    List<ParameterExpression>? ephemeralLocals = null;
                    for (var j = 0; j < entrySlots.Count; j++)
                    {
                        var entrySlot = entrySlots[j];
                        if (compiler._locals.ContainsKey(entrySlot.Parameter)) continue;
                        compiler.UnpackSlot(entrySlot);
                        if (FrameLambda.IsMutableValueType(entrySlot.Type))
                        {
                            (ephemeralLocals ??= new List<ParameterExpression>()).Add(entrySlot.Parameter);
                        }
                    }

                    var (slot, value) = assignments[i];
                    var cacheAssignedLocal = usedLater.Contains(slot.Parameter) && !FrameLambda.IsMutableValueType(slot.Type);

                    compiler.EmitLoadFrame();
                    compiler.EmitInt(slot.Index);
                    if (!compiler.Emit(value)) return null;

                    if (cacheAssignedLocal)
                    {
                        var local = compiler._il.DeclareLocal(slot.Type);
                        compiler._locals[slot.Parameter] = local;
                        compiler._il.Emit(OpCodes.Dup);
                        compiler._il.Emit(OpCodes.Stloc, local);
                    }

                    if (slot.Type == typeof(bool)) compiler._il.Emit(OpCodes.Call, BoxBoolMethod);
                    else if (slot.Type.IsValueType) compiler._il.Emit(OpCodes.Box, slot.Type);
                    compiler._il.Emit(OpCodes.Stelem_Ref);

                    if (ephemeralLocals != null)
                    {
                        for (var j = 0; j < ephemeralLocals.Count; j++) compiler._locals.Remove(ephemeralLocals[j]);
                    }

                    if (progressIndex >= 0)
                    {
                        var count = madeBefore + i + 1;
                        var boxed = count >= 0 && count < BoxedInts.Length ? BoxedInts[count] : (object)count;
                        compiler.EmitLoadFrame();
                        compiler.EmitInt(progressIndex);
                        if (!compiler.EmitAppendClosureObject(boxed, typeof(object))) return null;
                        compiler._il.Emit(OpCodes.Stelem_Ref);
                    }
                }

                if (compiler._constIndex != expectedConstCount) return null;
                compiler._il.Emit(OpCodes.Ret);

                return (Action<object?[]>)method.CreateDelegate(
                    typeof(Action<object?[]>),
                    hasClosure ? constants!.ToArray() : DummyClosure);
            }
            catch
            {
                return null;
            }
        }

        private static object BoxBool(bool value) => value ? BoxedTrue : BoxedFalse;

        private void EmitLoadFrame() => _il.Emit(OpCodes.Ldarg_1);

        // Only the lazy fallback for a non-List enumerable needs the original inputs as a frame.
        private void EmitFallbackFrame()
        {
            if (!_typedInputs)
            {
                EmitLoadFrame();
                return;
            }

            // The fallback may itself be inside a loop. Share the frame only within this invocation.
            _fallbackFrame ??= _il.DeclareLocal(typeof(object[]));
            var ready = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _fallbackFrame);
            _il.Emit(OpCodes.Brtrue, ready);
            EmitInt(_slots.Count);
            _il.Emit(OpCodes.Newarr, typeof(object));
            foreach (var slot in _slots)
            {
                _il.Emit(OpCodes.Dup);
                EmitInt(slot.Index);
                _il.Emit(OpCodes.Ldarg, (short)(slot.Index + 1));
                if (slot.Type == typeof(bool)) _il.Emit(OpCodes.Call, BoxBoolMethod);
                else if (slot.Type.IsValueType) _il.Emit(OpCodes.Box, slot.Type);
                _il.Emit(OpCodes.Stelem_Ref);
            }
            _il.Emit(OpCodes.Stloc, _fallbackFrame);
            _il.MarkLabel(ready);
            _il.Emit(OpCodes.Ldloc, _fallbackFrame);
        }

        private void UnpackSlots(List<Slot> usedSlots)
        {
            for (var i = 0; i < usedSlots.Count; i++) UnpackSlot(usedSlots[i]);
        }

        private void UnpackSlot(Slot slot)
        {
            var local = _il.DeclareLocal(slot.Type);
            _locals[slot.Parameter] = local;
            if (_typedInputs)
            {
                // Argument zero holds the constants bound when creating the delegate.
                _il.Emit(OpCodes.Ldarg, (short)(slot.Index + 1));
                _il.Emit(OpCodes.Stloc, local);
                return;
            }
            EmitLoadFrame();
            EmitInt(slot.Index);
            _il.Emit(OpCodes.Ldelem_Ref);
            if (slot.Type.IsValueType) _il.Emit(OpCodes.Unbox_Any, slot.Type);
            else if (slot.Type != typeof(object)) _il.Emit(OpCodes.Castclass, slot.Type);
            _il.Emit(OpCodes.Stloc, local);
        }

        private bool Emit(Expression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (node.NodeType)
            {
                case ExpressionType.Constant:
                    return EmitConstant((ConstantExpression)node);
                case ExpressionType.Parameter:
                    return EmitParameter((ParameterExpression)node);
                case ExpressionType.MemberAccess:
                    return EmitMember((MemberExpression)node);
                case ExpressionType.Call:
                    return EmitCall((MethodCallExpression)node);
                case ExpressionType.AndAlso:
                case ExpressionType.OrElse:
                    return EmitLogical((BinaryExpression)node);
                case ExpressionType.Coalesce:
                    return EmitCoalesce((BinaryExpression)node);
                case ExpressionType.ArrayIndex:
                    return EmitArrayIndex((BinaryExpression)node);
                case ExpressionType.Equal:
                case ExpressionType.NotEqual:
                case ExpressionType.LessThan:
                case ExpressionType.LessThanOrEqual:
                case ExpressionType.GreaterThan:
                case ExpressionType.GreaterThanOrEqual:
                case ExpressionType.Add:
                case ExpressionType.AddChecked:
                case ExpressionType.Subtract:
                case ExpressionType.SubtractChecked:
                case ExpressionType.Multiply:
                case ExpressionType.MultiplyChecked:
                case ExpressionType.Divide:
                case ExpressionType.Modulo:
                case ExpressionType.And:
                case ExpressionType.Or:
                case ExpressionType.ExclusiveOr:
                case ExpressionType.LeftShift:
                case ExpressionType.RightShift:
                    return EmitBinary((BinaryExpression)node);
                case ExpressionType.Not:
                case ExpressionType.OnesComplement:
                case ExpressionType.Negate:
                case ExpressionType.NegateChecked:
                case ExpressionType.UnaryPlus:
                case ExpressionType.ArrayLength:
                case ExpressionType.Convert:
                case ExpressionType.ConvertChecked:
                case ExpressionType.TypeAs:
                    return EmitUnary((UnaryExpression)node);
                case ExpressionType.Conditional:
                    return EmitConditional((ConditionalExpression)node);
                case ExpressionType.TypeIs:
                    return EmitTypeIs((TypeBinaryExpression)node);
                case ExpressionType.New:
                    return EmitNew((NewExpression)node);
                case ExpressionType.MemberInit:
                    return EmitMemberInit((MemberInitExpression)node);
                case ExpressionType.NewArrayInit:
                    return EmitNewArrayInit((NewArrayExpression)node);
                case ExpressionType.NewArrayBounds:
                    return EmitNewArrayBounds((NewArrayExpression)node);
                case ExpressionType.Index:
                    return EmitIndex((IndexExpression)node);
                case ExpressionType.Default:
                    return EmitDefault(node.Type);
                case ExpressionType.Block:
                    return EmitBlock((BlockExpression)node);
                default:
                    return false;
            }
        }

        private bool EmitParameter(ParameterExpression node)
        {
            if (!_locals.TryGetValue(node, out var local)) return false;
            _il.Emit(OpCodes.Ldloc, local);
            return true;
        }

        private bool EmitAddress(Expression node)
        {
            if (node is ParameterExpression param && _locals.TryGetValue(param, out var local))
            {
                _il.Emit(OpCodes.Ldloca, local);
                return true;
            }

            if (node is MemberExpression { Member: FieldInfo field } member && !field.IsInitOnly && !field.IsLiteral)
            {
                if (field.IsStatic)
                {
                    _il.Emit(OpCodes.Ldsflda, field);
                    return true;
                }

                if (member.Expression!.Type.IsValueType)
                {
                    if (!EmitAddress(member.Expression)) return false;
                }
                else
                {
                    if (!Emit(member.Expression)) return false;
                }

                _il.Emit(OpCodes.Ldflda, field);
                return true;
            }

            if (node is BinaryExpression { NodeType: ExpressionType.ArrayIndex } arrayIndex)
            {
                if (!Emit(arrayIndex.Left) || !Emit(arrayIndex.Right)) return false;
                _il.Emit(OpCodes.Ldelema, node.Type);
                return true;
            }

            if (node is IndexExpression { Indexer: null, Object: { } obj, Arguments: { Count: 1 } args })
            {
                if (!Emit(obj) || !Emit(args[0])) return false;
                _il.Emit(OpCodes.Ldelema, node.Type);
                return true;
            }

            if (!Emit(node)) return false;
            var temp = _il.DeclareLocal(node.Type);
            _il.Emit(OpCodes.Stloc, temp);
            _il.Emit(OpCodes.Ldloca, temp);
            return true;
        }

        private bool EmitConstant(ConstantExpression node)
        {
            var value = node.Value;
            var type = node.Type;
            if (value == null) return EmitDefault(type);
            if (type == typeof(bool))
            {
                _il.Emit((bool)value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                return true;
            }

            if (type == typeof(Type) && value is Type t)
            {
                _il.Emit(OpCodes.Ldtoken, t);
                _il.Emit(OpCodes.Call, TypeFromHandle);
                return true;
            }

            if (_parameterizeConstants)
            {
                return EmitIndexedClosureSlot(type);
            }

            return EmitLiteralConstant(value, type);
        }

        private bool EmitLiteralConstant(object? value, Type type)
        {
            if (value == null) return EmitDefault(type);

            if (type == typeof(bool)) { _il.Emit((bool)value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0); return true; }
            if (type == typeof(int)) { EmitInt((int)value); return true; }
            if (type == typeof(string)) { _il.Emit(OpCodes.Ldstr, (string)value); return true; }
            if (type == typeof(decimal)) { EmitDecimal((decimal)value); return true; }
            if (type == typeof(double)) { _il.Emit(OpCodes.Ldc_R8, (double)value); return true; }
            if (type == typeof(float)) { _il.Emit(OpCodes.Ldc_R4, (float)value); return true; }
            if (type == typeof(long)) { _il.Emit(OpCodes.Ldc_I8, (long)value); return true; }
            if (type == typeof(ulong)) { _il.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)value)); return true; }
            if (type == typeof(uint)) { EmitInt(unchecked((int)(uint)value)); return true; }
            if (type == typeof(short)) { EmitInt((short)value); return true; }
            if (type == typeof(ushort)) { EmitInt((ushort)value); return true; }
            if (type == typeof(sbyte)) { EmitInt((sbyte)value); return true; }
            if (type == typeof(byte)) { EmitInt((byte)value); return true; }
            if (type == typeof(char)) { EmitInt((char)value); return true; }
            if (type.IsEnum) return EmitEnumConstant(Enum.GetUnderlyingType(type), value);
            if (type == typeof(Type) && value is Type t)
            {
                _il.Emit(OpCodes.Ldtoken, t);
                _il.Emit(OpCodes.Call, TypeFromHandle);
                return true;
            }

            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                if (!EmitLiteralConstant(value, underlying)) return false;
                var ctor = type.GetConstructor(new[] { underlying })!;
                _il.Emit(OpCodes.Newobj, ctor);
                return true;
            }

            return EmitIndexedClosureSlot(type);
        }

        private bool EmitEnumConstant(Type underlying, object value)
        {
            if (underlying == typeof(int)) { EmitInt((int)value); return true; }
            if (underlying == typeof(uint)) { EmitInt(unchecked((int)(uint)value)); return true; }
            if (underlying == typeof(byte)) { EmitInt((byte)value); return true; }
            if (underlying == typeof(sbyte)) { EmitInt((sbyte)value); return true; }
            if (underlying == typeof(short)) { EmitInt((short)value); return true; }
            if (underlying == typeof(ushort)) { EmitInt((ushort)value); return true; }
            if (underlying == typeof(long)) { _il.Emit(OpCodes.Ldc_I8, (long)value); return true; }
            if (underlying == typeof(ulong)) { _il.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)value)); return true; }
            return false;
        }

        private void EmitDecimal(decimal value)
        {
            var bits = decimal.GetBits(value);
            if (bits[1] == 0 && bits[2] == 0 && bits[3] == 0 && bits[0] >= 0)
            {
                EmitInt(bits[0]);
                _il.Emit(OpCodes.Newobj, DecimalFromInt);
                return;
            }

            var isNegative = (bits[3] & int.MinValue) != 0;
            var scale = (byte)((bits[3] >> 16) & 0x7F);
            EmitInt(bits[0]);
            EmitInt(bits[1]);
            EmitInt(bits[2]);
            _il.Emit(isNegative ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            EmitInt(scale);
            _il.Emit(OpCodes.Newobj, DecimalFromBits);
        }

        private bool EmitIndexedClosureSlot(Type type)
        {
            if (!_hasClosure) return false;
            var index = _constIndex++;
            if (_hoistedConstants != null && index < _hoistedConstants.Length && _hoistedConstants[index] is { } hoisted)
            {
                _il.Emit(OpCodes.Ldloc, hoisted);
                return true;
            }

            _il.Emit(OpCodes.Ldarg_0);
            EmitInt(index);
            _il.Emit(OpCodes.Ldelem_Ref);
            if (type.IsValueType) _il.Emit(OpCodes.Unbox_Any, type);
            else if (type != typeof(object)) _il.Emit(OpCodes.Castclass, type);
            return true;
        }

        private bool EmitAppendClosureObject(object? value, Type type)
        {
            if (_constants == null) return false;
            var index = _constants.Count;
            _constants.Add(value);
            _il.Emit(OpCodes.Ldarg_0);
            EmitInt(index);
            _il.Emit(OpCodes.Ldelem_Ref);
            if (type.IsValueType) _il.Emit(OpCodes.Unbox_Any, type);
            else if (type != typeof(object)) _il.Emit(OpCodes.Castclass, type);
            return true;
        }

        private bool EmitDefault(Type type)
        {
            if (type == typeof(void)) return true;
            if (!type.IsValueType)
            {
                _il.Emit(OpCodes.Ldnull);
                return true;
            }

            if (type == typeof(bool) || type == typeof(int) || type == typeof(uint) ||
                type == typeof(short) || type == typeof(ushort) || type == typeof(sbyte) ||
                type == typeof(byte) || type == typeof(char))
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                return true;
            }

            if (type == typeof(long) || type == typeof(ulong))
            {
                _il.Emit(OpCodes.Ldc_I8, 0L);
                return true;
            }

            if (type == typeof(float))
            {
                _il.Emit(OpCodes.Ldc_R4, 0f);
                return true;
            }

            if (type == typeof(double))
            {
                _il.Emit(OpCodes.Ldc_R8, 0d);
                return true;
            }

            var local = _il.DeclareLocal(type);
            _il.Emit(OpCodes.Ldloca, local);
            _il.Emit(OpCodes.Initobj, type);
            _il.Emit(OpCodes.Ldloc, local);
            return true;
        }

        private bool EmitMember(MemberExpression node)
        {
            if (node.Member is FieldInfo field)
            {
                if (field.IsLiteral && !field.IsInitOnly)
                {
                    return EmitLiteralConstant(field.GetRawConstantValue(), field.FieldType);
                }

                if (field.IsStatic)
                {
                    _il.Emit(OpCodes.Ldsfld, field);
                    return true;
                }

                if (node.Expression!.Type.IsValueType)
                {
                    if (!EmitAddress(node.Expression)) return false;
                }
                else
                {
                    if (!Emit(node.Expression)) return false;
                }

                _il.Emit(OpCodes.Ldfld, field);
                return true;
            }

            if (node.Member is PropertyInfo property)
            {
                var getter = property.GetGetMethod(true);
                if (getter == null) return false;
                return EmitMethodInvocation(node.Expression, getter, null);
            }

            return false;
        }

        private bool EmitCall(MethodCallExpression node)
        {
            if (IsInlinableLinq(node)) return TryEmitLinqLoop(node);
            return EmitMethodInvocation(node.Object, node.Method, node.Arguments);
        }

        private bool EmitMethodInvocation(Expression? instance, MethodInfo method, IReadOnlyList<Expression>? arguments)
        {
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType.IsByRef) return false;
            }

            if (method.IsStatic)
            {
                if (arguments != null)
                {
                    for (var i = 0; i < arguments.Count; i++)
                    {
                        if (!Emit(arguments[i])) return false;
                    }
                }

                _il.Emit(OpCodes.Call, method);
                return true;
            }

            if (instance == null) return false;
            var receiverType = instance.Type;
            if (receiverType.IsValueType)
            {
                if (!EmitAddress(instance)) return false;
                if (arguments != null)
                {
                    for (var i = 0; i < arguments.Count; i++)
                    {
                        if (!Emit(arguments[i])) return false;
                    }
                }

                if (method.DeclaringType == receiverType)
                {
                    _il.Emit(OpCodes.Call, method);
                }
                else
                {
                    _il.Emit(OpCodes.Constrained, receiverType);
                    _il.Emit(OpCodes.Callvirt, method);
                }

                return true;
            }

            if (!Emit(instance)) return false;
            if (arguments != null)
            {
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (!Emit(arguments[i])) return false;
                }
            }

            _il.Emit(OpCodes.Callvirt, method);
            return true;
        }

        private enum LinqLoopKind
        {
            None,
            Any,
            All,
            Count,
            Sum,
            First,
            FirstOrDefault,
            Min,
            Max,
        }

        private static bool IsInlinableLinq(MethodCallExpression node) => GetLinqLoopKind(node) != LinqLoopKind.None;

        private static LinqLoopKind GetLinqLoopKind(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(Enumerable)) return LinqLoopKind.None;
            if (node.Arguments.Count == 1)
            {
                switch (node.Method.Name)
                {
                    case nameof(Enumerable.First): return LinqLoopKind.First;
                    case nameof(Enumerable.FirstOrDefault): return LinqLoopKind.FirstOrDefault;
                    case nameof(Enumerable.Min): return LinqLoopKind.Min;
                    case nameof(Enumerable.Max): return LinqLoopKind.Max;
                    default: return LinqLoopKind.None;
                }
            }

            if (node.Arguments.Count != 2 || !(node.Arguments[1] is LambdaExpression lambda) || lambda.Parameters.Count != 1)
            {
                return LinqLoopKind.None;
            }

            switch (node.Method.Name)
            {
                case nameof(Enumerable.Any):
                    return lambda.ReturnType == typeof(bool) ? LinqLoopKind.Any : LinqLoopKind.None;
                case nameof(Enumerable.All):
                    return lambda.ReturnType == typeof(bool) ? LinqLoopKind.All : LinqLoopKind.None;
                case nameof(Enumerable.Count):
                    return lambda.ReturnType == typeof(bool) ? LinqLoopKind.Count : LinqLoopKind.None;
                case nameof(Enumerable.First):
                    return lambda.ReturnType == typeof(bool) ? LinqLoopKind.First : LinqLoopKind.None;
                case nameof(Enumerable.FirstOrDefault):
                    return lambda.ReturnType == typeof(bool) ? LinqLoopKind.FirstOrDefault : LinqLoopKind.None;
                case nameof(Enumerable.Sum):
                    return GetSumType(lambda.ReturnType) != null ? LinqLoopKind.Sum : LinqLoopKind.None;
                case nameof(Enumerable.Min):
                    return LinqLoopKind.Min;
                case nameof(Enumerable.Max):
                    return LinqLoopKind.Max;
                default:
                    return LinqLoopKind.None;
            }
        }

        private static Type GetLinqItemType(MethodCallExpression node) =>
            node.Method.IsGenericMethod
                ? node.Method.GetGenericArguments()[0]
                : node.Method.GetParameters()[0].ParameterType.GetGenericArguments()[0];

        /// <summary>The type in which LINQ adds up values of the given type, or null if it has no Sum for them.</summary>
        private static Type? GetSumType(Type valueType)
        {
            var type = Nullable.GetUnderlyingType(valueType) ?? valueType;
            if (type == typeof(float)) return typeof(double);
            return type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(decimal) ? type : null;
        }

        private static bool IsDirectMinMaxType(Type valueType)
        {
            var u = Nullable.GetUnderlyingType(valueType) ?? valueType;
            return (u.IsPrimitive && u != typeof(bool) && u != typeof(IntPtr) && u != typeof(UIntPtr)) ||
                u.IsEnum || u == typeof(decimal);
        }

        private static MethodInfo GetFallbackSumMethod(Type valueType, bool hasOuter)
        {
            if (valueType == typeof(int)) return hasOuter ? FallbackSumIntOuter : FallbackSumInt;
            if (valueType == typeof(long)) return hasOuter ? FallbackSumLongOuter : FallbackSumLong;
            if (valueType == typeof(float)) return hasOuter ? FallbackSumFloatOuter : FallbackSumFloat;
            if (valueType == typeof(double)) return hasOuter ? FallbackSumDoubleOuter : FallbackSumDouble;
            if (valueType == typeof(decimal)) return hasOuter ? FallbackSumDecimalOuter : FallbackSumDecimal;
            if (valueType == typeof(int?)) return hasOuter ? FallbackSumNullableIntOuter : FallbackSumNullableInt;
            if (valueType == typeof(long?)) return hasOuter ? FallbackSumNullableLongOuter : FallbackSumNullableLong;
            if (valueType == typeof(float?)) return hasOuter ? FallbackSumNullableFloatOuter : FallbackSumNullableFloat;
            if (valueType == typeof(double?)) return hasOuter ? FallbackSumNullableDoubleOuter : FallbackSumNullableDouble;
            if (valueType == typeof(decimal?)) return hasOuter ? FallbackSumNullableDecimalOuter : FallbackSumNullableDecimal;
            throw new NotSupportedException($"Cannot sum {valueType}.");
        }

        private static MethodInfo GetFallbackMinMaxMethod(Type valueType, bool isMin, bool hasOuter, Type itemType, Type? outerType)
        {
            MethodInfo def;
            if (valueType == typeof(int)) def = isMin ? (hasOuter ? FallbackMinIntOuter : FallbackMinInt) : (hasOuter ? FallbackMaxIntOuter : FallbackMaxInt);
            else if (valueType == typeof(long)) def = isMin ? (hasOuter ? FallbackMinLongOuter : FallbackMinLong) : (hasOuter ? FallbackMaxLongOuter : FallbackMaxLong);
            else if (valueType == typeof(float)) def = isMin ? (hasOuter ? FallbackMinFloatOuter : FallbackMinFloat) : (hasOuter ? FallbackMaxFloatOuter : FallbackMaxFloat);
            else if (valueType == typeof(double)) def = isMin ? (hasOuter ? FallbackMinDoubleOuter : FallbackMinDouble) : (hasOuter ? FallbackMaxDoubleOuter : FallbackMaxDouble);
            else if (valueType == typeof(decimal)) def = isMin ? (hasOuter ? FallbackMinDecimalOuter : FallbackMinDecimal) : (hasOuter ? FallbackMaxDecimalOuter : FallbackMaxDecimal);
            else if (valueType == typeof(int?)) def = isMin ? (hasOuter ? FallbackMinNullableIntOuter : FallbackMinNullableInt) : (hasOuter ? FallbackMaxNullableIntOuter : FallbackMaxNullableInt);
            else if (valueType == typeof(long?)) def = isMin ? (hasOuter ? FallbackMinNullableLongOuter : FallbackMinNullableLong) : (hasOuter ? FallbackMaxNullableLongOuter : FallbackMaxNullableLong);
            else if (valueType == typeof(float?)) def = isMin ? (hasOuter ? FallbackMinNullableFloatOuter : FallbackMinNullableFloat) : (hasOuter ? FallbackMaxNullableFloatOuter : FallbackMaxNullableFloat);
            else if (valueType == typeof(double?)) def = isMin ? (hasOuter ? FallbackMinNullableDoubleOuter : FallbackMinNullableDouble) : (hasOuter ? FallbackMaxNullableDoubleOuter : FallbackMaxNullableDouble);
            else if (valueType == typeof(decimal?)) def = isMin ? (hasOuter ? FallbackMinNullableDecimalOuter : FallbackMinNullableDecimal) : (hasOuter ? FallbackMaxNullableDecimalOuter : FallbackMaxNullableDecimal);
            else
            {
                def = isMin ? (hasOuter ? FallbackMinGenericOuter : FallbackMinGeneric) : (hasOuter ? FallbackMaxGenericOuter : FallbackMaxGeneric);
                return hasOuter ? def.MakeGenericMethod(outerType!, itemType, valueType) : def.MakeGenericMethod(itemType, valueType);
            }

            return hasOuter ? def.MakeGenericMethod(outerType!, itemType) : def.MakeGenericMethod(itemType);
        }

        private static MethodInfo GetNoSelectorMinMaxMethod(Type valueType, bool isMin)
        {
            if (valueType == typeof(int)) return isMin ? NoSelMinInt : NoSelMaxInt;
            if (valueType == typeof(long)) return isMin ? NoSelMinLong : NoSelMaxLong;
            if (valueType == typeof(float)) return isMin ? NoSelMinFloat : NoSelMaxFloat;
            if (valueType == typeof(double)) return isMin ? NoSelMinDouble : NoSelMaxDouble;
            if (valueType == typeof(decimal)) return isMin ? NoSelMinDecimal : NoSelMaxDecimal;
            if (valueType == typeof(int?)) return isMin ? NoSelMinNullableInt : NoSelMaxNullableInt;
            if (valueType == typeof(long?)) return isMin ? NoSelMinNullableLong : NoSelMaxNullableLong;
            if (valueType == typeof(float?)) return isMin ? NoSelMinNullableFloat : NoSelMaxNullableFloat;
            if (valueType == typeof(double?)) return isMin ? NoSelMinNullableDouble : NoSelMaxNullableDouble;
            if (valueType == typeof(decimal?)) return isMin ? NoSelMinNullableDecimal : NoSelMaxNullableDecimal;
            return (isMin ? NoSelMinGeneric : NoSelMaxGeneric).MakeGenericMethod(valueType);
        }

        private bool TryEmitFirstNoPredicate(MethodCallExpression node, bool throwIfEmpty)
        {
            var rawSource = node.Arguments[0];
            var itemType = GetLinqItemType(node);
            var isReadAsWhere = WhereMerger.IsReadAsWhereCall(rawSource, itemType, out var unwrappedSource);
            var sourceExpr = isReadAsWhere ? unwrappedSource : rawSource;
            var sourceType = sourceExpr.Type;
            if (sourceType.IsValueType) return false;

            if (sourceType == itemType.MakeArrayType())
            {
                if (!Emit(sourceExpr)) return false;
                var arrLocal = _il.DeclareLocal(sourceType);
                _il.Emit(OpCodes.Stloc, arrLocal);

                var notNullLabel = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, arrLocal);
                _il.Emit(OpCodes.Brtrue_S, notNullLabel);
                _il.Emit(OpCodes.Call, ThrowSourceNull);
                _il.MarkLabel(notNullLabel);

                var hasElem = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, arrLocal);
                _il.Emit(OpCodes.Ldlen);
                _il.Emit(OpCodes.Conv_I4);
                _il.Emit(OpCodes.Brtrue_S, hasElem);

                if (throwIfEmpty)
                {
                    _il.Emit(OpCodes.Call, ThrowNoElements);
                    _il.MarkLabel(hasElem);
                    _il.Emit(OpCodes.Ldloc, arrLocal);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    EmitLoadElement(itemType);
                    return true;
                }

                var done = _il.DefineLabel();
                EmitDefault(itemType);
                _il.Emit(OpCodes.Br_S, done);
                _il.MarkLabel(hasElem);
                _il.Emit(OpCodes.Ldloc, arrLocal);
                _il.Emit(OpCodes.Ldc_I4_0);
                EmitLoadElement(itemType);
                _il.MarkLabel(done);
                return true;
            }

            if (!Emit(sourceExpr)) return false;
            var srcLocal = _il.DeclareLocal(sourceType);
            _il.Emit(OpCodes.Stloc, srcLocal);

            var notNull = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, srcLocal);
            _il.Emit(OpCodes.Brtrue_S, notNull);
            _il.Emit(OpCodes.Call, ThrowSourceNull);
            _il.MarkLabel(notNull);

            var listType = typeof(List<>).MakeGenericType(itemType);
            var arrayType = itemType.MakeArrayType();
            var canBeArray = sourceType.IsAssignableFrom(arrayType);
            var resLocal = _il.DeclareLocal(itemType);
            var slowPath = _il.DefineLabel();
            var checkArray = canBeArray ? _il.DefineLabel() : slowPath;
            var emptyLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloc, srcLocal);
            _il.Emit(OpCodes.Callvirt, ObjectGetType);
            _il.Emit(OpCodes.Ldtoken, listType);
            _il.Emit(OpCodes.Call, TypeFromHandle);
            _il.Emit(OpCodes.Bne_Un, checkArray);

            var listLocal = _il.DeclareLocal(listType);
            _il.Emit(OpCodes.Ldloc, srcLocal);
            if (sourceType != listType) _il.Emit(OpCodes.Castclass, listType);
            _il.Emit(OpCodes.Stloc, listLocal);
            _il.Emit(OpCodes.Ldloc, listLocal);
            _il.Emit(OpCodes.Callvirt, listType.GetProperty("Count")!.GetGetMethod()!);
            _il.Emit(OpCodes.Brfalse, emptyLabel);
            _il.Emit(OpCodes.Ldloc, listLocal);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Callvirt, listType.GetProperty("Item")!.GetGetMethod()!);
            _il.Emit(OpCodes.Stloc, resLocal);
            _il.Emit(OpCodes.Br, endLabel);

            if (canBeArray)
            {
                _il.MarkLabel(checkArray);
                _il.Emit(OpCodes.Ldloc, srcLocal);
                _il.Emit(OpCodes.Callvirt, ObjectGetType);
                _il.Emit(OpCodes.Ldtoken, arrayType);
                _il.Emit(OpCodes.Call, TypeFromHandle);
                _il.Emit(OpCodes.Bne_Un, slowPath);

                var runtimeArrLocal = _il.DeclareLocal(arrayType);
                _il.Emit(OpCodes.Ldloc, srcLocal);
                _il.Emit(OpCodes.Castclass, arrayType);
                _il.Emit(OpCodes.Stloc, runtimeArrLocal);
                _il.Emit(OpCodes.Ldloc, runtimeArrLocal);
                _il.Emit(OpCodes.Ldlen);
                _il.Emit(OpCodes.Conv_I4);
                _il.Emit(OpCodes.Brfalse, emptyLabel);
                _il.Emit(OpCodes.Ldloc, runtimeArrLocal);
                _il.Emit(OpCodes.Ldc_I4_0);
                EmitLoadElement(itemType);
                _il.Emit(OpCodes.Stloc, resLocal);
                _il.Emit(OpCodes.Br, endLabel);
            }

            _il.MarkLabel(emptyLabel);
            if (throwIfEmpty)
            {
                _il.Emit(OpCodes.Call, ThrowNoElements);
            }
            else
            {
                EmitDefault(itemType);
                _il.Emit(OpCodes.Stloc, resLocal);
            }
            _il.Emit(OpCodes.Br, endLabel);

            _il.MarkLabel(slowPath);
            _il.Emit(OpCodes.Ldloc, srcLocal);
            if (isReadAsWhere) _il.Emit(OpCodes.Call, WhereMerger.GetReadAsWhereMethod(itemType));
            _il.Emit(OpCodes.Call, (throwIfEmpty ? NoPredFirst : NoPredFirstOrDefault).MakeGenericMethod(itemType));
            _il.Emit(OpCodes.Stloc, resLocal);

            _il.MarkLabel(endLabel);
            _il.Emit(OpCodes.Ldloc, resLocal);
            return true;
        }

        private readonly struct MinMaxState
        {
            public readonly bool IsMin;
            public readonly Type ValueType;
            public readonly Type BestType;
            public readonly bool IsDirect;
            public readonly bool ThrowOnEmpty;
            public readonly LocalBuilder HasValueLocal;
            public readonly LocalBuilder BestLocal;
            public readonly LocalBuilder? ComparerLocal;

            public MinMaxState(bool isMin, Type valueType, Type bestType, bool isDirect, bool throwOnEmpty,
                LocalBuilder hasValueLocal, LocalBuilder bestLocal, LocalBuilder? comparerLocal)
            {
                IsMin = isMin;
                ValueType = valueType;
                BestType = bestType;
                IsDirect = isDirect;
                ThrowOnEmpty = throwOnEmpty;
                HasValueLocal = hasValueLocal;
                BestLocal = bestLocal;
                ComparerLocal = comparerLocal;
            }
        }

        private MinMaxState InitMinMaxState(bool isMin, Type valueType, LocalBuilder resLocal)
        {
            var isDirect = IsDirectMinMaxType(valueType);
            var underlying = Nullable.GetUnderlyingType(valueType);
            var bestType = isDirect && underlying != null ? underlying : valueType;
            var throwOnEmpty = valueType.IsValueType && underlying == null;
            var hasValueLocal = _il.DeclareLocal(typeof(bool));
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, hasValueLocal);

            var bestLocal = bestType == valueType ? resLocal : _il.DeclareLocal(bestType);
            LocalBuilder? comparerLocal = null;
            if (!isDirect)
            {
                var comparerType = typeof(Comparer<>).MakeGenericType(valueType);
                comparerLocal = _il.DeclareLocal(comparerType);
                _il.Emit(OpCodes.Call, comparerType.GetProperty("Default")!.GetGetMethod()!);
                _il.Emit(OpCodes.Stloc, comparerLocal);
            }

            return new MinMaxState(isMin, valueType, bestType, isDirect, throwOnEmpty, hasValueLocal, bestLocal, comparerLocal);
        }

        private bool EmitMinMaxStep(Expression? selectorBody, LocalBuilder itemLocal, LocalBuilder resLocal, in MinMaxState state, Label nextLabel, Label doneLabel)
        {
            if (selectorBody == null)
            {
                _il.Emit(OpCodes.Ldloc, itemLocal);
            }
            else
            {
                if (!Emit(selectorBody)) return false;
            }

            var valLocal = _il.DeclareLocal(state.ValueType);
            _il.Emit(OpCodes.Stloc, valLocal);

            LocalBuilder candLocal;
            var underlying = Nullable.GetUnderlyingType(state.ValueType);
            if (underlying != null)
            {
                _il.Emit(OpCodes.Ldloca, valLocal);
                _il.Emit(OpCodes.Call, state.ValueType.GetProperty("HasValue")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brfalse, nextLabel);
                if (state.IsDirect)
                {
                    candLocal = _il.DeclareLocal(underlying);
                    _il.Emit(OpCodes.Ldloca, valLocal);
                    _il.Emit(OpCodes.Call, state.ValueType.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                    _il.Emit(OpCodes.Stloc, candLocal);
                }
                else
                {
                    candLocal = valLocal;
                }
            }
            else if (!state.ValueType.IsValueType)
            {
                _il.Emit(OpCodes.Ldloc, valLocal);
                _il.Emit(OpCodes.Brfalse, nextLabel);
                candLocal = valLocal;
            }
            else
            {
                candLocal = valLocal;
            }

            // BCL Enumerable.Min immediately short-circuits and returns NaN on float/double/float?/double?.
            if (state.IsMin && (state.BestType == typeof(float) || state.BestType == typeof(double)))
            {
                var notNaN = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Beq, notNaN);
                _il.Emit(OpCodes.Ldloc, candLocal);
                if (underlying != null) _il.Emit(OpCodes.Newobj, state.ValueType.GetConstructor(new[] { underlying })!);
                _il.Emit(OpCodes.Stloc, resLocal);
                _il.Emit(OpCodes.Br, doneLabel);
                _il.MarkLabel(notNaN);
            }

            var compareLabel = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, state.HasValueLocal);
            _il.Emit(OpCodes.Brtrue, compareLabel);

            _il.Emit(OpCodes.Ldloc, candLocal);
            _il.Emit(OpCodes.Stloc, state.BestLocal);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Stloc, state.HasValueLocal);
            _il.Emit(OpCodes.Br, nextLabel);

            _il.MarkLabel(compareLabel);
            if (!state.IsDirect)
            {
                var comparerType = state.ComparerLocal!.LocalType;
                _il.Emit(OpCodes.Ldloc, state.ComparerLocal);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Ldloc, state.BestLocal);
                _il.Emit(OpCodes.Callvirt, comparerType.GetMethod("Compare", new[] { state.ValueType, state.ValueType })!);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(state.IsMin ? OpCodes.Bge : OpCodes.Ble, nextLabel);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Stloc, state.BestLocal);
            }
            else if (state.BestType == typeof(decimal))
            {
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Ldloc, state.BestLocal);
                _il.Emit(OpCodes.Call, state.IsMin ? DecimalLessThan : DecimalGreaterThan);
                _il.Emit(OpCodes.Brfalse, nextLabel);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Stloc, state.BestLocal);
            }
            else if (state.BestType == typeof(float) || state.BestType == typeof(double))
            {
                if (state.IsMin)
                {
                    // Neither candLocal nor BestLocal can be NaN here because NaN short-circuited above.
                    _il.Emit(OpCodes.Ldloc, candLocal);
                    _il.Emit(OpCodes.Ldloc, state.BestLocal);
                    _il.Emit(OpCodes.Bge, nextLabel);
                    _il.Emit(OpCodes.Ldloc, candLocal);
                    _il.Emit(OpCodes.Stloc, state.BestLocal);
                }
                else
                {
                    var updateLabel = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, candLocal);
                    _il.Emit(OpCodes.Ldloc, state.BestLocal);
                    _il.Emit(OpCodes.Bgt, updateLabel);
                    _il.Emit(OpCodes.Ldloc, state.BestLocal);
                    _il.Emit(OpCodes.Ldloc, state.BestLocal);
                    _il.Emit(OpCodes.Beq, nextLabel);
                    _il.MarkLabel(updateLabel);
                    _il.Emit(OpCodes.Ldloc, candLocal);
                    _il.Emit(OpCodes.Stloc, state.BestLocal);
                }
            }
            else
            {
                var isUnsigned = IsUnsigned(state.BestType);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Ldloc, state.BestLocal);
                _il.Emit(state.IsMin ? (isUnsigned ? OpCodes.Bge_Un : OpCodes.Bge) : (isUnsigned ? OpCodes.Ble_Un : OpCodes.Ble), nextLabel);
                _il.Emit(OpCodes.Ldloc, candLocal);
                _il.Emit(OpCodes.Stloc, state.BestLocal);
            }

            return true;
        }

        private void EmitMinMaxFinalize(in MinMaxState state, LocalBuilder resLocal, Label endLabel)
        {
            if (state.ThrowOnEmpty)
            {
                _il.Emit(OpCodes.Ldloc, state.HasValueLocal);
                _il.Emit(OpCodes.Brtrue, endLabel);
                _il.Emit(OpCodes.Call, ThrowNoElements);
                _il.Emit(OpCodes.Br, endLabel);
                return;
            }

            if (state.IsDirect && Nullable.GetUnderlyingType(state.ValueType) is { } underlying)
            {
                var emptyNull = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, state.HasValueLocal);
                _il.Emit(OpCodes.Brfalse, emptyNull);
                _il.Emit(OpCodes.Ldloc, state.BestLocal);
                _il.Emit(OpCodes.Newobj, state.ValueType.GetConstructor(new[] { underlying })!);
                _il.Emit(OpCodes.Stloc, resLocal);
                _il.Emit(OpCodes.Br, endLabel);
                _il.MarkLabel(emptyNull);
                EmitDefault(state.ValueType);
                _il.Emit(OpCodes.Stloc, resLocal);
                _il.Emit(OpCodes.Br, endLabel);
                return;
            }

            _il.Emit(OpCodes.Ldloc, state.HasValueLocal);
            _il.Emit(OpCodes.Brtrue, endLabel);
            EmitDefault(state.ValueType);
            _il.Emit(OpCodes.Stloc, resLocal);
            _il.Emit(OpCodes.Br, endLabel);
        }

        private static bool IsPredicateKind(LinqLoopKind kind) =>
            kind == LinqLoopKind.Any || kind == LinqLoopKind.All || kind == LinqLoopKind.Count ||
            kind == LinqLoopKind.First || kind == LinqLoopKind.FirstOrDefault;

        private bool TryEmitLinqLoop(MethodCallExpression node)
        {
            var kind = GetLinqLoopKind(node);
            if (kind == LinqLoopKind.None) return false;
            var hasLambda = node.Arguments.Count == 2;
            if (!hasLambda && (kind == LinqLoopKind.First || kind == LinqLoopKind.FirstOrDefault))
            {
                return TryEmitFirstNoPredicate(node, throwIfEmpty: kind == LinqLoopKind.First);
            }

            var isMinMax = kind == LinqLoopKind.Min || kind == LinqLoopKind.Max;
            var rawSource = node.Arguments[0];
            var lambda = hasLambda ? (LambdaExpression)node.Arguments[1] : null;
            var itemParam = lambda?.Parameters[0];
            var itemType = GetLinqItemType(node);
            var isReadAsWhere = WhereMerger.IsReadAsWhereCall(rawSource, itemType, out var unwrappedSource);
            var sourceExpr = isReadAsWhere ? unwrappedSource : rawSource;
            var sourceType = sourceExpr.Type;
            if (sourceType.IsValueType) return false;
            var resultType = kind == LinqLoopKind.Sum
                ? GetSumType(lambda!.ReturnType)!
                : kind == LinqLoopKind.Any || kind == LinqLoopKind.All
                    ? typeof(bool)
                    : kind == LinqLoopKind.Count
                        ? typeof(int)
                        : node.Type;

            // Sealed exact array T[]: single direct indexed loop, condition at top (ECMA-335 conformant stack height).
            if (sourceType == itemType.MakeArrayType())
            {
                if (!Emit(sourceExpr)) return false;
                var arrLocal = _il.DeclareLocal(sourceType);
                _il.Emit(OpCodes.Stloc, arrLocal);

                var notNullLabel = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, arrLocal);
                _il.Emit(OpCodes.Brtrue_S, notNullLabel);
                _il.Emit(OpCodes.Call, ThrowSourceNull);
                _il.MarkLabel(notNullLabel);

                var idxLocal = _il.DeclareLocal(typeof(int));
                var lenLocal = _il.DeclareLocal(typeof(int));
                var itemLocal = _il.DeclareLocal(itemType);
                var resultLocal = _il.DeclareLocal(resultType);
                MinMaxState minMax = default;

                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, idxLocal);
                _il.Emit(OpCodes.Ldloc, arrLocal);
                _il.Emit(OpCodes.Ldlen);
                _il.Emit(OpCodes.Conv_I4);
                _il.Emit(OpCodes.Stloc, lenLocal);
                if (isMinMax) minMax = InitMinMaxState(kind == LinqLoopKind.Min, resultType, resultLocal);
                else if (kind == LinqLoopKind.All) { _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stloc, resultLocal); }
                else if (kind != LinqLoopKind.First) { EmitDefault(resultType); _il.Emit(OpCodes.Stloc, resultLocal); }

                var loopHead = _il.DefineLabel();
                var loopNext = _il.DefineLabel();
                var loopExhausted = _il.DefineLabel();
                var done = _il.DefineLabel();

                _il.Emit(OpCodes.Ldloc, lenLocal);
                _il.Emit(OpCodes.Brfalse, loopExhausted);

                var hoistedLoopSlots = hasLambda ? UnpackLoopImmutableValueSlots(lambda!.Body) : null;
                try
                {
                    _il.MarkLabel(loopHead);
                    _il.Emit(OpCodes.Ldloc, idxLocal);
                    _il.Emit(OpCodes.Ldloc, lenLocal);
                    _il.Emit(OpCodes.Bge, loopExhausted);

                    _il.Emit(OpCodes.Ldloc, arrLocal);
                    _il.Emit(OpCodes.Ldloc, idxLocal);
                    EmitLoadElement(itemType);
                    _il.Emit(OpCodes.Stloc, itemLocal);

                    if (!EmitLoopBody(kind, itemParam, itemLocal, lambda?.Body, resultLocal, in minMax, loopNext, done)) return false;

                    _il.MarkLabel(loopNext);
                    _il.Emit(OpCodes.Ldloc, idxLocal);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, idxLocal);
                    _il.Emit(OpCodes.Br, loopHead);
                }
                finally
                {
                    RestoreSavedLocals(hoistedLoopSlots);
                }

                _il.MarkLabel(loopExhausted);
                if (kind == LinqLoopKind.First) _il.Emit(OpCodes.Call, ThrowNoMatch);
                else if (isMinMax) EmitMinMaxFinalize(in minMax, resultLocal, done);

                _il.MarkLabel(done);
                _il.Emit(OpCodes.Ldloc, resultLocal);
                if (kind == LinqLoopKind.Sum) EmitFromSumType(lambda!.ReturnType);
                return true;
            }

            // List<T> (and exact runtime T[] via Span<T>) fast path + lazy fallback for subclasses (e.g. Doubled : List<T>) or other IEnumerable<T>.
            ParameterExpression? freeOuterParam = null;
            if (hasLambda && !TryFindFreeOuterLocalParam(lambda!, _outerLocalParams, out freeOuterParam)) return false;

            var listType = typeof(List<>).MakeGenericType(itemType);
            var arrayType = itemType.MakeArrayType();
            var canBeArray = ListAsSpan != null && sourceType.IsAssignableFrom(arrayType);

            if (!Emit(sourceExpr)) return false;
            var srcLocal = _il.DeclareLocal(sourceType);
            _il.Emit(OpCodes.Stloc, srcLocal);

            var notNull = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, srcLocal);
            _il.Emit(OpCodes.Brtrue_S, notNull);
            _il.Emit(OpCodes.Call, ThrowSourceNull);
            _il.MarkLabel(notNull);

            var slowPath = _il.DefineLabel();
            var loopExhaustedLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            var listItemLocal = _il.DeclareLocal(itemType);
            var resLocal = _il.DeclareLocal(resultType);
            MinMaxState listMinMax = default;

            // Condition at loop head so forward entry and back-edge share the exact same evaluation stack height.
            var listHead = _il.DefineLabel();
            if (ListAsSpan != null)
            {
                // As LINQ does since .NET 9: faster than the enumerator, but a list that is changed meanwhile goes unnoticed.
                var spanType = typeof(Span<>).MakeGenericType(itemType);
                var spanLocal = _il.DeclareLocal(spanType);
                var spanIndexLocal = _il.DeclareLocal(typeof(int));
                var spanLenLocal = _il.DeclareLocal(typeof(int));

                var checkArray = canBeArray ? _il.DefineLabel() : slowPath;
                var spanReady = canBeArray ? _il.DefineLabel() : default;

                _il.Emit(OpCodes.Ldloc, srcLocal);
                _il.Emit(OpCodes.Callvirt, ObjectGetType);
                _il.Emit(OpCodes.Ldtoken, listType);
                _il.Emit(OpCodes.Call, TypeFromHandle);
                _il.Emit(OpCodes.Bne_Un, checkArray);

                _il.Emit(OpCodes.Ldloc, srcLocal);
                if (sourceType != listType) _il.Emit(OpCodes.Castclass, listType);
                _il.Emit(OpCodes.Call, ListAsSpan.MakeGenericMethod(itemType));
                _il.Emit(OpCodes.Stloc, spanLocal);

                if (canBeArray)
                {
                    _il.Emit(OpCodes.Br, spanReady);

                    _il.MarkLabel(checkArray);
                    // Exact type check avoids ArrayTypeMismatchException when a covariant Derived[] is passed as IEnumerable<Base>.
                    _il.Emit(OpCodes.Ldloc, srcLocal);
                    _il.Emit(OpCodes.Callvirt, ObjectGetType);
                    _il.Emit(OpCodes.Ldtoken, arrayType);
                    _il.Emit(OpCodes.Call, TypeFromHandle);
                    _il.Emit(OpCodes.Bne_Un, slowPath);

                    _il.Emit(OpCodes.Ldloc, srcLocal);
                    _il.Emit(OpCodes.Castclass, arrayType);
                    _il.Emit(OpCodes.Newobj, spanType.GetConstructor(new[] { arrayType })!);
                    _il.Emit(OpCodes.Stloc, spanLocal);

                    _il.MarkLabel(spanReady);
                }

                if (isMinMax) listMinMax = InitMinMaxState(kind == LinqLoopKind.Min, resultType, resLocal);
                else if (kind == LinqLoopKind.All) { _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stloc, resLocal); }
                else if (kind != LinqLoopKind.First) { EmitDefault(resultType); _il.Emit(OpCodes.Stloc, resLocal); }
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, spanIndexLocal);
                _il.Emit(OpCodes.Ldloca, spanLocal);
                _il.Emit(OpCodes.Call, spanType.GetProperty("Length")!.GetGetMethod()!);
                _il.Emit(OpCodes.Stloc, spanLenLocal);
                _il.Emit(OpCodes.Ldloc, spanLenLocal);
                _il.Emit(OpCodes.Brfalse, loopExhaustedLabel);

                var hoistedLoopSlots = hasLambda ? UnpackLoopImmutableValueSlots(lambda!.Body) : null;
                try
                {
                    _il.MarkLabel(listHead);
                    _il.Emit(OpCodes.Ldloc, spanIndexLocal);
                    _il.Emit(OpCodes.Ldloc, spanLenLocal);
                    _il.Emit(OpCodes.Bge, loopExhaustedLabel);

                    _il.Emit(OpCodes.Ldloca, spanLocal);
                    _il.Emit(OpCodes.Ldloc, spanIndexLocal);
                    _il.Emit(OpCodes.Call, spanType.GetProperty("Item")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Ldobj, itemType);
                    _il.Emit(OpCodes.Stloc, listItemLocal);

                    var listNext = _il.DefineLabel();
                    if (!EmitLoopBody(kind, itemParam, listItemLocal, lambda?.Body, resLocal, in listMinMax, listNext, endLabel)) return false;

                    _il.MarkLabel(listNext);
                    _il.Emit(OpCodes.Ldloc, spanIndexLocal);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, spanIndexLocal);
                    _il.Emit(OpCodes.Br, listHead);
                }
                finally
                {
                    RestoreSavedLocals(hoistedLoopSlots);
                }
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, srcLocal);
                _il.Emit(OpCodes.Callvirt, ObjectGetType);
                _il.Emit(OpCodes.Ldtoken, listType);
                _il.Emit(OpCodes.Call, TypeFromHandle);
                _il.Emit(OpCodes.Bne_Un, slowPath);

                if (isMinMax) listMinMax = InitMinMaxState(kind == LinqLoopKind.Min, resultType, resLocal);
                else if (kind == LinqLoopKind.All) { _il.Emit(OpCodes.Ldc_I4_1); _il.Emit(OpCodes.Stloc, resLocal); }
                else if (kind != LinqLoopKind.First) { EmitDefault(resultType); _il.Emit(OpCodes.Stloc, resLocal); }

                var listLocal = _il.DeclareLocal(listType);
                _il.Emit(OpCodes.Ldloc, srcLocal);
                if (sourceType != listType) _il.Emit(OpCodes.Castclass, listType);
                _il.Emit(OpCodes.Stloc, listLocal);
                _il.Emit(OpCodes.Ldloc, listLocal);
                _il.Emit(OpCodes.Callvirt, listType.GetProperty("Count")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brfalse, loopExhaustedLabel);

                var hoistedLoopSlots = hasLambda ? UnpackLoopImmutableValueSlots(lambda!.Body) : null;
                try
                {
                    var enumType = listType.GetNestedType("Enumerator")!.MakeGenericType(itemType);
                    var enumLocal = _il.DeclareLocal(enumType);
                    _il.Emit(OpCodes.Ldloc, listLocal);
                    _il.Emit(OpCodes.Callvirt, listType.GetMethod("GetEnumerator", Type.EmptyTypes)!);
                    _il.Emit(OpCodes.Stloc, enumLocal);

                    _il.MarkLabel(listHead);
                    _il.Emit(OpCodes.Ldloca, enumLocal);
                    _il.Emit(OpCodes.Call, enumType.GetMethod("MoveNext", Type.EmptyTypes)!);
                    _il.Emit(OpCodes.Brfalse, loopExhaustedLabel);

                    _il.Emit(OpCodes.Ldloca, enumLocal);
                    _il.Emit(OpCodes.Call, enumType.GetProperty("Current")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Stloc, listItemLocal);

                    if (!EmitLoopBody(kind, itemParam, listItemLocal, lambda?.Body, resLocal, in listMinMax, listHead, endLabel)) return false;
                    _il.Emit(OpCodes.Br, listHead);
                }
                finally
                {
                    RestoreSavedLocals(hoistedLoopSlots);
                }
            }

            _il.MarkLabel(loopExhaustedLabel);
            if (kind == LinqLoopKind.First)
            {
                _il.Emit(OpCodes.Call, ThrowNoMatch);
                _il.Emit(OpCodes.Br, endLabel);
            }
            else if (isMinMax)
            {
                EmitMinMaxFinalize(in listMinMax, resLocal, endLabel);
            }
            else
            {
                _il.Emit(OpCodes.Br, endLabel);
            }

            // Cold slow path: 1-arg Min/Max calls FrameLinq directly; 2-arg reads LazyFallback (or TypedLazyFallback) from closure slot.
            _il.MarkLabel(slowPath);
            if (!hasLambda)
            {
                _il.Emit(OpCodes.Ldloc, srcLocal);
                if (isReadAsWhere) _il.Emit(OpCodes.Call, WhereMerger.GetReadAsWhereMethod(itemType));
                _il.Emit(OpCodes.Call, GetNoSelectorMinMaxMethod(resultType, kind == LinqLoopKind.Min));
                _il.Emit(OpCodes.Stloc, resLocal);
            }
            else if (freeOuterParam == null)
            {
                Slot? singleSlot = null;
                var capturedCount = _typedInputs ? CountCapturedSlots(lambda!, _slots, out singleSlot) : -1;
                if (_typedInputs && CanUseTypedFallback(kind, capturedCount, singleSlot))
                {
                    if (!EmitIndexedClosureSlot(typeof(TypedLazyFallback))) return false;
                    _il.Emit(OpCodes.Ldloc, srcLocal);
                    if (isReadAsWhere) _il.Emit(OpCodes.Call, WhereMerger.GetReadAsWhereMethod(itemType));
                    if (capturedCount == 0)
                    {
                        var def0 = kind switch
                        {
                            LinqLoopKind.Any => TypedFallbackAny0,
                            LinqLoopKind.All => TypedFallbackAll0,
                            LinqLoopKind.Count => TypedFallbackCount0,
                            LinqLoopKind.First => TypedFallbackFirst0,
                            LinqLoopKind.FirstOrDefault => TypedFallbackFirstOrDefault0,
                            _ => throw new NotSupportedException(),
                        };
                        _il.Emit(OpCodes.Callvirt, def0.MakeGenericMethod(itemType));
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldarg, (short)(singleSlot!.Index + 1));
                        var def1 = kind switch
                        {
                            LinqLoopKind.Any => TypedFallbackAny1,
                            LinqLoopKind.All => TypedFallbackAll1,
                            LinqLoopKind.Count => TypedFallbackCount1,
                            LinqLoopKind.First => TypedFallbackFirst1,
                            LinqLoopKind.FirstOrDefault => TypedFallbackFirstOrDefault1,
                            _ => throw new NotSupportedException(),
                        };
                        _il.Emit(OpCodes.Callvirt, def1.MakeGenericMethod(singleSlot.Type, itemType));
                    }

                    _il.Emit(OpCodes.Stloc, resLocal);
                }
                else
                {
                    MethodInfo runMethod;
                    if (kind == LinqLoopKind.Sum) runMethod = GetFallbackSumMethod(lambda!.ReturnType, hasOuter: false).MakeGenericMethod(itemType);
                    else if (isMinMax) runMethod = GetFallbackMinMaxMethod(resultType, kind == LinqLoopKind.Min, hasOuter: false, itemType, null);
                    else
                    {
                        var def = kind switch
                        {
                            LinqLoopKind.Any => FallbackAny,
                            LinqLoopKind.All => FallbackAll,
                            LinqLoopKind.Count => FallbackCount,
                            LinqLoopKind.First => FallbackFirst,
                            LinqLoopKind.FirstOrDefault => FallbackFirstOrDefault,
                            _ => throw new NotSupportedException(),
                        };
                        runMethod = def.MakeGenericMethod(itemType);
                    }

                    if (!EmitIndexedClosureSlot(typeof(FrameLinq.LazyFallback))) return false;
                    _il.Emit(OpCodes.Ldloc, srcLocal);
                    if (isReadAsWhere) _il.Emit(OpCodes.Call, WhereMerger.GetReadAsWhereMethod(itemType));
                    if (_typedInputs && capturedCount == 0) _il.Emit(OpCodes.Ldsfld, DummyClosureField);
                    else EmitFallbackFrame();
                    _il.Emit(OpCodes.Callvirt, runMethod);
                    if (kind == LinqLoopKind.Sum) EmitToSumType(lambda!.ReturnType);
                    _il.Emit(OpCodes.Stloc, resLocal);
                }
            }
            else
            {
                if (!_locals.TryGetValue(freeOuterParam, out var outerLocal)) return false;
                var capturedCount = _typedInputs ? CountCapturedSlots(lambda!, _slots, out _) : -1;
                MethodInfo runMethod;
                if (kind == LinqLoopKind.Sum) runMethod = GetFallbackSumMethod(lambda!.ReturnType, hasOuter: true).MakeGenericMethod(freeOuterParam.Type, itemType);
                else if (isMinMax) runMethod = GetFallbackMinMaxMethod(resultType, kind == LinqLoopKind.Min, hasOuter: true, itemType, freeOuterParam.Type);
                else
                {
                    var def = kind switch
                    {
                        LinqLoopKind.Any => FallbackAnyOuter,
                        LinqLoopKind.All => FallbackAllOuter,
                        LinqLoopKind.Count => FallbackCountOuter,
                        LinqLoopKind.First => FallbackFirstOuter,
                        LinqLoopKind.FirstOrDefault => FallbackFirstOrDefaultOuter,
                        _ => throw new NotSupportedException(),
                    };
                    runMethod = def.MakeGenericMethod(freeOuterParam.Type, itemType);
                }

                if (!EmitIndexedClosureSlot(typeof(FrameLinq.LazyFallback))) return false;
                _il.Emit(OpCodes.Ldloc, srcLocal);
                if (isReadAsWhere) _il.Emit(OpCodes.Call, WhereMerger.GetReadAsWhereMethod(itemType));
                if (_typedInputs && capturedCount == 0) _il.Emit(OpCodes.Ldsfld, DummyClosureField);
                else EmitFallbackFrame();
                _il.Emit(OpCodes.Ldloc, outerLocal);
                _il.Emit(OpCodes.Callvirt, runMethod);
                if (kind == LinqLoopKind.Sum) EmitToSumType(lambda!.ReturnType);
                _il.Emit(OpCodes.Stloc, resLocal);
            }

            _il.MarkLabel(endLabel);
            _il.Emit(OpCodes.Ldloc, resLocal);
            if (kind == LinqLoopKind.Sum) EmitFromSumType(lambda!.ReturnType);
            return true;
        }

        /// <summary>Turns a value on the stack into one of the type in which the sum is kept. Null counts as zero.</summary>
        private void EmitToSumType(Type valueType)
        {
            if (Nullable.GetUnderlyingType(valueType) is { } underlying)
            {
                var local = _il.DeclareLocal(valueType);
                _il.Emit(OpCodes.Stloc, local);
                _il.Emit(OpCodes.Ldloca, local);
                _il.Emit(OpCodes.Call, valueType.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                valueType = underlying;
            }

            if (valueType == typeof(float)) _il.Emit(OpCodes.Conv_R8);
        }

        private void EmitFromSumType(Type valueType)
        {
            var underlying = Nullable.GetUnderlyingType(valueType);
            if ((underlying ?? valueType) == typeof(float)) _il.Emit(OpCodes.Conv_R4);
            if (underlying != null) _il.Emit(OpCodes.Newobj, valueType.GetConstructor(new[] { underlying })!);
        }

        private bool EmitAddToSum(Expression value, LocalBuilder sumLocal, Label nextLabel)
        {
            // What WhereMerger makes of Where(...).Sum(...): other items are skipped.
            if (value is ConditionalExpression { IfFalse: DefaultExpression _ } conditional)
            {
                if (!EmitBranchIfFalse(conditional.Test, nextLabel)) return false;
                value = conditional.IfTrue;
            }

            // Skip decimal.op_Addition on null decimal? elements.
            if (value.Type == typeof(decimal?))
            {
                if (!Emit(value)) return false;
                var decNullable = _il.DeclareLocal(typeof(decimal?));
                _il.Emit(OpCodes.Stloc, decNullable);
                _il.Emit(OpCodes.Ldloca, decNullable);
                _il.Emit(OpCodes.Call, typeof(decimal?).GetProperty("HasValue")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brfalse, nextLabel);
                _il.Emit(OpCodes.Ldloc, sumLocal);
                _il.Emit(OpCodes.Ldloca, decNullable);
                _il.Emit(OpCodes.Call, typeof(decimal?).GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                _il.Emit(OpCodes.Call, AddDecimals);
                _il.Emit(OpCodes.Stloc, sumLocal);
                return true;
            }

            _il.Emit(OpCodes.Ldloc, sumLocal);
            if (!Emit(value)) return false;
            EmitToSumType(value.Type);
            if (sumLocal.LocalType == typeof(decimal)) _il.Emit(OpCodes.Call, AddDecimals);
            else _il.Emit(sumLocal.LocalType == typeof(double) ? OpCodes.Add : OpCodes.Add_Ovf);
            _il.Emit(OpCodes.Stloc, sumLocal);
            return true;
        }

        private bool EmitLoopBody(
            LinqLoopKind kind,
            ParameterExpression? itemParam,
            LocalBuilder itemLocal,
            Expression? bodyExpr,
            LocalBuilder resultLocal,
            in MinMaxState minMax,
            Label nextLabel,
            Label doneLabel)
        {
            if (itemParam == null)
            {
                return EmitMinMaxStep(null, itemLocal, resultLocal, in minMax, nextLabel, doneLabel);
            }

            var hadPrevious = _locals.TryGetValue(itemParam, out var previousLocal);
            _locals[itemParam] = itemLocal;
            List<(ParameterExpression Param, bool HadPrev, LocalBuilder? Prev)>? savedLoopLocals = null;
            try
            {
                // Unpack loop-only non-nullable value-type slots and fresh copies of any mutable value-type
                // slots or outer variables used directly in this predicate, once per invocation.
                savedLoopLocals = PrepareLoopBodyLocals(bodyExpr!);

                _outerLocalParams.Add(itemParam);
                try
                {
                    switch (kind)
                    {
                        case LinqLoopKind.Any:
                            if (!EmitBranchIfFalse(bodyExpr!, nextLabel)) return false;
                            _il.Emit(OpCodes.Ldc_I4_1);
                            _il.Emit(OpCodes.Stloc, resultLocal);
                            _il.Emit(OpCodes.Br, doneLabel);
                            return true;
                        case LinqLoopKind.All:
                            if (!EmitBranchIfTrue(bodyExpr!, nextLabel)) return false;
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Stloc, resultLocal);
                            _il.Emit(OpCodes.Br, doneLabel);
                            return true;
                        case LinqLoopKind.Sum:
                            return EmitAddToSum(bodyExpr!, resultLocal, nextLabel);
                        case LinqLoopKind.Count:
                            if (!EmitBranchIfFalse(bodyExpr!, nextLabel)) return false;
                            _il.Emit(OpCodes.Ldloc, resultLocal);
                            _il.Emit(OpCodes.Ldc_I4_1);
                            _il.Emit(OpCodes.Add);
                            _il.Emit(OpCodes.Stloc, resultLocal);
                            return true;
                        case LinqLoopKind.First:
                        case LinqLoopKind.FirstOrDefault:
                            if (!EmitBranchIfFalse(bodyExpr!, nextLabel)) return false;
                            _il.Emit(OpCodes.Ldloc, itemLocal);
                            _il.Emit(OpCodes.Stloc, resultLocal);
                            _il.Emit(OpCodes.Br, doneLabel);
                            return true;
                        case LinqLoopKind.Min:
                        case LinqLoopKind.Max:
                            return EmitMinMaxStep(bodyExpr, itemLocal, resultLocal, in minMax, nextLabel, doneLabel);
                        default:
                            return false;
                    }
                }
                finally
                {
                    _outerLocalParams.RemoveAt(_outerLocalParams.Count - 1);
                }
            }
            finally
            {
                if (savedLoopLocals != null)
                {
                    for (var i = savedLoopLocals.Count - 1; i >= 0; i--)
                    {
                        var (p, had, prev) = savedLoopLocals[i];
                        if (had) _locals[p] = prev!;
                        else _locals.Remove(p);
                    }
                }

                if (hadPrevious) _locals[itemParam] = previousLocal!;
                else _locals.Remove(itemParam);
            }
        }

        private List<(ParameterExpression Param, bool HadPrev, LocalBuilder? Prev)>? UnpackLoopImmutableValueSlots(Expression root)
        {
            var hasCandidates = false;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (!_locals.ContainsKey(s.Parameter) &&
                    s.Type.IsValueType && Nullable.GetUnderlyingType(s.Type) == null &&
                    !FrameLambda.IsMutableValueType(s.Type))
                {
                    hasCandidates = true;
                    break;
                }
            }

            if (!hasCandidates) return null;

            var collector = new DirectParameterCollector();
            collector.Visit(root);
            List<(ParameterExpression, bool, LocalBuilder?)>? saved = null;

            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (!collector.Used.Contains(s.Parameter) || _locals.ContainsKey(s.Parameter)) continue;
                if (!s.Type.IsValueType || Nullable.GetUnderlyingType(s.Type) != null || FrameLambda.IsMutableValueType(s.Type)) continue;
                (saved ??= new List<(ParameterExpression, bool, LocalBuilder?)>()).Add((s.Parameter, false, null));
                UnpackSlot(s);
            }

            return saved;
        }

        private void RestoreSavedLocals(List<(ParameterExpression Param, bool HadPrev, LocalBuilder? Prev)>? saved)
        {
            if (saved == null) return;
            for (var i = saved.Count - 1; i >= 0; i--)
            {
                var (p, had, prev) = saved[i];
                if (had) _locals[p] = prev!;
                else _locals.Remove(p);
            }
        }

        private List<(ParameterExpression Param, bool HadPrev, LocalBuilder? Prev)>? PrepareLoopBodyLocals(Expression root)
        {
            var hasCandidates = false;
            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (FrameLambda.IsMutableValueType(s.Type) ||
                    (!_locals.ContainsKey(s.Parameter) && s.Type.IsValueType && Nullable.GetUnderlyingType(s.Type) == null))
                {
                    hasCandidates = true;
                    break;
                }
            }

            if (!hasCandidates)
            {
                for (var i = 0; i < _outerLocalParams.Count; i++)
                {
                    if (FrameLambda.IsMutableValueType(_outerLocalParams[i].Type))
                    {
                        hasCandidates = true;
                        break;
                    }
                }
            }

            if (!hasCandidates) return null;

            var collector = new DirectParameterCollector();
            collector.Visit(root);
            List<(ParameterExpression, bool, LocalBuilder?)>? saved = null;

            for (var i = 0; i < _slots.Count; i++)
            {
                var s = _slots[i];
                if (!collector.Used.Contains(s.Parameter)) continue;
                var isMutable = FrameLambda.IsMutableValueType(s.Type);
                var had = _locals.TryGetValue(s.Parameter, out var prev);
                if (!isMutable && had) continue;
                (saved ??= new List<(ParameterExpression, bool, LocalBuilder?)>()).Add((s.Parameter, had, prev));
                UnpackSlot(s);
            }

            for (var i = 0; i < _outerLocalParams.Count; i++)
            {
                var outer = _outerLocalParams[i];
                if (!FrameLambda.IsMutableValueType(outer.Type) || !collector.Used.Contains(outer)) continue;
                if (!_locals.TryGetValue(outer, out var prev)) continue;
                (saved ??= new List<(ParameterExpression, bool, LocalBuilder?)>()).Add((outer, true, prev));
                var copy = _il.DeclareLocal(outer.Type);
                _il.Emit(OpCodes.Ldloc, prev);
                _il.Emit(OpCodes.Stloc, copy);
                _locals[outer] = copy;
            }

            return saved;
        }

        private sealed class DirectParameterCollector : ExpressionVisitor
        {
            public HashSet<ParameterExpression> Used { get; } = new HashSet<ParameterExpression>();

            protected override Expression VisitParameter(ParameterExpression node)
            {
                Used.Add(node);
                return node;
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (IsInlinableLinq(node))
                {
                    // Only visit source; nested predicate body unpacks its own loop-only slots if entered.
                    Visit(node.Arguments[0]);
                    return node;
                }

                return base.VisitMethodCall(node);
            }
        }

        private static bool TryFindFreeOuterLocalParam(LambdaExpression predicate, List<ParameterExpression>? outerLocalParams,
            out ParameterExpression? outerParam)
        {
            outerParam = null;
            if (outerLocalParams == null || outerLocalParams.Count == 0) return true;
            var free = FrameLambda.FreeVariables.Of(predicate).Free;
            for (var i = 0; i < outerLocalParams.Count; i++)
            {
                var p = outerLocalParams[i];
                if (free.Contains(p) && !ReferenceEquals(outerParam, p))
                {
                    if (outerParam != null) return false;
                    outerParam = p;
                }
            }

            return true;
        }

        private static bool CanUseTypedFallback(LinqLoopKind kind, int capturedCount, Slot? singleSlot) =>
            IsPredicateKind(kind) &&
            (capturedCount == 0 || (capturedCount == 1 && !FrameLambda.IsMutableValueType(singleSlot!.Type)));

        private static int CountCapturedSlots(LambdaExpression predicate, IReadOnlyList<Slot> slots, out Slot? singleSlot)
        {
            singleSlot = null;
            if (slots.Count == 0) return 0;
            var free = FrameLambda.FreeVariables.Of(predicate).Free;
            var count = 0;
            for (var i = 0; i < slots.Count; i++)
            {
                if (free.Contains(slots[i].Parameter))
                {
                    if (count == 0) singleSlot = slots[i];
                    else singleSlot = null;
                    count++;
                }
            }

            return count;
        }

        private sealed class TypedLazyFallback
        {
            private readonly LambdaExpression _predicate;
            private readonly ParameterExpression? _capturedSlot;
            private volatile Delegate? _compiled;

            public TypedLazyFallback(LambdaExpression predicate, ParameterExpression? capturedSlot = null)
            {
                _predicate = predicate;
                _capturedSlot = capturedSlot;
            }

            private Delegate GetCompiled()
            {
                if (_compiled != null) return _compiled;
                var item = _predicate.Parameters[0];
                var compiled = _capturedSlot == null
                    ? Expression.Lambda(typeof(Func<,>).MakeGenericType(item.Type, _predicate.ReturnType), _predicate.Body, item).Compile()
                    : Expression.Lambda(typeof(Func<,,>).MakeGenericType(_capturedSlot.Type, item.Type, _predicate.ReturnType), _predicate.Body, _capturedSlot, item).Compile();
                return _compiled = compiled;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool Any0<T>(IEnumerable<T> source) => FrameLinq.Any(source, (Func<T, bool>)GetCompiled());

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool All0<T>(IEnumerable<T> source) => FrameLinq.All(source, (Func<T, bool>)GetCompiled());

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Count0<T>(IEnumerable<T> source) => FrameLinq.Count(source, (Func<T, bool>)GetCompiled());

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T First0<T>(IEnumerable<T> source) => FrameLinq.First(source, (Func<T, bool>)GetCompiled());

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T FirstOrDefault0<T>(IEnumerable<T> source) => FrameLinq.FirstOrDefault(source, (Func<T, bool>)GetCompiled());

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool Any1<TSlot, T>(IEnumerable<T> source, TSlot slot) => FrameLinq.AnyOuter(source, (Func<TSlot, T, bool>)GetCompiled(), slot);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public bool All1<TSlot, T>(IEnumerable<T> source, TSlot slot) => FrameLinq.AllOuter(source, (Func<TSlot, T, bool>)GetCompiled(), slot);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public int Count1<TSlot, T>(IEnumerable<T> source, TSlot slot) => FrameLinq.CountOuter(source, (Func<TSlot, T, bool>)GetCompiled(), slot);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T First1<TSlot, T>(IEnumerable<T> source, TSlot slot) => FrameLinq.FirstOuter(source, (Func<TSlot, T, bool>)GetCompiled(), slot);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public T FirstOrDefault1<TSlot, T>(IEnumerable<T> source, TSlot slot) => FrameLinq.FirstOrDefaultOuter(source, (Func<TSlot, T, bool>)GetCompiled(), slot);
        }

        private bool EmitLogical(BinaryExpression node)
        {
            if (node.Method != null || node.IsLifted) return false;
            var shortLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            if (node.NodeType == ExpressionType.AndAlso)
            {
                if (!EmitBranchIfFalse(node, shortLabel)) return false;
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Br_S, endLabel);
                _il.MarkLabel(shortLabel);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.MarkLabel(endLabel);
            }
            else
            {
                if (!EmitBranchIfTrue(node, shortLabel)) return false;
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Br_S, endLabel);
                _il.MarkLabel(shortLabel);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.MarkLabel(endLabel);
            }

            return true;
        }

        private bool EmitBranchIfFalse(Expression node, Label target)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node.NodeType == ExpressionType.AndAlso && node is BinaryExpression and && and.Method == null && !and.IsLifted)
            {
                var terms = new List<Expression>();
                CollectChain(and, ExpressionType.AndAlso, terms);
                for (var i = 0; i < terms.Count; i++)
                {
                    if (!EmitBranchIfFalse(terms[i], target)) return false;
                }

                return true;
            }

            if (node.NodeType == ExpressionType.OrElse && node is BinaryExpression or && or.Method == null && !or.IsLifted)
            {
                var fallthrough = _il.DefineLabel();
                var terms = new List<Expression>();
                CollectChain(or, ExpressionType.OrElse, terms);
                for (var i = 0; i < terms.Count - 1; i++)
                {
                    if (!EmitBranchIfTrue(terms[i], fallthrough)) return false;
                }

                if (!EmitBranchIfFalse(terms[terms.Count - 1], target)) return false;
                _il.MarkLabel(fallthrough);
                return true;
            }

            if (node.NodeType == ExpressionType.Not && node is UnaryExpression not && not.Method == null && !not.IsLifted && not.Type == typeof(bool))
            {
                return EmitBranchIfTrue(not.Operand, target);
            }

            if (node is BinaryExpression strCmp && IsStringNullComparison(strCmp, out var strOperand))
            {
                if (!Emit(strOperand)) return false;
                _il.Emit(strCmp.NodeType == ExpressionType.Equal ? OpCodes.Brtrue : OpCodes.Brfalse, target);
                return true;
            }

            if (node is BinaryExpression cmp && cmp.Method == null && !cmp.IsLifted && CanEmitComparisonBranch(cmp))
            {
                return EmitComparisonBranch(cmp, jumpIfTrue: false, target);
            }

            if (!Emit(node)) return false;
            _il.Emit(OpCodes.Brfalse, target);
            return true;
        }

        private bool EmitBranchIfTrue(Expression node, Label target)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node.NodeType == ExpressionType.OrElse && node is BinaryExpression or && or.Method == null && !or.IsLifted)
            {
                var terms = new List<Expression>();
                CollectChain(or, ExpressionType.OrElse, terms);
                for (var i = 0; i < terms.Count; i++)
                {
                    if (!EmitBranchIfTrue(terms[i], target)) return false;
                }

                return true;
            }

            if (node.NodeType == ExpressionType.AndAlso && node is BinaryExpression and && and.Method == null && !and.IsLifted)
            {
                var fallthrough = _il.DefineLabel();
                var terms = new List<Expression>();
                CollectChain(and, ExpressionType.AndAlso, terms);
                for (var i = 0; i < terms.Count - 1; i++)
                {
                    if (!EmitBranchIfFalse(terms[i], fallthrough)) return false;
                }

                if (!EmitBranchIfTrue(terms[terms.Count - 1], target)) return false;
                _il.MarkLabel(fallthrough);
                return true;
            }

            if (node.NodeType == ExpressionType.Not && node is UnaryExpression not && not.Method == null && !not.IsLifted && not.Type == typeof(bool))
            {
                return EmitBranchIfFalse(not.Operand, target);
            }

            if (node is BinaryExpression strCmp && IsStringNullComparison(strCmp, out var strOperand))
            {
                if (!Emit(strOperand)) return false;
                _il.Emit(strCmp.NodeType == ExpressionType.Equal ? OpCodes.Brfalse : OpCodes.Brtrue, target);
                return true;
            }

            if (node is BinaryExpression cmp && cmp.Method == null && !cmp.IsLifted && CanEmitComparisonBranch(cmp))
            {
                return EmitComparisonBranch(cmp, jumpIfTrue: true, target);
            }

            if (!Emit(node)) return false;
            _il.Emit(OpCodes.Brtrue, target);
            return true;
        }

        private static void CollectChain(BinaryExpression root, ExpressionType kind, List<Expression> terms)
        {
            var stack = new Stack<Expression>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current.NodeType == kind && current is BinaryExpression bin && bin.Method == null && !bin.IsLifted)
                {
                    stack.Push(bin.Right);
                    stack.Push(bin.Left);
                }
                else
                {
                    terms.Add(current);
                }
            }
        }

        private static bool CanEmitComparisonBranch(BinaryExpression node)
        {
            var kind = node.NodeType;
            if (kind != ExpressionType.Equal && kind != ExpressionType.NotEqual &&
                kind != ExpressionType.LessThan && kind != ExpressionType.LessThanOrEqual &&
                kind != ExpressionType.GreaterThan && kind != ExpressionType.GreaterThanOrEqual)
            {
                return false;
            }

            var leftType = node.Left.Type;
            if (leftType != node.Right.Type) return false;
            if (!leftType.IsValueType) return kind == ExpressionType.Equal || kind == ExpressionType.NotEqual;
            return leftType.IsPrimitive || leftType.IsEnum;
        }

        private bool EmitComparisonBranch(BinaryExpression node, bool jumpIfTrue, Label target)
        {
            var kind = node.NodeType;
            var leftType = node.Left.Type;

            if (!leftType.IsValueType && (kind == ExpressionType.Equal || kind == ExpressionType.NotEqual))
            {
                if (node.Right is ConstantExpression { Value: null })
                {
                    if (!Emit(node.Left)) return false;
                    var jumpOnNull = (kind == ExpressionType.Equal) == jumpIfTrue;
                    _il.Emit(jumpOnNull ? OpCodes.Brfalse : OpCodes.Brtrue, target);
                    return true;
                }

                if (node.Left is ConstantExpression { Value: null })
                {
                    if (!Emit(node.Right)) return false;
                    var jumpOnNull = (kind == ExpressionType.Equal) == jumpIfTrue;
                    _il.Emit(jumpOnNull ? OpCodes.Brfalse : OpCodes.Brtrue, target);
                    return true;
                }
            }

            var isFloat = leftType == typeof(float) || leftType == typeof(double);
            var isUnsigned = IsUnsigned(leftType);

            if (!Emit(node.Left) || !Emit(node.Right)) return false;

            if (jumpIfTrue)
            {
                switch (kind)
                {
                    case ExpressionType.Equal: _il.Emit(OpCodes.Beq, target); return true;
                    case ExpressionType.NotEqual: _il.Emit(OpCodes.Bne_Un, target); return true;
                    case ExpressionType.LessThan: _il.Emit(isUnsigned ? OpCodes.Blt_Un : OpCodes.Blt, target); return true;
                    case ExpressionType.LessThanOrEqual: _il.Emit(isUnsigned ? OpCodes.Ble_Un : OpCodes.Ble, target); return true;
                    case ExpressionType.GreaterThan: _il.Emit(isUnsigned ? OpCodes.Bgt_Un : OpCodes.Bgt, target); return true;
                    case ExpressionType.GreaterThanOrEqual: _il.Emit(isUnsigned ? OpCodes.Bge_Un : OpCodes.Bge, target); return true;
                }
            }
            else
            {
                var useUn = isUnsigned || isFloat;
                switch (kind)
                {
                    case ExpressionType.Equal: _il.Emit(OpCodes.Bne_Un, target); return true;
                    case ExpressionType.NotEqual: _il.Emit(OpCodes.Beq, target); return true;
                    case ExpressionType.LessThan: _il.Emit(useUn ? OpCodes.Bge_Un : OpCodes.Bge, target); return true;
                    case ExpressionType.LessThanOrEqual: _il.Emit(useUn ? OpCodes.Bgt_Un : OpCodes.Bgt, target); return true;
                    case ExpressionType.GreaterThan: _il.Emit(useUn ? OpCodes.Ble_Un : OpCodes.Ble, target); return true;
                    case ExpressionType.GreaterThanOrEqual: _il.Emit(useUn ? OpCodes.Blt_Un : OpCodes.Blt, target); return true;
                }
            }

            return false;
        }

        private bool EmitCoalesce(BinaryExpression node)
        {
            if (node.Conversion != null) return false;
            if (node.Right.Type != node.Type &&
                (node.Type.IsValueType || node.Right.Type.IsValueType || !node.Type.IsAssignableFrom(node.Right.Type)))
            {
                return false;
            }

            var leftType = node.Left.Type;
            if (Nullable.GetUnderlyingType(leftType) is { } underlying)
            {
                if (!Emit(node.Left)) return false;
                var tmp = _il.DeclareLocal(leftType);
                _il.Emit(OpCodes.Stloc, tmp);
                var hasValueLabel = _il.DefineLabel();
                var endLabel = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloca, tmp);
                _il.Emit(OpCodes.Call, leftType.GetProperty("HasValue")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brtrue, hasValueLabel);
                if (!Emit(node.Right)) return false;
                _il.Emit(OpCodes.Br, endLabel);
                _il.MarkLabel(hasValueLabel);
                if (node.Type == leftType)
                {
                    _il.Emit(OpCodes.Ldloc, tmp);
                }
                else if (node.Type == underlying)
                {
                    _il.Emit(OpCodes.Ldloca, tmp);
                    _il.Emit(OpCodes.Call, leftType.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                }
                else
                {
                    return false;
                }

                _il.MarkLabel(endLabel);
                return true;
            }

            if (leftType.IsValueType || node.Type != leftType) return false;
            if (!Emit(node.Left)) return false;
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Brtrue, done);
            _il.Emit(OpCodes.Pop);
            if (!Emit(node.Right)) return false;
            _il.MarkLabel(done);
            return true;
        }

        private bool EmitArrayIndex(BinaryExpression node)
        {
            if (!Emit(node.Left) || !Emit(node.Right)) return false;
            EmitLoadElement(node.Type);
            return true;
        }

        private static bool IsStringNullComparison(BinaryExpression node, out Expression nonNullOperand)
        {
            if ((node.NodeType == ExpressionType.Equal || node.NodeType == ExpressionType.NotEqual) &&
                !node.IsLifted && (node.Method == StringEquality || node.Method == StringInequality))
            {
                if (node.Right is ConstantExpression { Value: null })
                {
                    nonNullOperand = node.Left;
                    return true;
                }

                if (node.Left is ConstantExpression { Value: null })
                {
                    nonNullOperand = node.Right;
                    return true;
                }
            }

            nonNullOperand = null!;
            return false;
        }

        private bool EmitBinary(BinaryExpression node)
        {
            if (node.Conversion != null) return false;
            if (node.IsLifted) return EmitLiftedBinary(node);

            if (IsStringNullComparison(node, out var strOperand))
            {
                if (!Emit(strOperand)) return false;
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Ceq);
                if (node.NodeType == ExpressionType.NotEqual) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                return true;
            }

            if (node.Method != null)
            {
                if (!Emit(node.Left) || !Emit(node.Right)) return false;
                _il.Emit(OpCodes.Call, node.Method);
                return true;
            }

            if (!Emit(node.Left) || !Emit(node.Right)) return false;
            return EmitBinaryOpcode(node.NodeType, node.Left.Type, node.Type);
        }

        private bool EmitBinaryOpcode(ExpressionType kind, Type leftType, Type resultType)
        {
            var isFloat = leftType == typeof(float) || leftType == typeof(double);
            var isUnsigned = IsUnsigned(leftType);

            switch (kind)
            {
                case ExpressionType.Equal: _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.NotEqual: _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.LessThan: _il.Emit(isUnsigned ? OpCodes.Clt_Un : OpCodes.Clt); return true;
                case ExpressionType.GreaterThan: _il.Emit(isUnsigned ? OpCodes.Cgt_Un : OpCodes.Cgt); return true;
                case ExpressionType.LessThanOrEqual: _il.Emit(isUnsigned || isFloat ? OpCodes.Cgt_Un : OpCodes.Cgt); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.GreaterThanOrEqual: _il.Emit(isUnsigned || isFloat ? OpCodes.Clt_Un : OpCodes.Clt); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.Add:
                    _il.Emit(OpCodes.Add);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.AddChecked:
                    _il.Emit(isFloat ? OpCodes.Add : isUnsigned ? OpCodes.Add_Ovf_Un : OpCodes.Add_Ovf);
                    EmitNarrowSubInt(resultType, isChecked: true);
                    return true;
                case ExpressionType.Subtract:
                    _il.Emit(OpCodes.Sub);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.SubtractChecked:
                    _il.Emit(isFloat ? OpCodes.Sub : isUnsigned ? OpCodes.Sub_Ovf_Un : OpCodes.Sub_Ovf);
                    EmitNarrowSubInt(resultType, isChecked: true);
                    return true;
                case ExpressionType.Multiply:
                    _il.Emit(OpCodes.Mul);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.MultiplyChecked:
                    _il.Emit(isFloat ? OpCodes.Mul : isUnsigned ? OpCodes.Mul_Ovf_Un : OpCodes.Mul_Ovf);
                    EmitNarrowSubInt(resultType, isChecked: true);
                    return true;
                case ExpressionType.Divide:
                    _il.Emit(isUnsigned ? OpCodes.Div_Un : OpCodes.Div);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.Modulo:
                    _il.Emit(isUnsigned ? OpCodes.Rem_Un : OpCodes.Rem);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.And:
                    _il.Emit(OpCodes.And);
                    return true;
                case ExpressionType.Or:
                    _il.Emit(OpCodes.Or);
                    return true;
                case ExpressionType.ExclusiveOr:
                    _il.Emit(OpCodes.Xor);
                    return true;
                case ExpressionType.LeftShift:
                    EmitShiftMask(leftType);
                    _il.Emit(OpCodes.Shl);
                    EmitNarrowSubInt(resultType, isChecked: false);
                    return true;
                case ExpressionType.RightShift:
                    EmitShiftMask(leftType);
                    _il.Emit(isUnsigned ? OpCodes.Shr_Un : OpCodes.Shr);
                    return true;
                default: return false;
            }
        }

        private void EmitShiftMask(Type leftType)
        {
            var t = leftType.IsEnum ? Enum.GetUnderlyingType(leftType) : leftType;
            var mask = t == typeof(long) || t == typeof(ulong) ? 63 : 31;
            _il.Emit(OpCodes.Ldc_I4_S, (sbyte)mask);
            _il.Emit(OpCodes.And);
        }

        private void EmitNarrowSubInt(Type type, bool isChecked)
        {
            var t = type.IsEnum ? Enum.GetUnderlyingType(type) : type;
            if (t == typeof(sbyte)) _il.Emit(isChecked ? OpCodes.Conv_Ovf_I1 : OpCodes.Conv_I1);
            else if (t == typeof(byte)) _il.Emit(isChecked ? OpCodes.Conv_Ovf_U1_Un : OpCodes.Conv_U1);
            else if (t == typeof(short)) _il.Emit(isChecked ? OpCodes.Conv_Ovf_I2 : OpCodes.Conv_I2);
            else if (t == typeof(ushort) || t == typeof(char)) _il.Emit(isChecked ? OpCodes.Conv_Ovf_U2_Un : OpCodes.Conv_U2);
        }

        private bool EmitLiftedOperand(Expression expr, ref Type? underlying, out LocalBuilder local)
        {
            if (underlying != null)
            {
                if (expr is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } conv && conv.Operand.Type == underlying)
                {
                    if (!Emit(conv.Operand))
                    {
                        local = null!;
                        return false;
                    }

                    local = _il.DeclareLocal(underlying);
                    _il.Emit(OpCodes.Stloc, local);
                    underlying = null;
                    return true;
                }

                if (expr is ConstantExpression { Value: not null } c && Nullable.GetUnderlyingType(c.Type) == underlying &&
                    !(_hoistedConstants != null && _constIndex < _hoistedConstants.Length && _hoistedConstants[_constIndex] != null))
                {
                    var ok = _parameterizeConstants
                        ? EmitIndexedClosureSlot(underlying)
                        : EmitLiteralConstant(c.Value, underlying);
                    if (!ok)
                    {
                        local = null!;
                        return false;
                    }

                    local = _il.DeclareLocal(underlying);
                    _il.Emit(OpCodes.Stloc, local);
                    underlying = null;
                    return true;
                }
            }

            if (!Emit(expr))
            {
                local = null!;
                return false;
            }

            local = _il.DeclareLocal(expr.Type);
            _il.Emit(OpCodes.Stloc, local);
            return true;
        }

        private bool EmitLiftedBinary(BinaryExpression node)
        {
            if (node.IsLiftedToNull) return EmitLiftedToNullBinary(node);
            if (node.Type != typeof(bool)) return false;
            var kind = node.NodeType;
            if (kind != ExpressionType.Equal && kind != ExpressionType.NotEqual &&
                kind != ExpressionType.LessThan && kind != ExpressionType.LessThanOrEqual &&
                kind != ExpressionType.GreaterThan && kind != ExpressionType.GreaterThanOrEqual)
            {
                return false;
            }

            if (kind == ExpressionType.Equal || kind == ExpressionType.NotEqual)
            {
                if (node.Right is ConstantExpression { Value: null } && Nullable.GetUnderlyingType(node.Left.Type) != null)
                {
                    if (!EmitAddress(node.Left)) return false;
                    _il.Emit(OpCodes.Call, node.Left.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    if (kind == ExpressionType.Equal) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                    return true;
                }

                if (node.Left is ConstantExpression { Value: null } && Nullable.GetUnderlyingType(node.Right.Type) != null)
                {
                    if (!EmitAddress(node.Right)) return false;
                    _il.Emit(OpCodes.Call, node.Right.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    if (kind == ExpressionType.Equal) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                    return true;
                }
            }

            var leftUnder = Nullable.GetUnderlyingType(node.Left.Type);
            var rightUnder = Nullable.GetUnderlyingType(node.Right.Type);
            if (leftUnder == null && rightUnder == null) return false;

            if (!EmitLiftedOperand(node.Left, ref leftUnder, out var leftLocal)) return false;
            if (!EmitLiftedOperand(node.Right, ref rightUnder, out var rightLocal)) return false;

            if (leftUnder == null && rightUnder == null)
            {
                return EmitUnwrappedComparison(node, leftLocal, null, rightLocal, null);
            }

            var endLabel = _il.DefineLabel();
            if (kind == ExpressionType.Equal || kind == ExpressionType.NotEqual)
            {
                var bothHaveValue = _il.DefineLabel();
                if (leftUnder != null && rightUnder != null)
                {
                    var hasL = _il.DeclareLocal(typeof(bool));
                    var hasR = _il.DeclareLocal(typeof(bool));
                    _il.Emit(OpCodes.Ldloca, leftLocal);
                    _il.Emit(OpCodes.Call, node.Left.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Stloc, hasL);
                    _il.Emit(OpCodes.Ldloca, rightLocal);
                    _il.Emit(OpCodes.Call, node.Right.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Stloc, hasR);

                    var notBoth = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, hasL);
                    _il.Emit(OpCodes.Brfalse_S, notBoth);
                    _il.Emit(OpCodes.Ldloc, hasR);
                    _il.Emit(OpCodes.Brtrue_S, bothHaveValue);

                    _il.MarkLabel(notBoth);
                    _il.Emit(OpCodes.Ldloc, hasL);
                    _il.Emit(OpCodes.Ldloc, hasR);
                    _il.Emit(OpCodes.Ceq);
                    if (kind == ExpressionType.NotEqual) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                    _il.Emit(OpCodes.Br, endLabel);
                }
                else
                {
                    var nullableLocal = leftUnder != null ? leftLocal : rightLocal;
                    var nullableType = leftUnder != null ? node.Left.Type : node.Right.Type;
                    _il.Emit(OpCodes.Ldloca, nullableLocal);
                    _il.Emit(OpCodes.Call, nullableType.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Brtrue_S, bothHaveValue);
                    _il.Emit(kind == ExpressionType.NotEqual ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Br, endLabel);
                }

                _il.MarkLabel(bothHaveValue);
            }
            else
            {
                var falseLabel = _il.DefineLabel();
                if (leftUnder != null)
                {
                    _il.Emit(OpCodes.Ldloca, leftLocal);
                    _il.Emit(OpCodes.Call, node.Left.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Brfalse, falseLabel);
                }

                if (rightUnder != null)
                {
                    _il.Emit(OpCodes.Ldloca, rightLocal);
                    _il.Emit(OpCodes.Call, node.Right.Type.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Brfalse, falseLabel);
                }

                if (!EmitUnwrappedComparison(node, leftLocal, leftUnder, rightLocal, rightUnder)) return false;
                _il.Emit(OpCodes.Br_S, endLabel);

                _il.MarkLabel(falseLabel);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.MarkLabel(endLabel);
                return true;
            }

            if (!EmitUnwrappedComparison(node, leftLocal, leftUnder, rightLocal, rightUnder)) return false;
            _il.MarkLabel(endLabel);
            return true;
        }

        private bool EmitUnwrappedComparison(BinaryExpression node, LocalBuilder leftLocal, Type? leftUnder, LocalBuilder rightLocal, Type? rightUnder)
        {
            if (leftUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, leftLocal);
                _il.Emit(OpCodes.Call, node.Left.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, leftLocal);
            }

            if (rightUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, rightLocal);
                _il.Emit(OpCodes.Call, node.Right.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, rightLocal);
            }

            if (node.Method != null)
            {
                _il.Emit(OpCodes.Call, node.Method);
                return true;
            }

            var valType = leftUnder ?? leftLocal.LocalType;
            var isFloat = valType == typeof(float) || valType == typeof(double);
            var isUnsigned = IsUnsigned(valType);
            switch (node.NodeType)
            {
                case ExpressionType.Equal: _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.NotEqual: _il.Emit(OpCodes.Ceq); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.LessThan: _il.Emit(isUnsigned ? OpCodes.Clt_Un : OpCodes.Clt); return true;
                case ExpressionType.GreaterThan: _il.Emit(isUnsigned ? OpCodes.Cgt_Un : OpCodes.Cgt); return true;
                case ExpressionType.LessThanOrEqual: _il.Emit(isUnsigned || isFloat ? OpCodes.Cgt_Un : OpCodes.Cgt); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                case ExpressionType.GreaterThanOrEqual: _il.Emit(isUnsigned || isFloat ? OpCodes.Clt_Un : OpCodes.Clt); _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); return true;
                default: return false;
            }
        }

        private bool EmitLiftedToNullBinary(BinaryExpression node)
        {
            var resultUnder = Nullable.GetUnderlyingType(node.Type);
            if (resultUnder == null) return false;
            var leftUnder = Nullable.GetUnderlyingType(node.Left.Type);
            var rightUnder = Nullable.GetUnderlyingType(node.Right.Type);
            if (leftUnder == null && rightUnder == null) return false;

            if (node.Method != null)
            {
                var ps = node.Method.GetParameters();
                if (ps.Length != 2 || ps[0].ParameterType.IsByRef || ps[1].ParameterType.IsByRef ||
                    ps[0].ParameterType != (leftUnder ?? node.Left.Type) ||
                    ps[1].ParameterType != (rightUnder ?? node.Right.Type) ||
                    node.Method.ReturnType != resultUnder)
                {
                    return false;
                }
            }

            // Three-valued logic for nullable bool & and | (e.g. false & null == false, true | null == true).
            if (node.Method == null && resultUnder == typeof(bool) &&
                (node.NodeType == ExpressionType.And || node.NodeType == ExpressionType.Or))
            {
                if (leftUnder != typeof(bool) || rightUnder != typeof(bool)) return false;
                if (!Emit(node.Left)) return false;
                var leftBool = _il.DeclareLocal(typeof(bool?));
                _il.Emit(OpCodes.Stloc, leftBool);
                if (!Emit(node.Right)) return false;
                var rightBool = _il.DeclareLocal(typeof(bool?));
                _il.Emit(OpCodes.Stloc, rightBool);

                var hasVal = typeof(bool?).GetProperty("HasValue")!.GetGetMethod()!;
                var getVal = typeof(bool?).GetMethod("GetValueOrDefault", Type.EmptyTypes)!;
                var ctor = typeof(bool?).GetConstructor(new[] { typeof(bool) })!;
                var leftIsNull = _il.DefineLabel();
                var shortResult = _il.DefineLabel();
                var retNull = _il.DefineLabel();
                var done = _il.DefineLabel();
                var isAnd = node.NodeType == ExpressionType.And;

                _il.Emit(OpCodes.Ldloca, leftBool);
                _il.Emit(OpCodes.Call, hasVal);
                _il.Emit(OpCodes.Brfalse, leftIsNull);
                _il.Emit(OpCodes.Ldloca, leftBool);
                _il.Emit(OpCodes.Call, getVal);
                _il.Emit(isAnd ? OpCodes.Brfalse : OpCodes.Brtrue, shortResult);
                _il.Emit(OpCodes.Ldloc, rightBool);
                _il.Emit(OpCodes.Br, done);

                _il.MarkLabel(leftIsNull);
                _il.Emit(OpCodes.Ldloca, rightBool);
                _il.Emit(OpCodes.Call, hasVal);
                _il.Emit(OpCodes.Brfalse, retNull);
                _il.Emit(OpCodes.Ldloca, rightBool);
                _il.Emit(OpCodes.Call, getVal);
                _il.Emit(isAnd ? OpCodes.Brfalse : OpCodes.Brtrue, shortResult);

                _il.MarkLabel(retNull);
                EmitDefault(typeof(bool?));
                _il.Emit(OpCodes.Br, done);

                _il.MarkLabel(shortResult);
                _il.Emit(isAnd ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Newobj, ctor);

                _il.MarkLabel(done);
                return true;
            }

            // Always evaluate BOTH Left and Right before checking HasValue so side effects and exceptions match C#.
            if (!EmitLiftedOperand(node.Left, ref leftUnder, out var leftLocal)) return false;
            if (!EmitLiftedOperand(node.Right, ref rightUnder, out var rightLocal)) return false;

            if (leftUnder == null && rightUnder == null)
            {
                _il.Emit(OpCodes.Ldloc, leftLocal);
                _il.Emit(OpCodes.Ldloc, rightLocal);
                if (node.Method != null) _il.Emit(OpCodes.Call, node.Method);
                else if (!EmitBinaryOpcode(node.NodeType, leftLocal.LocalType, resultUnder)) return false;
                _il.Emit(OpCodes.Newobj, node.Type.GetConstructor(new[] { resultUnder })!);
                return true;
            }

            var nullLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            if (leftUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, leftLocal);
                _il.Emit(OpCodes.Call, node.Left.Type.GetProperty("HasValue")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brfalse, nullLabel);
            }

            if (rightUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, rightLocal);
                _il.Emit(OpCodes.Call, node.Right.Type.GetProperty("HasValue")!.GetGetMethod()!);
                _il.Emit(OpCodes.Brfalse, nullLabel);
            }

            if (leftUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, leftLocal);
                _il.Emit(OpCodes.Call, node.Left.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, leftLocal);
            }

            if (rightUnder != null)
            {
                _il.Emit(OpCodes.Ldloca, rightLocal);
                _il.Emit(OpCodes.Call, node.Right.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, rightLocal);
            }

            if (node.Method != null)
            {
                _il.Emit(OpCodes.Call, node.Method);
            }
            else if (!EmitBinaryOpcode(node.NodeType, leftUnder ?? leftLocal.LocalType, resultUnder))
            {
                return false;
            }

            _il.Emit(OpCodes.Newobj, node.Type.GetConstructor(new[] { resultUnder })!);
            _il.Emit(OpCodes.Br, endLabel);

            _il.MarkLabel(nullLabel);
            EmitDefault(node.Type);

            _il.MarkLabel(endLabel);
            return true;
        }

        private bool EmitUnary(UnaryExpression node)
        {
            if (node.NodeType == ExpressionType.Convert || node.NodeType == ExpressionType.ConvertChecked)
            {
                return EmitConvert(node, node.NodeType == ExpressionType.ConvertChecked);
            }

            if (node.IsLifted) return EmitLiftedUnary(node);
            switch (node.NodeType)
            {
                case ExpressionType.Not:
                    if (!Emit(node.Operand)) return false;
                    if (node.Method != null) _il.Emit(OpCodes.Call, node.Method);
                    else if (node.Type == typeof(bool)) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                    else { _il.Emit(OpCodes.Not); EmitNarrowSubInt(node.Type, isChecked: false); }
                    return true;
                case ExpressionType.OnesComplement:
                    if (!Emit(node.Operand)) return false;
                    if (node.Method != null) _il.Emit(OpCodes.Call, node.Method);
                    else { _il.Emit(OpCodes.Not); EmitNarrowSubInt(node.Type, isChecked: false); }
                    return true;
                case ExpressionType.Negate:
                    if (!Emit(node.Operand)) return false;
                    if (node.Method != null) _il.Emit(OpCodes.Call, node.Method);
                    else { _il.Emit(OpCodes.Neg); EmitNarrowSubInt(node.Type, isChecked: false); }
                    return true;
                case ExpressionType.NegateChecked:
                    if (node.Method != null)
                    {
                        if (!Emit(node.Operand)) return false;
                        _il.Emit(OpCodes.Call, node.Method);
                        return true;
                    }

                    if (node.Type == typeof(float) || node.Type == typeof(double))
                    {
                        if (!Emit(node.Operand)) return false;
                        _il.Emit(OpCodes.Neg);
                        return true;
                    }

                    if (node.Type == typeof(long))
                    {
                        _il.Emit(OpCodes.Ldc_I8, 0L);
                        if (!Emit(node.Operand)) return false;
                        _il.Emit(OpCodes.Sub_Ovf);
                        return true;
                    }

                    if (node.Type == typeof(int) || node.Type == typeof(short) || node.Type == typeof(sbyte))
                    {
                        _il.Emit(OpCodes.Ldc_I4_0);
                        if (!Emit(node.Operand)) return false;
                        _il.Emit(OpCodes.Sub_Ovf);
                        EmitNarrowSubInt(node.Type, isChecked: true);
                        return true;
                    }

                    return false;
                case ExpressionType.UnaryPlus:
                    if (!Emit(node.Operand)) return false;
                    if (node.Method != null) _il.Emit(OpCodes.Call, node.Method);
                    return true;
                case ExpressionType.ArrayLength:
                    if (!Emit(node.Operand)) return false;
                    _il.Emit(OpCodes.Ldlen);
                    _il.Emit(OpCodes.Conv_I4);
                    return true;
                case ExpressionType.TypeAs:
                    if (node.Type.IsValueType) return false;
                    if (!Emit(node.Operand)) return false;
                    if (node.Operand.Type.IsValueType) _il.Emit(OpCodes.Box, node.Operand.Type);
                    _il.Emit(OpCodes.Isinst, node.Type);
                    return true;
                default:
                    return false;
            }
        }

        private bool EmitLiftedUnary(UnaryExpression node)
        {
            var opUnder = Nullable.GetUnderlyingType(node.Operand.Type);
            var resUnder = Nullable.GetUnderlyingType(node.Type);
            if (opUnder == null || resUnder == null) return false;

            if (node.Method != null)
            {
                var ps = node.Method.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType.IsByRef ||
                    ps[0].ParameterType != opUnder || node.Method.ReturnType != resUnder)
                {
                    return false;
                }
            }

            if (node.NodeType != ExpressionType.Not && node.NodeType != ExpressionType.OnesComplement &&
                node.NodeType != ExpressionType.Negate && node.NodeType != ExpressionType.NegateChecked &&
                node.NodeType != ExpressionType.UnaryPlus)
            {
                return false;
            }

            if (!Emit(node.Operand)) return false;
            var opLocal = _il.DeclareLocal(node.Operand.Type);
            _il.Emit(OpCodes.Stloc, opLocal);

            var nullLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloca, opLocal);
            _il.Emit(OpCodes.Call, node.Operand.Type.GetProperty("HasValue")!.GetGetMethod()!);
            _il.Emit(OpCodes.Brfalse, nullLabel);

            var getVal = node.Operand.Type.GetMethod("GetValueOrDefault", Type.EmptyTypes)!;
            if (node.Method != null)
            {
                _il.Emit(OpCodes.Ldloca, opLocal);
                _il.Emit(OpCodes.Call, getVal);
                _il.Emit(OpCodes.Call, node.Method);
            }
            else
            {
                switch (node.NodeType)
                {
                    case ExpressionType.Not:
                        _il.Emit(OpCodes.Ldloca, opLocal);
                        _il.Emit(OpCodes.Call, getVal);
                        if (resUnder == typeof(bool)) { _il.Emit(OpCodes.Ldc_I4_0); _il.Emit(OpCodes.Ceq); }
                        else { _il.Emit(OpCodes.Not); EmitNarrowSubInt(resUnder, isChecked: false); }
                        break;
                    case ExpressionType.OnesComplement:
                        _il.Emit(OpCodes.Ldloca, opLocal);
                        _il.Emit(OpCodes.Call, getVal);
                        _il.Emit(OpCodes.Not);
                        EmitNarrowSubInt(resUnder, isChecked: false);
                        break;
                    case ExpressionType.Negate:
                        _il.Emit(OpCodes.Ldloca, opLocal);
                        _il.Emit(OpCodes.Call, getVal);
                        _il.Emit(OpCodes.Neg);
                        EmitNarrowSubInt(resUnder, isChecked: false);
                        break;
                    case ExpressionType.NegateChecked:
                        if (resUnder == typeof(float) || resUnder == typeof(double))
                        {
                            _il.Emit(OpCodes.Ldloca, opLocal);
                            _il.Emit(OpCodes.Call, getVal);
                            _il.Emit(OpCodes.Neg);
                        }
                        else if (resUnder == typeof(long))
                        {
                            _il.Emit(OpCodes.Ldc_I8, 0L);
                            _il.Emit(OpCodes.Ldloca, opLocal);
                            _il.Emit(OpCodes.Call, getVal);
                            _il.Emit(OpCodes.Sub_Ovf);
                        }
                        else if (resUnder == typeof(int) || resUnder == typeof(short) || resUnder == typeof(sbyte))
                        {
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Ldloca, opLocal);
                            _il.Emit(OpCodes.Call, getVal);
                            _il.Emit(OpCodes.Sub_Ovf);
                            EmitNarrowSubInt(resUnder, isChecked: true);
                        }
                        else
                        {
                            return false;
                        }
                        break;
                    case ExpressionType.UnaryPlus:
                        _il.Emit(OpCodes.Ldloca, opLocal);
                        _il.Emit(OpCodes.Call, getVal);
                        break;
                    default:
                        return false;
                }
            }

            _il.Emit(OpCodes.Newobj, node.Type.GetConstructor(new[] { resUnder })!);
            _il.Emit(OpCodes.Br, endLabel);

            _il.MarkLabel(nullLabel);
            EmitDefault(node.Type);

            _il.MarkLabel(endLabel);
            return true;
        }

        private bool EmitConvert(UnaryExpression node, bool isChecked)
        {
            var from = node.Operand.Type;
            var to = node.Type;
            var toUnder = Nullable.GetUnderlyingType(to);
            var fromUnder = Nullable.GetUnderlyingType(from);

            if (node.Method != null)
            {
                var ps = node.Method.GetParameters();
                if (ps.Length != 1 || ps[0].ParameterType.IsByRef) return false;
                var paramType = ps[0].ParameterType;

                if (node.IsLifted)
                {
                    // Non-nullable -> Nullable<T> via user-defined conversion (e.g. int -> decimal? via Decimal.op_Implicit).
                    if (fromUnder == null && toUnder != null)
                    {
                        if (!Emit(node.Operand)) return false;
                        if (from != paramType && !EmitPrimitiveConversion(from, paramType, isChecked)) return false;
                        _il.Emit(OpCodes.Call, node.Method);
                        if (node.Method.ReturnType != toUnder && !EmitPrimitiveConversion(node.Method.ReturnType, toUnder, isChecked)) return false;
                        _il.Emit(OpCodes.Newobj, to.GetConstructor(new[] { toUnder })!);
                        return true;
                    }

                    // Nullable<T1> -> Nullable<T2> via user-defined conversion (e.g. int? -> decimal?, double? -> decimal?, decimal? -> int?).
                    if (fromUnder != null && toUnder != null)
                    {
                        if (!Emit(node.Operand)) return false;
                        var fromLocal = _il.DeclareLocal(from);
                        _il.Emit(OpCodes.Stloc, fromLocal);
                        var nullLabel = _il.DefineLabel();
                        var endLabel = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloca, fromLocal);
                        _il.Emit(OpCodes.Call, from.GetProperty("HasValue")!.GetGetMethod()!);
                        _il.Emit(OpCodes.Brfalse, nullLabel);
                        _il.Emit(OpCodes.Ldloca, fromLocal);
                        _il.Emit(OpCodes.Call, from.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                        if (fromUnder != paramType && !EmitPrimitiveConversion(fromUnder, paramType, isChecked)) return false;
                        _il.Emit(OpCodes.Call, node.Method);
                        if (node.Method.ReturnType != toUnder && !EmitPrimitiveConversion(node.Method.ReturnType, toUnder, isChecked)) return false;
                        _il.Emit(OpCodes.Newobj, to.GetConstructor(new[] { toUnder })!);
                        _il.Emit(OpCodes.Br, endLabel);
                        _il.MarkLabel(nullLabel);
                        EmitDefault(to);
                        _il.MarkLabel(endLabel);
                        return true;
                    }

                    // Nullable<T1> -> non-nullable T2 via user-defined conversion (e.g. (decimal)nullableInt).
                    if (fromUnder != null && toUnder == null)
                    {
                        if (!EmitAddress(node.Operand)) return false;
                        _il.Emit(OpCodes.Call, from.GetProperty("Value")!.GetGetMethod()!);
                        if (fromUnder != paramType && !EmitPrimitiveConversion(fromUnder, paramType, isChecked)) return false;
                        _il.Emit(OpCodes.Call, node.Method);
                        if (node.Method.ReturnType != to && !EmitPrimitiveConversion(node.Method.ReturnType, to, isChecked)) return false;
                        return true;
                    }

                    return false;
                }

                if (!Emit(node.Operand)) return false;
                if (from != paramType && !EmitPrimitiveConversion(from, paramType, isChecked)) return false;
                _il.Emit(OpCodes.Call, node.Method);
                if (node.Method.ReturnType != to && !EmitPrimitiveConversion(node.Method.ReturnType, to, isChecked)) return false;
                return true;
            }

            if (from == to) return Emit(node.Operand);

            if (to == typeof(object))
            {
                if (!Emit(node.Operand)) return false;
                if (from == typeof(bool)) _il.Emit(OpCodes.Call, BoxBoolMethod);
                else if (from.IsValueType) _il.Emit(OpCodes.Box, from);
                return true;
            }

            if (from == typeof(object))
            {
                if (!Emit(node.Operand)) return false;
                if (to.IsValueType) _il.Emit(OpCodes.Unbox_Any, to);
                else if (to != typeof(object)) _il.Emit(OpCodes.Castclass, to);
                return true;
            }

            if (toUnder != null)
            {
                if (fromUnder != null)
                {
                    if (!Emit(node.Operand)) return false;
                    var fromLocal = _il.DeclareLocal(from);
                    _il.Emit(OpCodes.Stloc, fromLocal);
                    var nullLabel = _il.DefineLabel();
                    var endLabel = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloca, fromLocal);
                    _il.Emit(OpCodes.Call, from.GetProperty("HasValue")!.GetGetMethod()!);
                    _il.Emit(OpCodes.Brfalse, nullLabel);
                    _il.Emit(OpCodes.Ldloca, fromLocal);
                    _il.Emit(OpCodes.Call, from.GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
                    if (fromUnder != toUnder && !EmitPrimitiveConversion(fromUnder, toUnder, isChecked)) return false;
                    _il.Emit(OpCodes.Newobj, to.GetConstructor(new[] { toUnder })!);
                    _il.Emit(OpCodes.Br, endLabel);
                    _il.MarkLabel(nullLabel);
                    EmitDefault(to);
                    _il.MarkLabel(endLabel);
                    return true;
                }

                if (!Emit(node.Operand)) return false;
                if (from != toUnder && !EmitPrimitiveConversion(from, toUnder, isChecked)) return false;
                _il.Emit(OpCodes.Newobj, to.GetConstructor(new[] { toUnder })!);
                return true;
            }

            if (fromUnder != null)
            {
                if (!EmitAddress(node.Operand)) return false;
                _il.Emit(OpCodes.Call, from.GetProperty("Value")!.GetGetMethod()!);
                if (fromUnder != to && !EmitPrimitiveConversion(fromUnder, to, isChecked)) return false;
                return true;
            }

            if (!from.IsValueType && !to.IsValueType)
            {
                if (!Emit(node.Operand)) return false;
                if (!to.IsAssignableFrom(from)) _il.Emit(OpCodes.Castclass, to);
                return true;
            }

            if (from.IsValueType && !to.IsValueType)
            {
                if (!Emit(node.Operand)) return false;
                _il.Emit(OpCodes.Box, from);
                if (!to.IsAssignableFrom(from)) _il.Emit(OpCodes.Castclass, to);
                return true;
            }

            if (!from.IsValueType && to.IsValueType)
            {
                if (!Emit(node.Operand)) return false;
                _il.Emit(OpCodes.Unbox_Any, to);
                return true;
            }

            if (!Emit(node.Operand)) return false;
            return EmitPrimitiveConversion(from, to, isChecked);
        }

        private bool EmitPrimitiveConversion(Type from, Type to, bool isChecked)
        {
            if (from.IsEnum) from = Enum.GetUnderlyingType(from);
            if (to.IsEnum) to = Enum.GetUnderlyingType(to);
            if (from == to) return true;
            if (!from.IsPrimitive || !to.IsPrimitive || from == typeof(bool) || to == typeof(bool) ||
                from == typeof(IntPtr) || to == typeof(IntPtr) || from == typeof(UIntPtr) || to == typeof(UIntPtr))
            {
                return false;
            }

            var fromUnsigned = IsUnsigned(from);
            var fromFloat = from == typeof(float) || from == typeof(double);
            if (to == typeof(float)) { if (fromUnsigned) _il.Emit(OpCodes.Conv_R_Un); _il.Emit(OpCodes.Conv_R4); return true; }
            if (to == typeof(double)) { if (fromUnsigned) _il.Emit(OpCodes.Conv_R_Un); _il.Emit(OpCodes.Conv_R8); return true; }

            if (isChecked)
            {
                if (to == typeof(sbyte)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_I1_Un : OpCodes.Conv_Ovf_I1); return true; }
                if (to == typeof(byte)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_U1_Un : OpCodes.Conv_Ovf_U1); return true; }
                if (to == typeof(short)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_I2_Un : OpCodes.Conv_Ovf_I2); return true; }
                if (to == typeof(ushort) || to == typeof(char)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_U2_Un : OpCodes.Conv_Ovf_U2); return true; }
                if (to == typeof(int)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_I4_Un : OpCodes.Conv_Ovf_I4); return true; }
                if (to == typeof(uint)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_U4_Un : OpCodes.Conv_Ovf_U4); return true; }
                if (to == typeof(long)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_I8_Un : OpCodes.Conv_Ovf_I8); return true; }
                if (to == typeof(ulong)) { _il.Emit(fromUnsigned ? OpCodes.Conv_Ovf_U8_Un : OpCodes.Conv_Ovf_U8); return true; }
                return false;
            }

            if (to == typeof(sbyte)) { _il.Emit(OpCodes.Conv_I1); return true; }
            if (to == typeof(byte)) { _il.Emit(OpCodes.Conv_U1); return true; }
            if (to == typeof(short)) { _il.Emit(OpCodes.Conv_I2); return true; }
            if (to == typeof(ushort) || to == typeof(char)) { _il.Emit(OpCodes.Conv_U2); return true; }
            if (to == typeof(int)) { _il.Emit(OpCodes.Conv_I4); return true; }
            if (to == typeof(uint)) { _il.Emit(OpCodes.Conv_U4); return true; }
            if (to == typeof(long)) { _il.Emit(fromUnsigned ? OpCodes.Conv_U8 : OpCodes.Conv_I8); return true; }
            if (to == typeof(ulong)) { _il.Emit(fromUnsigned || fromFloat ? OpCodes.Conv_U8 : OpCodes.Conv_I8); return true; }
            return false;
        }

        private bool EmitConditional(ConditionalExpression node)
        {
            var isVoid = node.Type == typeof(void);
            var falseLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            if (!EmitBranchIfFalse(node.Test, falseLabel)) return false;
            if (!Emit(node.IfTrue)) return false;
            if (isVoid && node.IfTrue.Type != typeof(void)) _il.Emit(OpCodes.Pop);
            _il.Emit(OpCodes.Br, endLabel);
            _il.MarkLabel(falseLabel);
            if (!Emit(node.IfFalse)) return false;
            if (isVoid && node.IfFalse.Type != typeof(void)) _il.Emit(OpCodes.Pop);
            _il.MarkLabel(endLabel);
            return true;
        }

        private bool EmitTypeIs(TypeBinaryExpression node)
        {
            if (!Emit(node.Expression)) return false;
            if (node.Expression.Type.IsValueType) _il.Emit(OpCodes.Box, node.Expression.Type);
            _il.Emit(OpCodes.Isinst, node.TypeOperand);
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Cgt_Un);
            return true;
        }

        private bool EmitNew(NewExpression node)
        {
            if (node.Constructor == null) return EmitDefault(node.Type);
            var parameters = node.Constructor.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType.IsByRef) return false;
            }

            for (var i = 0; i < node.Arguments.Count; i++)
            {
                if (!Emit(node.Arguments[i])) return false;
            }

            _il.Emit(OpCodes.Newobj, node.Constructor);
            return true;
        }

        private bool EmitMemberInit(MemberInitExpression node)
        {
            if (node.Type.IsValueType) return false;
            for (var i = 0; i < node.Bindings.Count; i++)
            {
                if (!(node.Bindings[i] is MemberAssignment)) return false;
            }

            if (!EmitNew(node.NewExpression)) return false;
            var objLocal = _il.DeclareLocal(node.Type);
            _il.Emit(OpCodes.Stloc, objLocal);

            for (var i = 0; i < node.Bindings.Count; i++)
            {
                var binding = (MemberAssignment)node.Bindings[i];
                _il.Emit(OpCodes.Ldloc, objLocal);
                if (!Emit(binding.Expression)) return false;
                if (binding.Member is PropertyInfo prop)
                {
                    var setter = prop.GetSetMethod(true);
                    if (setter == null) return false;
                    _il.Emit(OpCodes.Callvirt, setter);
                }
                else if (binding.Member is FieldInfo field)
                {
                    _il.Emit(OpCodes.Stfld, field);
                }
                else
                {
                    return false;
                }
            }

            _il.Emit(OpCodes.Ldloc, objLocal);
            return true;
        }

        private bool EmitNewArrayInit(NewArrayExpression node)
        {
            var elemType = node.Type.GetElementType()!;
            EmitInt(node.Expressions.Count);
            _il.Emit(OpCodes.Newarr, elemType);
            for (var i = 0; i < node.Expressions.Count; i++)
            {
                _il.Emit(OpCodes.Dup);
                EmitInt(i);
                if (elemType.IsValueType && !elemType.IsPrimitive && !elemType.IsEnum)
                {
                    _il.Emit(OpCodes.Ldelema, elemType);
                    if (!Emit(node.Expressions[i])) return false;
                    _il.Emit(OpCodes.Stobj, elemType);
                }
                else
                {
                    if (!Emit(node.Expressions[i])) return false;
                    EmitStoreElement(elemType);
                }
            }

            return true;
        }

        private bool EmitNewArrayBounds(NewArrayExpression node)
        {
            if (node.Expressions.Count != 1) return false;
            var elemType = node.Type.GetElementType()!;
            if (!Emit(node.Expressions[0])) return false;
            _il.Emit(OpCodes.Newarr, elemType);
            return true;
        }

        private bool EmitIndex(IndexExpression node)
        {
            if (node.Indexer != null)
            {
                var getter = node.Indexer.GetGetMethod(true);
                if (getter == null) return false;
                return EmitMethodInvocation(node.Object, getter, node.Arguments);
            }

            if (node.Object == null || node.Arguments.Count != 1) return false;
            if (!Emit(node.Object) || !Emit(node.Arguments[0])) return false;
            EmitLoadElement(node.Type);
            return true;
        }

        private bool EmitBlock(BlockExpression node)
        {
            var saved = new List<(ParameterExpression Param, bool HadPrev, LocalBuilder? Prev)>(node.Variables.Count);
            var prevOuterCount = _outerLocalParams.Count;
            for (var i = 0; i < node.Variables.Count; i++)
            {
                var v = node.Variables[i];
                var had = _locals.TryGetValue(v, out var prev);
                saved.Add((v, had, prev));
                _locals[v] = _il.DeclareLocal(v.Type);
                _outerLocalParams.Add(v);
            }

            try
            {
                var exprs = node.Expressions;
                for (var i = 0; i < exprs.Count; i++)
                {
                    var expr = exprs[i];
                    if (!Emit(expr)) return false;
                    var isLast = i == exprs.Count - 1;
                    if (!isLast && expr.Type != typeof(void)) _il.Emit(OpCodes.Pop);
                    else if (isLast && node.Type == typeof(void) && expr.Type != typeof(void)) _il.Emit(OpCodes.Pop);
                }

                return true;
            }
            finally
            {
                _outerLocalParams.RemoveRange(prevOuterCount, _outerLocalParams.Count - prevOuterCount);
                for (var i = saved.Count - 1; i >= 0; i--)
                {
                    var (p, had, prev) = saved[i];
                    if (had) _locals[p] = prev!;
                    else _locals.Remove(p);
                }
            }
        }

        private void EmitLoadElement(Type elemType)
        {
            if (!elemType.IsValueType) { _il.Emit(OpCodes.Ldelem_Ref); return; }
            var t = elemType.IsEnum ? Enum.GetUnderlyingType(elemType) : elemType;
            if (t == typeof(int)) _il.Emit(OpCodes.Ldelem_I4);
            else if (t == typeof(uint)) _il.Emit(OpCodes.Ldelem_U4);
            else if (t == typeof(long) || t == typeof(ulong)) _il.Emit(OpCodes.Ldelem_I8);
            else if (t == typeof(short)) _il.Emit(OpCodes.Ldelem_I2);
            else if (t == typeof(ushort) || t == typeof(char)) _il.Emit(OpCodes.Ldelem_U2);
            else if (t == typeof(sbyte)) _il.Emit(OpCodes.Ldelem_I1);
            else if (t == typeof(byte) || t == typeof(bool)) _il.Emit(OpCodes.Ldelem_U1);
            else if (t == typeof(float)) _il.Emit(OpCodes.Ldelem_R4);
            else if (t == typeof(double)) _il.Emit(OpCodes.Ldelem_R8);
            else _il.Emit(OpCodes.Ldelem, elemType);
        }

        private void EmitStoreElement(Type elemType)
        {
            if (!elemType.IsValueType) { _il.Emit(OpCodes.Stelem_Ref); return; }
            var t = elemType.IsEnum ? Enum.GetUnderlyingType(elemType) : elemType;
            if (t == typeof(int) || t == typeof(uint)) _il.Emit(OpCodes.Stelem_I4);
            else if (t == typeof(long) || t == typeof(ulong)) _il.Emit(OpCodes.Stelem_I8);
            else if (t == typeof(short) || t == typeof(ushort) || t == typeof(char)) _il.Emit(OpCodes.Stelem_I2);
            else if (t == typeof(sbyte) || t == typeof(byte) || t == typeof(bool)) _il.Emit(OpCodes.Stelem_I1);
            else if (t == typeof(float)) _il.Emit(OpCodes.Stelem_R4);
            else if (t == typeof(double)) _il.Emit(OpCodes.Stelem_R8);
            else _il.Emit(OpCodes.Stelem, elemType);
        }

        private void EmitInt(int value) => EmitInt(_il, value);

        private static void EmitInt(ILGenerator il, int value)
        {
            switch (value)
            {
                case -1: il.Emit(OpCodes.Ldc_I4_M1); break;
                case 0: il.Emit(OpCodes.Ldc_I4_0); break;
                case 1: il.Emit(OpCodes.Ldc_I4_1); break;
                case 2: il.Emit(OpCodes.Ldc_I4_2); break;
                case 3: il.Emit(OpCodes.Ldc_I4_3); break;
                case 4: il.Emit(OpCodes.Ldc_I4_4); break;
                case 5: il.Emit(OpCodes.Ldc_I4_5); break;
                case 6: il.Emit(OpCodes.Ldc_I4_6); break;
                case 7: il.Emit(OpCodes.Ldc_I4_7); break;
                case 8: il.Emit(OpCodes.Ldc_I4_8); break;
                default:
                    if (value >= sbyte.MinValue && value <= sbyte.MaxValue) il.Emit(OpCodes.Ldc_I4_S, (sbyte)value);
                    else il.Emit(OpCodes.Ldc_I4, value);
                    break;
            }
        }

        private static bool IsUnsigned(Type type)
        {
            if (type.IsEnum) type = Enum.GetUnderlyingType(type);
            return type == typeof(byte) || type == typeof(ushort) || type == typeof(uint) || type == typeof(ulong) || type == typeof(char);
        }

        /// <summary>Per-scope cache of compiled <see cref="DynamicMethod"/> templates keyed by expression shape.</summary>
        internal sealed class ShapeCache
        {
            private const int MaxShapes = 4096;
            private readonly ConcurrentDictionary<ShapeKey, Lazy<DynamicMethod?>> _methods =
                new ConcurrentDictionary<ShapeKey, Lazy<DynamicMethod?>>();

            public DynamicMethod? GetOrCreate(ShapeKey key, Func<DynamicMethod?> build)
            {
                if (_methods.TryGetValue(key, out var existing)) return existing.Value;
                if (_methods.Count >= MaxShapes) _methods.Clear();
                return _methods.GetOrAdd(key, _ => new Lazy<DynamicMethod?>(build, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            }
        }

        /// <summary>Structural equality key for an expression tree, ignoring non-null/non-bool/non-Type constant values.</summary>
        internal sealed class ShapeKey : IEquatable<ShapeKey>
        {
            private readonly int[] _ints;
            private readonly object?[] _refs;
            private readonly int _hashCode;

            public ShapeKey(int[] ints, object?[] refs, int hashCode)
            {
                _ints = ints;
                _refs = refs;
                _hashCode = hashCode;
            }

            public bool Equals(ShapeKey? other)
            {
                if (other == null || _hashCode != other._hashCode ||
                    _ints.Length != other._ints.Length || _refs.Length != other._refs.Length)
                {
                    return false;
                }

                for (var i = 0; i < _ints.Length; i++)
                {
                    if (_ints[i] != other._ints[i]) return false;
                }

                for (var i = 0; i < _refs.Length; i++)
                {
                    if (!Equals(_refs[i], other._refs[i])) return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => Equals(obj as ShapeKey);
            public override int GetHashCode() => _hashCode;
        }

        /// <summary>
        /// Single-pass scan in exact emission order that checks support, collects used slots and closure constants,
        /// and optionally builds a <see cref="ShapeKey"/> for sharing one <see cref="DynamicMethod"/> across rules.
        /// </summary>
        private sealed class PreScan
        {
            // Negative tags cannot collide with any non-negative (int)ExpressionType value.
            private const int TagNullNode = -1;
            private const int TagNullConst = -10;
            private const int TagBoolTrue = -11;
            private const int TagBoolFalse = -12;
            private const int TagTypeConst = -13;
            private const int TagParamConst = -14;
            private const int TagBoundParam = -15;
            private const int TagSlotParam = -16;
            private const int TagLinqLoop = -17;

            private readonly IReadOnlyList<Slot> _slots;
            private readonly Dictionary<ParameterExpression, Slot>? _slotByParam;
            private readonly bool _parameterize;
            private readonly bool _typedInputs;
            private Dictionary<ParameterExpression, int>? _boundOrdinals;
            private List<ParameterExpression>? _outerLocalParams;
            private readonly List<int>? _ints;
            private readonly List<object?>? _refs;
            private int _nextOrdinal;
            private int _loopDepth;
            private int _hash = 17;

            public PreScan(IReadOnlyList<Slot> slots, bool parameterize, bool typedInputs = false)
            {
                _slots = slots;
                _parameterize = parameterize;
                _typedInputs = typedInputs;
                if (slots.Count > 8)
                {
                    _slotByParam = new Dictionary<ParameterExpression, Slot>(slots.Count);
                    for (var i = 0; i < slots.Count; i++) _slotByParam[slots[i].Parameter] = slots[i];
                }

                if (parameterize)
                {
                    _ints = new List<int>(32);
                    _refs = new List<object?>(16);
                    ConstantTypes = new List<Type?>();
                }
            }

            public HashSet<ParameterExpression> UsedParameters { get; } = new HashSet<ParameterExpression>();
            public HashSet<ParameterExpression> UsedOutsideLoop { get; } = new HashSet<ParameterExpression>();
            public List<Slot> UsedSlots { get; } = new List<Slot>();
            public List<Slot> EntrySlots { get; } = new List<Slot>();
            public List<object?> Constants { get; } = new List<object?>();
            public List<Type?>? ConstantTypes { get; }
            public bool HasInlinableLoop { get; private set; }

            private bool TryFindSlot(ParameterExpression p, out Slot slot)
            {
                if (_slotByParam != null) return _slotByParam.TryGetValue(p, out slot!);
                for (var i = 0; i < _slots.Count; i++)
                {
                    if (ReferenceEquals(_slots[i].Parameter, p))
                    {
                        slot = _slots[i];
                        return true;
                    }
                }

                slot = null!;
                return false;
            }

            public bool Scan(Expression root, Type returnType)
            {
                if (_parameterize) AddRef(returnType);
                if (!Visit(root)) return false;
                FinalizeUsedSlots();
                if (_parameterize)
                {
                    AddInt(Constants.Count > 0 ? 1 : 0);
                    AddInt(EntrySlots.Count);
                    for (var i = 0; i < EntrySlots.Count; i++)
                    {
                        AddInt(EntrySlots[i].Index);
                        AddRef(EntrySlots[i].Type);
                    }
                }

                return true;
            }

            public bool ScanPart(Expression expr) => Visit(expr);

            public void FinalizeUsedSlots()
            {
                UsedSlots.Clear();
                EntrySlots.Clear();
                for (var i = 0; i < _slots.Count; i++)
                {
                    var slot = _slots[i];
                    if (!UsedParameters.Contains(slot.Parameter)) continue;
                    UsedSlots.Add(slot);
                    // Unpack at method entry unless it is a non-nullable value type used only inside a loop.
                    var isNonNullableValue = slot.Type.IsValueType && Nullable.GetUnderlyingType(slot.Type) == null;
                    if (!isNonNullableValue || UsedOutsideLoop.Contains(slot.Parameter)) EntrySlots.Add(slot);
                }
            }

            public ShapeKey BuildShapeKey() => new ShapeKey(_ints!.ToArray(), _refs!.ToArray(), _hash);

            private void AddInt(int value)
            {
                _ints!.Add(value);
                unchecked { _hash = _hash * 31 + value; }
            }

            private void AddRef(object? value)
            {
                _refs!.Add(value);
                unchecked { _hash = _hash * 31 + (value != null ? value.GetHashCode() : 0); }
            }

            private bool Visit(Expression? node)
            {
                if (node == null)
                {
                    if (_parameterize) AddInt(TagNullNode);
                    return true;
                }

                RuntimeHelpers.EnsureSufficientExecutionStack();

                if ((node.NodeType == ExpressionType.AndAlso || node.NodeType == ExpressionType.OrElse) &&
                    node is BinaryExpression chain && chain.Method == null && !chain.IsLifted)
                {
                    var kind = chain.NodeType;
                    var terms = new List<Expression>();
                    CollectChain(chain, kind, terms);
                    if (_parameterize)
                    {
                        AddInt((int)kind);
                        AddInt(terms.Count);
                    }

                    for (var i = 0; i < terms.Count; i++)
                    {
                        if (!Visit(terms[i])) return false;
                    }

                    return true;
                }

                if (FrameLambda.FreeVariables.IsAssignment(node.NodeType)) return false;

                switch (node.NodeType)
                {
                    case ExpressionType.Constant:
                    {
                        var c = (ConstantExpression)node;
                        if (_parameterize) { AddInt((int)ExpressionType.Constant); AddRef(c.Type); }
                        if (c.Value == null)
                        {
                            if (_parameterize) AddInt(TagNullConst);
                        }
                        else if (c.Type == typeof(bool))
                        {
                            if (_parameterize) AddInt((bool)c.Value ? TagBoolTrue : TagBoolFalse);
                        }
                        else if (c.Type == typeof(Type) && c.Value is Type t)
                        {
                            if (_parameterize) { AddInt(TagTypeConst); AddRef(t); }
                        }
                        else if (_parameterize)
                        {
                            AddInt(TagParamConst);
                            Constants.Add(c.Value);
                            ConstantTypes!.Add(_loopDepth > 0 ? c.Type : null);
                        }
                        else if (ConstantNeedsClosure(c.Value, c.Type))
                        {
                            Constants.Add(c.Value);
                        }

                        return true;
                    }
                    case ExpressionType.Parameter:
                    {
                        var p = (ParameterExpression)node;
                        if (_parameterize) AddInt((int)ExpressionType.Parameter);
                        if (_boundOrdinals != null && _boundOrdinals.TryGetValue(p, out var ordinal))
                        {
                            if (_parameterize) { AddInt(TagBoundParam); AddInt(ordinal); AddRef(p.Type); }
                        }
                        else if (TryFindSlot(p, out var slot))
                        {
                            UsedParameters.Add(p);
                            if (_loopDepth == 0) UsedOutsideLoop.Add(p);
                            if (_parameterize) { AddInt(TagSlotParam); AddInt(slot.Index); AddRef(slot.Type); }
                        }
                        else
                        {
                            return false;
                        }

                        return true;
                    }
                    case ExpressionType.MemberAccess:
                    {
                        var m = (MemberExpression)node;
                        if (_parameterize) { AddInt((int)ExpressionType.MemberAccess); AddRef(m.Member); }
                        return Visit(m.Expression);
                    }
                    case ExpressionType.Call:
                    {
                        var call = (MethodCallExpression)node;
                        if (IsInlinableLinq(call))
                        {
                            var rawSource = call.Arguments[0];
                            var itemType = GetLinqItemType(call);
                            var isReadAsWhere = WhereMerger.IsReadAsWhereCall(rawSource, itemType, out var unwrappedSource);
                            var source = isReadAsWhere ? unwrappedSource : rawSource;
                            if (source.Type.IsValueType) return false;
                            HasInlinableLoop = true;
                            var isArray = source.Type == itemType.MakeArrayType();

                            if (_parameterize)
                            {
                                AddInt(TagLinqLoop);
                                AddInt(isReadAsWhere ? 1 : 0);
                                AddRef(call.Method);
                                AddRef(source.Type);
                            }

                            if (!Visit(source)) return false;

                            if (call.Arguments.Count == 2)
                            {
                                var lambda = (LambdaExpression)call.Arguments[1];
                                var itemParam = lambda.Parameters[0];

                                var boundOrdinals = _boundOrdinals ??= new Dictionary<ParameterExpression, int>();
                                var outerParams = _outerLocalParams ??= new List<ParameterExpression>();
                                var hadPrev = boundOrdinals.TryGetValue(itemParam, out var prevOrd);
                                var ord = _nextOrdinal++;
                                boundOrdinals[itemParam] = ord;
                                outerParams.Add(itemParam);
                                _loopDepth++;
                                var ok = Visit(lambda.Body);
                                _loopDepth--;
                                outerParams.RemoveAt(outerParams.Count - 1);
                                if (hadPrev) boundOrdinals[itemParam] = prevOrd;
                                else boundOrdinals.Remove(itemParam);
                                if (!ok) return false;

                                if (!isArray)
                                {
                                    if (!TryFindFreeOuterLocalParam(lambda, outerParams, out var outerParam)) return false;
                                    if (outerParam == null)
                                    {
                                        if (_parameterize) AddInt(-1);
                                        var kind = GetLinqLoopKind(call);
                                        Slot? singleSlot = null;
                                        var capturedCount = _typedInputs ? CountCapturedSlots(lambda, _slots, out singleSlot) : -1;
                                        if (_typedInputs && CanUseTypedFallback(kind, capturedCount, singleSlot))
                                        {
                                            Constants.Add(new TypedLazyFallback(lambda, singleSlot?.Parameter));
                                        }
                                        else
                                        {
                                            Constants.Add(new FrameLinq.LazyFallback(lambda, _slots));
                                        }
                                        ConstantTypes?.Add(null);
                                    }
                                    else
                                    {
                                        if (!boundOrdinals.TryGetValue(outerParam, out var outerOrd)) return false;
                                        if (_parameterize) AddInt(outerOrd);
                                        Constants.Add(new FrameLinq.LazyFallback(lambda, _slots, outerParam));
                                        ConstantTypes?.Add(null);
                                    }
                                }
                            }

                            return true;
                        }

                        if (_parameterize)
                        {
                            AddInt((int)ExpressionType.Call);
                            AddRef(call.Method);
                            AddInt(call.Arguments.Count);
                        }

                        if (!Visit(call.Object)) return false;
                        for (var i = 0; i < call.Arguments.Count; i++)
                        {
                            if (!Visit(call.Arguments[i])) return false;
                        }

                        return true;
                    }
                    case ExpressionType.Equal:
                    case ExpressionType.NotEqual:
                    case ExpressionType.LessThan:
                    case ExpressionType.LessThanOrEqual:
                    case ExpressionType.GreaterThan:
                    case ExpressionType.GreaterThanOrEqual:
                    case ExpressionType.Add:
                    case ExpressionType.AddChecked:
                    case ExpressionType.Subtract:
                    case ExpressionType.SubtractChecked:
                    case ExpressionType.Multiply:
                    case ExpressionType.MultiplyChecked:
                    case ExpressionType.Divide:
                    case ExpressionType.Modulo:
                    case ExpressionType.And:
                    case ExpressionType.Or:
                    case ExpressionType.ExclusiveOr:
                    case ExpressionType.LeftShift:
                    case ExpressionType.RightShift:
                    case ExpressionType.Coalesce:
                    case ExpressionType.ArrayIndex:
                    case ExpressionType.AndAlso:
                    case ExpressionType.OrElse:
                    {
                        var bin = (BinaryExpression)node;
                        if (bin.Conversion != null) return false;
                        if ((bin.NodeType == ExpressionType.AndAlso || bin.NodeType == ExpressionType.OrElse) &&
                            (bin.Method != null || bin.IsLifted || bin.IsLiftedToNull))
                        {
                            return false;
                        }

                        if (_parameterize)
                        {
                            AddInt((int)bin.NodeType);
                            AddInt((bin.IsLifted ? 1 : 0) | (bin.IsLiftedToNull ? 2 : 0));
                            AddRef(bin.Type);
                            AddRef(bin.Left.Type);
                            AddRef(bin.Right.Type);
                            AddRef(bin.Method);
                        }

                        return Visit(bin.Left) && Visit(bin.Right);
                    }
                    case ExpressionType.Not:
                    case ExpressionType.OnesComplement:
                    case ExpressionType.Negate:
                    case ExpressionType.NegateChecked:
                    case ExpressionType.UnaryPlus:
                    case ExpressionType.ArrayLength:
                    case ExpressionType.Convert:
                    case ExpressionType.ConvertChecked:
                    case ExpressionType.TypeAs:
                    {
                        var un = (UnaryExpression)node;
                        if (un.IsLifted && un.NodeType == ExpressionType.ArrayLength || un.IsLifted && un.NodeType == ExpressionType.TypeAs)
                        {
                            return false;
                        }

                        if (_parameterize)
                        {
                            AddInt((int)un.NodeType);
                            AddInt((un.IsLifted ? 1 : 0) | (un.IsLiftedToNull ? 2 : 0));
                            AddRef(un.Type);
                            AddRef(un.Operand.Type);
                            AddRef(un.Method);
                        }

                        return Visit(un.Operand);
                    }
                    case ExpressionType.Conditional:
                    {
                        var cond = (ConditionalExpression)node;
                        if (_parameterize) { AddInt((int)ExpressionType.Conditional); AddRef(cond.Type); }
                        return Visit(cond.Test) && Visit(cond.IfTrue) && Visit(cond.IfFalse);
                    }
                    case ExpressionType.TypeIs:
                    {
                        var tb = (TypeBinaryExpression)node;
                        if (_parameterize) { AddInt((int)ExpressionType.TypeIs); AddRef(tb.TypeOperand); }
                        return Visit(tb.Expression);
                    }
                    case ExpressionType.New:
                    {
                        var n = (NewExpression)node;
                        if (_parameterize)
                        {
                            AddInt((int)ExpressionType.New);
                            AddRef(n.Type);
                            AddRef(n.Constructor);
                            AddInt(n.Arguments.Count);
                        }

                        for (var i = 0; i < n.Arguments.Count; i++)
                        {
                            if (!Visit(n.Arguments[i])) return false;
                        }

                        return true;
                    }
                    case ExpressionType.MemberInit:
                    {
                        var mi = (MemberInitExpression)node;
                        if (mi.Type.IsValueType) return false;
                        if (_parameterize)
                        {
                            AddInt((int)ExpressionType.MemberInit);
                            AddRef(mi.Type);
                            AddInt(mi.Bindings.Count);
                        }

                        if (!Visit(mi.NewExpression)) return false;
                        for (var i = 0; i < mi.Bindings.Count; i++)
                        {
                            if (!(mi.Bindings[i] is MemberAssignment assign)) return false;
                            if (_parameterize) AddRef(assign.Member);
                            if (!Visit(assign.Expression)) return false;
                        }

                        return true;
                    }
                    case ExpressionType.NewArrayInit:
                    case ExpressionType.NewArrayBounds:
                    {
                        var na = (NewArrayExpression)node;
                        if (_parameterize)
                        {
                            AddInt((int)na.NodeType);
                            AddRef(na.Type);
                            AddInt(na.Expressions.Count);
                        }

                        for (var i = 0; i < na.Expressions.Count; i++)
                        {
                            if (!Visit(na.Expressions[i])) return false;
                        }

                        return true;
                    }
                    case ExpressionType.Index:
                    {
                        var idx = (IndexExpression)node;
                        if (_parameterize)
                        {
                            AddInt((int)ExpressionType.Index);
                            AddRef(idx.Type);
                            AddRef(idx.Indexer);
                            AddInt(idx.Arguments.Count);
                        }

                        if (!Visit(idx.Object)) return false;
                        for (var i = 0; i < idx.Arguments.Count; i++)
                        {
                            if (!Visit(idx.Arguments[i])) return false;
                        }

                        return true;
                    }
                    case ExpressionType.Default:
                    {
                        if (_parameterize) { AddInt((int)ExpressionType.Default); AddRef(node.Type); }
                        return true;
                    }
                    case ExpressionType.Block:
                    {
                        var blk = (BlockExpression)node;
                        if (_parameterize)
                        {
                            AddInt((int)ExpressionType.Block);
                            AddRef(blk.Type);
                            AddInt(blk.Variables.Count);
                            AddInt(blk.Expressions.Count);
                        }

                        var boundOrdinals = _boundOrdinals ??= new Dictionary<ParameterExpression, int>();
                        var outerParams = _outerLocalParams ??= new List<ParameterExpression>();
                        var prevOuterCount = outerParams.Count;
                        var saved = new List<(ParameterExpression Param, bool HadPrev, int Prev)>(blk.Variables.Count);
                        for (var i = 0; i < blk.Variables.Count; i++)
                        {
                            var v = blk.Variables[i];
                            var had = boundOrdinals.TryGetValue(v, out var prev);
                            saved.Add((v, had, prev));
                            var ord = _nextOrdinal++;
                            boundOrdinals[v] = ord;
                            outerParams.Add(v);
                            if (_parameterize) { AddInt(ord); AddRef(v.Type); }
                        }

                        var ok = true;
                        for (var i = 0; i < blk.Expressions.Count; i++)
                        {
                            if (!Visit(blk.Expressions[i])) { ok = false; break; }
                        }

                        outerParams.RemoveRange(prevOuterCount, outerParams.Count - prevOuterCount);
                        for (var i = saved.Count - 1; i >= 0; i--)
                        {
                            var (p, had, prev) = saved[i];
                            if (had) boundOrdinals[p] = prev;
                            else boundOrdinals.Remove(p);
                        }

                        return ok;
                    }
                    default:
                        return false;
                }
            }

            private static bool ConstantNeedsClosure(object? value, Type type)
            {
                if (value == null) return false;
                if (Nullable.GetUnderlyingType(type) is { } underlying) type = underlying;
                if ((type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)) ||
                    type.IsEnum || type == typeof(string) || type == typeof(decimal))
                {
                    return false;
                }

                if (type == typeof(Type) && value is Type) return false;
                return true;
            }
        }
    }
}
#endif
