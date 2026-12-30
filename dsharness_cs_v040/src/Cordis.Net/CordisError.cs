namespace Cordis.Net;

public enum FiberState
{
    Pending,
    Loading,
    Active,
    Failed,
    Unloading,
    Disposed
}

public enum CordisErrorCode
{
    InactiveEffect,
    MissingInjection,
    DuplicateService,
    NextCalledMultipleTimes
}

public sealed class CordisException(CordisErrorCode code, string message) : Exception(message)
{
    public CordisErrorCode Code { get; } = code;
}
