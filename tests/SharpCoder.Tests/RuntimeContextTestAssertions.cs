using System;

namespace SharpCoder.Tests;

internal static class RuntimeContextTestAssertions
{
    public static void AssertProjectedUserText(string? actualText, string expectedPrompt)
    {
        Assert.NotNull(actualText);
        var marker = "\n\n[runtime: ";
        var idx = actualText!.LastIndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Expected projected turn-start runtime footer in user text: {actualText}");
        Assert.Equal(expectedPrompt, actualText[..idx]);
        Assert.EndsWith("]", actualText[(idx + 2)..], StringComparison.Ordinal);
    }

    public static bool HasProjectedUserPrompt(string? actualText, string expectedPrompt)
    {
        if (actualText is null)
            return false;
        var idx = actualText.LastIndexOf("\n\n[runtime: ", StringComparison.Ordinal);
        if (idx < 0)
            return false;
        return string.Equals(actualText[..idx], expectedPrompt, StringComparison.Ordinal)
            && actualText.EndsWith("]", StringComparison.Ordinal);
    }

    public static string ExtractToolPayloadAndAssertFooter(string? actualText)
    {
        Assert.NotNull(actualText);
        var idx = actualText!.LastIndexOf("\n[took ", StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Expected projected tool runtime footer in tool result: {actualText}");
        Assert.EndsWith("]", actualText[(idx + 1)..], StringComparison.Ordinal);
        return actualText[..idx];
    }

    public static void AssertProjectedToolResult(string? actualText, string expectedPayload)
    {
        var payload = ExtractToolPayloadAndAssertFooter(actualText);
        Assert.Equal(expectedPayload, payload);
    }
}
