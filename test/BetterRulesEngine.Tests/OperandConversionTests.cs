using System.Linq.Dynamic.Core;
using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>What cannot be converted is remembered, to parse faster. That must not change how operands are converted.</summary>
public class OperandConversionTests
{
    public class Values
    {
        public byte Byte { get; set; }
        public sbyte SByte { get; set; }
        public short Short { get; set; }
        public ushort UShort { get; set; }
        public int Int { get; set; }
        public uint UInt { get; set; }
        public long Long { get; set; }
        public ulong ULong { get; set; }
        public float Float { get; set; }
        public double Double { get; set; }
        public decimal Decimal { get; set; }
        public int? NullableInt { get; set; }
        public decimal? NullableDecimal { get; set; }
        public DateTime Date { get; set; }
        public TimeSpan Time { get; set; }
        public Guid Guid { get; set; }
        public bool Bool { get; set; }
        public string Text { get; set; }
        public OrderStatus Status { get; set; }
        public OrderStatus? NullableStatus { get; set; }
        public Celsius Celsius { get; set; }
        public object Object { get; set; }
    }

    public readonly struct Celsius(decimal value)
    {
        public static implicit operator Celsius(int value) => new(value);
        public static implicit operator decimal(Celsius value) => value.Value;
        public decimal Value { get; } = value;
    }

    private static string Describe(Func<Expression> parse)
    {
        try
        {
            var body = parse();
            return $"{body.Type} {body}";
        }
        catch (Exception e)
        {
            return "Error: " + e.GetBaseException().Message;
        }
    }

    [Fact]
    public void Same_trees_as_without()
    {
        // Large and small literals alternate: whether one can be converted must not be remembered for the other.
        string[] literals =
        [
            "5", "500", "-5", "-500", "70000", "3000000000", "5000000000", "5", "18446744073709551615", "5L", "5u", "1.5", "1e300", "1.5",
            "1.5m", "1.5f", "null", "true", "\"Paid\"", "\"nothing\"", "\"Paid\"", "\"2024-01-01\"", "2", "7",
        ];
        var members = typeof(Values).GetProperties().Select(p => "v." + p.Name).ToList();
        var language = new ComparingLanguage();
        var engine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, language));
        var texts =
            from left in members
            from right in literals.Concat(members)
            from op in new[] { "==", ">", "+", "*" }
            from text in new[] { $"{left} {op} {right}", $"{right} {op} {left}" }
            select text;
        foreach (var text in texts) engine.CheckExpression<object>(text, RuleInput.OfType("v", typeof(Values)));

        Assert.True(language.Differences.Count == 0, $"{language.Differences.Count} differences:\n" + string.Join("\n", language.Differences.Take(20)));
        Assert.True(language.Valid > 1000 && language.Invalid > 1000, $"{language.Valid} valid, {language.Invalid} invalid");
    }

    private sealed class ComparingLanguage : IExpressionLanguage
    {
        private readonly ParsingConfig _plain = new();

        public List<string> Differences { get; } = [];
        public int Valid { get; private set; }
        public int Invalid { get; private set; }

        public Expression Parse(ExpressionSource source)
        {
            var expected = Describe(() => DynamicExpressionParser.ParseLambda(_plain, false, [.. source.Parameters], source.ResultType, source.Text).Body);
            var actual = Describe(() => DynamicLinqLanguage.Instance.Parse(source));
            if (expected.StartsWith("Error: ")) Invalid++;
            else Valid++;
            if (expected != actual) Differences.Add($"{source.Text}: {expected} | {actual}");
            return Expression.Default(typeof(object));
        }
    }
}
