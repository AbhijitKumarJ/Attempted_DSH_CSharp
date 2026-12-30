namespace Dsh.Ptc.Runtime.Node;

/// <summary>
/// Sealed global and module-loading policy when Node APIs are disabled in PTC evaluators.
/// Ported from <c>@deepseek-ai/dsh-ptc-runtime-node/node-api-policy</c>.
/// </summary>
public static class NodeApiPolicy
{
    public static readonly IReadOnlyList<string> SafeTimerGlobals =
        ["setTimeout", "clearTimeout", "setInterval", "clearInterval"];

    public static string DisabledImportMessage(string specifier) =>
        $"Module loading (import) is disabled when disableNodeApi is enabled ({specifier}); use the supplied bindings instead.";

    /// <summary>
    /// Returns the allowed host globals to copy into the VM sandbox, or <see langword="null"/>
    /// when Node APIs are enabled and standard host globals are inherited.
    /// </summary>
    public static IReadOnlyList<string>? AllowedGlobals(bool disableNodeApi) =>
        disableNodeApi ? SafeTimerGlobals : null;
}
