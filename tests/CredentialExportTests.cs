using System.Text.Json;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class CredentialExportTests
{
    private static readonly ExportItem Example = new("one@example.test", "one", """
        {"token":{"refresh_token":"sample","access_token":"fake","proxy_url":"omit"},
         "PROXY":"omit","settings":[{"proxyUrl":"omit","other":true}]}
        """, false, null);

    [Fact]
    public void TokenListContainsOnlyEmailAndRefreshToken()
    {
        var result = CredentialExport.BuildTokenList([Example, Example with { Email = "two@example.test" }]);
        using var json = JsonDocument.Parse(result.Json);
        Assert.Equal(2, result.Count);
        Assert.Empty(result.Skipped);
        Assert.Equal(["one@example.test", "two@example.test"],
            json.RootElement.EnumerateArray().Select(row => row.GetProperty("email").GetString()));
        foreach (var row in json.RootElement.EnumerateArray())
        {
            Assert.Equal(["email", "refresh_token"], row.EnumerateObject().Select(p => p.Name));
            Assert.Equal("sample", row.GetProperty("refresh_token").GetString());
        }
    }

    [Fact]
    public void SingleSelectionIsStillAnArrayAndMissingTokensAreReported()
    {
        var missing = Example with { Blob = "{}", Email = "missing@example.test" };
        var result = CredentialExport.BuildTokenList([Example, Example with { Email = "ONE@example.test" }, missing]);
        using var json = JsonDocument.Parse(result.Json);
        Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal([missing.Email], result.Skipped);
        Assert.Equal("[]", CredentialExport.BuildTokenList([missing]).Json.Trim());
    }

    [Fact]
    public void BothBackupShapesOmitNestedProxyFieldsAndPreserveOtherData()
    {
        using var one = JsonDocument.Parse(CredentialExport.BuildSingleBackup(Example));
        using var many = JsonDocument.Parse(CredentialExport.BuildBackup([Example, Example with { Email = "two@example.test" }]));
        var accounts = many.RootElement.GetProperty("accounts");
        Assert.Equal(2, accounts.GetArrayLength());
        foreach (var credential in accounts.EnumerateArray().Select(r => r.GetProperty("credential")).Append(one.RootElement))
        {
            Assert.DoesNotContain("proxy", credential.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.True(credential.GetProperty("settings")[0].GetProperty("other").GetBoolean());
            Assert.Equal("sample", credential.GetProperty("token").GetProperty("refresh_token").GetString());
        }
    }
}
