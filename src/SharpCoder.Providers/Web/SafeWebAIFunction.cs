using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SharpCoder.Providers.Web;

/// <summary>
/// Contains unexpected failures from factory argument binding and web-tool delegate invocation.
/// The registered function's schema and service surface remain those of the wrapped function.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="InvokeCoreAsync"/> calls the wrapped function's <see cref="AIFunction.InvokeAsync"/>
/// with the already-constructed <see cref="AIFunctionArguments"/> supplied by the caller. This
/// covers <see cref="AIFunctionFactory"/> binding and delegate execution on that invocation path.
/// It does NOT cover raw model-provider JSON parsing before function construction/invocation, nor
/// CodingAgent's pre-invocation argument display or logging. The no-leak guarantee applies only to
/// this invocation result and its exception path, not those upstream surfaces.
/// </para>
/// <para>
/// Unexpected faults return exactly <see cref="WebToolDisplayLiterals.UnexpectedToolFailure"/>;
/// no exception type, message, stack trace, argument, or invocation detail is logged here. A
/// caller-linked <see cref="OperationCanceledException"/> is rethrown unchanged. Other cancellation
/// is contained as an unexpected invocation failure.
/// </para>
/// </remarks>
internal sealed class SafeWebAIFunction : AIFunction
{
    private readonly AIFunction _inner;

    internal SafeWebAIFunction(AIFunction inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    internal AIFunction Inner => _inner;

    public override string Name => _inner.Name;

    public override string Description => _inner.Description;

    public override JsonElement JsonSchema => _inner.JsonSchema;

    public override JsonElement? ReturnJsonSchema => _inner.ReturnJsonSchema;

    public override MethodInfo? UnderlyingMethod => _inner.UnderlyingMethod;

    public override JsonSerializerOptions JsonSerializerOptions => _inner.JsonSerializerOptions;

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => _inner.AdditionalProperties;

    /// <summary>
    /// Answers unkeyed self-compatible service queries with this wrapper, preventing callers from
    /// bypassing containment through the unwrapped function. Auxiliary and keyed services forward.
    /// </summary>
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is null && serviceType.IsInstanceOfType(this)) return this;
        return _inner.GetService(serviceType, serviceKey);
    }

    public override string ToString() => _inner.ToString() ?? Name;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // InvokeAsync, rather than InvokeCoreAsync, deliberately includes the factory's binding
            // pipeline. The very same constructed arguments and caller token reach the inner tool.
            return await _inner.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Caller cancellation wins even when a binding/delegate fault surfaced first. Preserve
            // an existing OCE instance; otherwise create only caller-linked cancellation, discarding
            // the fault's secret-bearing text and exception chain.
            if (cancellationToken.IsCancellationRequested)
            {
                if (exception is OperationCanceledException) throw;
                throw new OperationCanceledException(cancellationToken);
            }
            // Deliberately do not log: exception details may contain host credentials or content.
            return WebToolDisplayLiterals.UnexpectedToolFailure;
        }
    }
}
