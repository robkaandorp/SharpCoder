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
    private readonly string? _requiredTextParameter;
    private readonly string? _optionalIntegerParameter;
    private readonly bool _integerIsNullable;

    internal SafeWebAIFunction(
        AIFunction inner,
        string? requiredTextParameter = null,
        string? optionalIntegerParameter = null,
        bool integerIsNullable = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _requiredTextParameter = requiredTextParameter;
        _optionalIntegerParameter = optionalIntegerParameter;
        _integerIsNullable = integerIsNullable;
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
        var service = _inner.GetService(serviceType, serviceKey);
        return ReferenceEquals(service, _inner) ? null : service;
    }

    /// <summary>Routes compile-time generic service queries through the same containment boundary.</summary>
    public new TService? GetService<TService>(object? serviceKey = null)
    {
        var service = GetService(typeof(TService), serviceKey);
        return service is TService typed ? typed : default;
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
            // pipeline. Valid calls receive the very same constructed arguments and caller token.
            // Predictable contract violations instead enter the real delegate with a safe blank
            // required value, selecting its normal transformed Validation path before credentials.
            _ = TryValidateArguments(arguments, out var invocationArguments);
            return await _inner.InvokeAsync(invocationArguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Caller cancellation wins even when a binding/delegate fault surfaced first. Preserve
            // an existing OCE instance; otherwise create only caller-linked cancellation, discarding
            // the fault's secret-bearing text and exception chain.
            if (cancellationToken.IsCancellationRequested)
            {
                if (exception is OperationCanceledException cancelled && cancelled.CancellationToken == cancellationToken)
                    throw;
                throw new OperationCanceledException(cancellationToken);
            }
            // Deliberately do not log: exception details may contain host credentials or content.
            return WebToolDisplayLiterals.UnexpectedToolFailure;
        }
    }

    private bool TryValidateArguments(AIFunctionArguments arguments, out AIFunctionArguments invocationArguments)
    {
        invocationArguments = arguments;
        if (_requiredTextParameter is null) return true;
        var valid = TryGetValue(arguments, _requiredTextParameter, out var text) &&
                    TryReadRequiredString(text) &&
                    (_optionalIntegerParameter is null ||
                     !TryGetValue(arguments, _optionalIntegerParameter, out var integer) ||
                     TryReadInteger(integer, _integerIsNullable));
        if (valid) return true;

        var invalid = new Dictionary<string, object?>(arguments, StringComparer.Ordinal)
        {
            [_requiredTextParameter] = string.Empty,
        };
        if (_optionalIntegerParameter is not null) invalid.Remove(_optionalIntegerParameter);
        invocationArguments = new AIFunctionArguments(invalid);
        return false;
    }

    private static bool TryGetValue(AIFunctionArguments arguments, string name, out object? value)
    {
        if (arguments.TryGetValue(name, out value)) return true;
        foreach (var pair in arguments)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        value = null;
        return false;
    }

    private static bool TryReadRequiredString(object? value) => value switch
    {
        string text => !string.IsNullOrWhiteSpace(text),
        JsonElement { ValueKind: JsonValueKind.String } element =>
            !string.IsNullOrWhiteSpace(element.GetString()),
        _ => false,
    };

    private static bool TryReadInteger(object? value, bool nullable)
    {
        if (value is null) return nullable;
        if (value is int) return true;
        if (value is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Null) return nullable;
            return element.ValueKind == JsonValueKind.Number &&
                   element.TryGetInt32(out _);
        }
        return false;
    }
}
