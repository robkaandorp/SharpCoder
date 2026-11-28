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
        // Consult the inner provider for keyed auxiliary services too; containment applies to its
        // result, never to the requested type, so a broad marker query cannot be rejected early.
        var service = _inner.GetService(serviceType, serviceKey);
        return service is AIFunction ? null : service;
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
        // AIFunctionFactory binds these names ordinally. A differently-cased required key therefore
        // remains missing, while a differently-cased optional key must not become bound here.
        var requiredValid = arguments.TryGetValue(_requiredTextParameter, out var text) &&
                            TryReadRequiredString(text);
        var integerValid = _optionalIntegerParameter is null ||
                           !arguments.TryGetValue(_optionalIntegerParameter, out var integer) ||
                           TryReadInteger(integer, _integerIsNullable);
        if (requiredValid && integerValid) return true;

        // Validate each argument independently: a malformed required value must not erase a valid
        // optional limit that the real delegate would otherwise bind and apply to Validation text.
        var invalid = new Dictionary<string, object?>(arguments, StringComparer.Ordinal);
        if (!requiredValid || !integerValid) invalid[_requiredTextParameter] = string.Empty;
        if (!integerValid)
            invalid.Remove(_optionalIntegerParameter!);
        else if (_optionalIntegerParameter is not null &&
                 arguments.TryGetValue(_optionalIntegerParameter, out integer))
            // Factory lookup is ordinal even when the caller's dictionary is case-insensitive.
            // Re-emit a valid optional value under its canonical name on this sanitized path only.
            invalid[_optionalIntegerParameter] = integer;
        invocationArguments = new AIFunctionArguments(invalid);
        return false;
    }

    private static bool TryReadRequiredString(object? value)
    {
        if (value is string text) return !string.IsNullOrWhiteSpace(text);
        if (value is not JsonElement { ValueKind: JsonValueKind.String } element) return false;
        try
        {
            // An already-parsed JsonElement can still contain malformed string data (for example an
            // unpaired escaped surrogate). Treat that binding failure as Validation, not Unexpected.
            return !string.IsNullOrWhiteSpace(element.GetString());
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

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
