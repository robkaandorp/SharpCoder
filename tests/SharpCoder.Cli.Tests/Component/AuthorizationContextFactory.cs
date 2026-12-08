using System.Reflection;
using SharpCoder;

namespace SharpCoder.Cli.Tests.Component;

/// <summary>
/// SharpCoder's <see cref="ToolAuthorizationContext"/> constructor is internal to the packaged
/// library. CLI composition tests build it by reflection; the core API is deliberately unchanged.
/// </summary>
internal static class AuthorizationContextFactory
{
    public static ToolAuthorizationContext Create(
        string toolName,
        params (string Name, object? Value)[] args)
    {
        var ctor = typeof(ToolAuthorizationContext).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            new[]
            {
                typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, object?>), typeof(string),
            },
            modifiers: null)!;
        var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in args)
            dictionary[name] = value;
        return (ToolAuthorizationContext)ctor.Invoke(new object?[]
        {
            toolName, "test-correlation", dictionary, null,
        });
    }
}
