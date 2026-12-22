#if NETFRAMEWORK
namespace BetterRulesEngine.Tests;

/// <summary>What the tests use and .NET Framework does not have.</summary>
internal static class NetFrameworkShims
{
    public static IEnumerable<T> Order<T>(this IEnumerable<T> source) => source.OrderBy(x => x);

    public static IEnumerable<(TFirst, TSecond)> Zip<TFirst, TSecond>(this IEnumerable<TFirst> first, IEnumerable<TSecond> second) =>
        first.Zip(second, (a, b) => (a, b));
}
#endif
