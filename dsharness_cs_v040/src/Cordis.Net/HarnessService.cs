namespace Cordis.Net;

/// <summary>
/// Base class for Cordis services supporting two-site context semantics:
/// - DefContext: the service's own fiber (resolves private injected dependencies).
/// - UseContext: the calling plugin's context (owns registered effects and scope visibility).
/// </summary>
public abstract class HarnessService(HarnessContext defContext)
{
    private readonly AsyncLocal<HarnessContext?> _useContext = new();

    protected HarnessContext DefContext { get; } = defContext;
    protected HarnessContext UseContext => _useContext.Value ?? DefContext;

    internal void SetAmbientUseContext(HarnessContext useContext) => _useContext.Value = useContext;
}
