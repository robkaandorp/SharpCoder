using SharpCoder;

namespace SharpCoder.Cli.Tests;

/// <summary>
/// Helpers for tests that deliberately hold a synchronous <c>IToolConfirmationPrompter</c> call
/// open while the test inspects the paused terminal state.
/// </summary>
/// <remarks>
/// xUnit runs tests on a bounded thread pool. A synchronous wait inside a stream callback can
/// occupy the only worker available to the test continuation that releases that wait, causing the
/// whole test host to hang. Run the prompt on a dedicated background thread so the release
/// continuation always has a normal test/Thread Pool worker available.
/// </remarks>
internal static class BlockingPromptTestHelpers
{
    public static Task<ToolAuthorizationDecision> AuthorizeOnDedicatedThreadAsync(
        ToolAuthorizationPolicy policy,
        ToolAuthorizationContext context,
        CancellationToken cancellationToken) =>
        Task.Factory.StartNew(
            () => policy.AuthorizeAsync(context, cancellationToken).GetAwaiter().GetResult(),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    public static Task<ToolConfirmationAnswer> AskOnDedicatedThreadAsync(
        SpectreToolConfirmationPrompter prompter,
        ToolAuthorizationContext context,
        CancellationToken cancellationToken) =>
        Task.Factory.StartNew(
            () => prompter.Ask(context, cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
}
