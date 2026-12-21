using System.Runtime.CompilerServices;
using BetterRulesEngine;
using PublicApiGenerator;

/// <summary>
/// Fails when the public API changes, so that no change is made by accident. If it is intended, run the tests with
/// UPDATE_PUBLIC_API=1 and commit PublicApi.txt.
/// </summary>
public class PublicApiTests
{
    [Fact]
    public void Public_api_is_unchanged()
    {
        var actual = Normalize(typeof(RuleEngine).Assembly.GeneratePublicApi(new() { IncludeAssemblyAttributes = false }));
        if (Environment.GetEnvironmentVariable("UPDATE_PUBLIC_API") == "1")
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(ThisFile()), "PublicApi.txt"), actual);
            return;
        }

        Assert.Equal(Normalize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "PublicApi.txt"))), actual);
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim() + "\n";

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
