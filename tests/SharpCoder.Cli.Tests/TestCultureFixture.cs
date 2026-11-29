using System.Globalization;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Module initializer fixes the culture before any test runs. The CLI test suite asserts
/// en-US <c>1,000</c> formatting, so a machine configured with a different
/// number-group separator must not turn those unrelated formatting tests red. Setting the
/// defaults here also keeps the current thread consistent with worker threads.
/// </summary>
internal static class TestCultureInitializer
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize()
    {
        var culture = new CultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
